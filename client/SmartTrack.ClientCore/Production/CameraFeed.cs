using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Production;

/// <summary>What the operator sees about the Camera source.</summary>
public enum CameraFeedState
{
    /// <summary>FakeCamera mode: no device, synthetic input only.</summary>
    Fake,

    /// <summary>Real Camera configured; not connected because production is not running.</summary>
    Stopped,
    Connecting,
    Connected,
    Disconnected,

    /// <summary>The real Camera feed could not be started or stopped working; see the text.</summary>
    Error,
}

public sealed record CameraFeedStatus(CameraFeedState State, string Text, DateTimeOffset At);

/// <summary>
/// Connects the real SICK Camera adapter to the operator Console (Phase 2,
/// development). One per process; it owns at most one adapter and one reading
/// loop at a time.
///
/// - Only when <c>Camera:Mode=SickTcp</c> and <c>Camera:RealDeviceConnectionApproved=true</c>;
///   otherwise it does nothing and the FakeCamera stays in use.
/// - <see cref="StartAsync"/> after production started; <see cref="StopAsync"/> after
///   it stopped; disposing (client exit) stops it as well.
/// - Frames are handled strictly in the order received, one at a time, through the
///   one existing scan flow (<see cref="ProductionConsole.EmitCameraResult"/>, then
///   <see cref="ProductionConsole.ProcessAsync"/>). A frame received while production
///   is not running is not a scan and is not submitted.
/// - A lost connection is reported (status, one input fault per loss while running)
///   and never becomes a scan or a NO_READ.
///
/// Events are raised on a background thread, in order. A window must marshal them
/// to its UI thread.
/// </summary>
public sealed class CameraFeed : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(10);

    private readonly CameraOptions _options;
    private readonly ProductionConsole _console;
    private readonly TimeProvider _time;
    private readonly ILogger<CameraFeed> _logger;
    private readonly ILogger<SickCameraTcpAdapter> _adapterLogger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly CancellationTokenSource _exit = new();
    private SickCameraTcpAdapter? _adapter;
    private Task? _pump;
    private CameraFeedStatus _status;
    private bool _disposed;

    public CameraFeed(
        IOptions<CameraOptions> options, ProductionConsole console, TimeProvider time,
        ILogger<CameraFeed> logger, ILogger<SickCameraTcpAdapter> adapterLogger)
    {
        _options = options.Value;
        _console = console;
        _time = time;
        _logger = logger;
        _adapterLogger = adapterLogger;
        _status = UsesRealCamera
            ? new(CameraFeedState.Stopped, $"Camera {Endpoint}: not connected (connects when production starts).", time.GetUtcNow())
            : new(CameraFeedState.Fake, "Camera: FakeCamera (synthetic input). No device is connected.", time.GetUtcNow());
    }

    /// <summary>True only for <c>SickTcp</c> with the Owner's recorded approval.</summary>
    public bool UsesRealCamera => _options.UsesRealCamera && _options.RealDeviceConnectionApproved;

    public string Endpoint => $"{_options.Host}:{_options.Port}";

    public CameraFeedStatus Status => Volatile.Read(ref _status);

    /// <summary>Frames received while production was not running; never submitted.</summary>
    public int FramesNotSubmitted { get; private set; }

    public event EventHandler<CameraFeedStatus>? StatusChanged;

    /// <summary>A scan was created from a Camera frame and is about to be submitted.</summary>
    public event EventHandler<ConsoleScan>? ScanEmitted;

    /// <summary>The scan flow finished for a scan raised by <see cref="ScanEmitted"/>.</summary>
    public event EventHandler<ConsoleScanResult>? ScanProcessed;

    /// <summary>An input fault: an unreadable frame, or a connection lost while production runs.</summary>
    public event EventHandler<InputFault>? FaultReceived;

    /// <summary>Connects the real Camera for the running production session. No effect in Fake mode or when already started.</summary>
    public async Task StartAsync()
    {
        if (!UsesRealCamera)
        {
            return;
        }

        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_adapter is not null)
            {
                return;
            }

            // A previous session's loop has ended before a new adapter exists: never two at once.
            if (_pump is not null)
            {
                await _pump.ConfigureAwait(false);
                _pump = null;
            }

            SickCameraTcpAdapter adapter;
            try
            {
                adapter = SickCameraTcpAdapter.Create(_options, _time, _adapterLogger);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError("The real Camera adapter could not be created ({ExceptionType}).", ex.GetType().Name);
                SetStatus(CameraFeedState.Error, $"Camera {Endpoint}: ERROR - the real Camera could not be started. {ex.Message}");
                return;
            }

            _adapter = adapter;
            adapter.Start();
            _pump = Task.Run(() => PumpAsync(adapter, _exit.Token));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Closes the Camera connection. Frames already received and not yet handled are
    /// not submitted (production is no longer running); a scan already being
    /// processed finishes, including its one dispatch.
    /// </summary>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        var adapter = _adapter;
        _adapter = null;
        if (adapter is not null)
        {
            // Completes the adapter's events; the loop drains them and ends.
            await adapter.DisposeAsync().ConfigureAwait(false);
        }

        if (_pump is not null)
        {
            await _pump.ConfigureAwait(false);
            _pump = null;
        }

        if (UsesRealCamera && Status.State != CameraFeedState.Error)
        {
            SetStatus(CameraFeedState.Stopped, $"Camera {Endpoint}: not connected (connects when production starts).");
        }
    }

    private async Task PumpAsync(SickCameraTcpAdapter adapter, CancellationToken exit)
    {
        var wasConnected = false;
        try
        {
            await foreach (var item in adapter.Events.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                switch (item)
                {
                    case CameraConnectionEvent connection:
                        wasConnected = OnConnection(connection, wasConnected);
                        break;
                    case CameraFrameEvent frame:
                        await OnFrameAsync(frame, exit).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("The real Camera feed stopped unexpectedly ({ExceptionType}).", ex.GetType().Name);
            SetStatus(CameraFeedState.Error, $"Camera {Endpoint}: ERROR - the Camera feed stopped unexpectedly. Stop and start production again.");
        }
        catch (OperationCanceledException)
        {
            // Client exit.
        }
    }

    private bool OnConnection(CameraConnectionEvent connection, bool wasConnected)
    {
        switch (connection.State)
        {
            case CameraConnectionState.Connecting:
                SetStatus(CameraFeedState.Connecting, $"Camera {Endpoint}: CONNECTING...");
                return wasConnected;
            case CameraConnectionState.Connected:
                SetStatus(CameraFeedState.Connected, $"Camera {Endpoint}: CONNECTED");
                return true;
            case CameraConnectionState.Disconnected:
                SetStatus(CameraFeedState.Disconnected,
                    $"Camera {Endpoint}: DISCONNECTED ({connection.Reason}) - reconnecting automatically. No scan is created while disconnected.");
                if (wasConnected && _console.IsRunning)
                {
                    // One fault per lost connection, not per failed reconnection attempt.
                    _console.RecordInputFault();
                    FaultReceived?.Invoke(this, new InputFault(
                        InputFaultKind.Disconnected, CameraEmissions.Microseconds(connection.At),
                        $"Camera: connection lost ({connection.Reason}). No scan was received."));
                }

                return false;
            default:
                return wasConnected;
        }
    }

    private async Task OnFrameAsync(CameraFrameEvent frame, CancellationToken exit)
    {
        var emission = _console.EmitCameraResult(frame.Result, frame.At);
        if (emission is null)
        {
            FramesNotSubmitted++;
            _logger.LogInformation("A Camera frame was received while production was not running; it was not submitted.");
            return;
        }

        if (emission.Fault is { } fault)
        {
            FaultReceived?.Invoke(this, fault);
            return;
        }

        var scan = emission.Scan!;
        ScanEmitted?.Invoke(this, scan);
        // One at a time: the next frame waits, so results keep the Camera's order.
        var result = await _console.ProcessAsync(scan, exit).ConfigureAwait(false);
        ScanProcessed?.Invoke(this, result);
    }

    private void SetStatus(CameraFeedState state, string text)
    {
        var status = new CameraFeedStatus(state, text, _time.GetUtcNow());
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke(this, status);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _exit.Cancel();
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>For the host's synchronous disposal at client exit. Waits a bounded time.</summary>
    public void Dispose()
    {
        // Nothing here needs the UI thread (no captured context), so the wait cannot deadlock it.
        if (!Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).Wait(DisposeWait))
        {
            _logger.LogWarning("The real Camera feed did not stop within {Seconds} s at exit.", DisposeWait.TotalSeconds);
        }
    }
}
