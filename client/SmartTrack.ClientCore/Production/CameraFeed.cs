using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Machine;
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

    /// <summary>
    /// SICK TCP is selected but cannot be used: the real-device approval is missing
    /// or the saved Camera settings cannot be read. Nothing connects, the
    /// FakeCamera input is off and production cannot start.
    /// </summary>
    Blocked,
}

/// <summary>The outcome of saving and applying Camera settings from the window.</summary>
public sealed record CameraSettingsResult(bool Ok, string Message, IReadOnlyList<string> Problems)
{
    public static CameraSettingsResult Refused(string message) => new(false, message, []);
}

public sealed record CameraFeedStatus(CameraFeedState State, string Text, DateTimeOffset At);

/// <summary>
/// Connects the real SICK Camera adapter to the operator Console (Phase 2,
/// development). One per process; it owns at most one adapter and one reading
/// loop at a time.
///
/// - Only when the effective mode is <c>SickTcp</c> and the startup configuration
///   records <c>Camera:RealDeviceConnectionApproved=true</c>. With the FakeCamera it
///   does nothing; with SICK TCP selected but not usable it is Blocked (no
///   connection, no FakeCamera input, no production start).
/// - The effective mode and endpoint come from <see cref="CameraSourceConfiguration"/>
///   (startup configuration plus the settings saved from the window). They change
///   only through <see cref="SaveAndApply"/>, only while production is stopped and
///   no connection exists; the adapter reads them when production starts.
/// - <see cref="StartAsync"/> after production started; <see cref="StopAsync"/> after
///   it stopped; disposing (client exit) stops it as well.
/// - Frames are handled strictly in the order received, one at a time, through the
///   one existing scan flow (<see cref="ProductionConsole.EmitCameraResult"/>, then
///   <see cref="ProductionConsole.ProcessAsync"/>). A frame received while production
///   is not running is not a scan and is not submitted.
/// - A lost connection is reported (status, one input fault per loss while running)
///   and never becomes a scan or a NO_READ.
/// - Trigger mode, when the machine link names a bottle counter: one picture per
///   bottle, asked for by Smart Track; a bottle without an answer in time is a
///   NO_READ (see <see cref="BottleTriggerLoop"/>). Without a usable counter
///   reading (MX Component), production does not start.
///
/// Events are raised on a background thread, in order. A window must marshal them
/// to its UI thread.
/// </summary>
public sealed class CameraFeed : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(10);

    private readonly CameraSourceConfiguration _configuration;
    private readonly ProductionConsole _console;
    private readonly TimeProvider _time;
    private readonly ILogger<CameraFeed> _logger;
    private readonly ILogger<SickCameraTcpAdapter> _adapterLogger;
    private readonly CameraLineLog? _lineLog;
    private readonly AuditReporter? _audit;
    private readonly Func<MachineOptions>? _machine;
    private readonly IBottleCounterSource? _counters;
    private readonly BottleTimingLog? _timingLog;
    private BottleTimingBook? _timing;
    private int _timedSinceNote;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly CancellationTokenSource _exit = new();
    private SickCameraTcpAdapter? _adapter;
    private Task? _pump;
    private Task? _trigger;
    private CancellationTokenSource? _triggerStop;
    private IMachineWordReader? _counter;
    private string _triggerNote = "";

    // Trigger mode: where each rejected bottle's number goes before its Reject ("" = none). Set before the pump starts.
    private string _bottleNumberDevice = "";
    private CameraFeedStatus _status;
    private bool _disposed;

    // The configuration in effect. Replaced only by SaveAndApply, under the lifecycle lock.
    private volatile CameraOptions _options;
    private volatile string? _problem;

    /// <summary>The startup configuration alone (no saved settings).</summary>
    public CameraFeed(
        IOptions<CameraOptions> options, ProductionConsole console, TimeProvider time,
        ILogger<CameraFeed> logger, ILogger<SickCameraTcpAdapter> adapterLogger, CameraLineLog? lineLog = null,
        AuditReporter? audit = null)
        : this(CameraSourceConfiguration.Fixed(options.Value), console, time, logger, adapterLogger, lineLog, audit)
    {
    }

    public CameraFeed(
        CameraSourceConfiguration configuration, ProductionConsole console, TimeProvider time,
        ILogger<CameraFeed> logger, ILogger<SickCameraTcpAdapter> adapterLogger, CameraLineLog? lineLog = null,
        AuditReporter? audit = null, Func<MachineOptions>? machine = null,
        IBottleCounterSource? counters = null, BottleTimingLog? timing = null)
    {
        _configuration = configuration;
        _timingLog = timing;
        _machine = machine;
        _counters = counters;
        _console = console;
        _time = time;
        _logger = logger;
        _adapterLogger = adapterLogger;
        _lineLog = lineLog;
        _audit = audit;
        _options = configuration.Resolve();
        _problem = configuration.Problem;
        _status = IdleStatus();
        if (_status.State == CameraFeedState.Blocked)
        {
            _logger.LogWarning("Camera BLOCKED: {Reason}", _status.Text);
        }
    }

    public CameraSourceConfiguration Configuration => _configuration;

    /// <summary>A copy of the Camera configuration in effect (what Start Production would use).</summary>
    public CameraOptions Active
    {
        get
        {
            var o = _options;
            return new CameraOptions
            {
                Mode = o.Mode, Host = o.Host, Port = o.Port, RealDeviceConnectionApproved = o.RealDeviceConnectionApproved,
                ConnectTimeoutSeconds = o.ConnectTimeoutSeconds, ReconnectDelayMilliseconds = o.ReconnectDelayMilliseconds,
                MaxReconnectDelayMilliseconds = o.MaxReconnectDelayMilliseconds,
            };
        }
    }

    /// <summary>True when the effective mode is SICK TCP, or the settings cannot be read, whether or not it can be used.</summary>
    public bool RequestsRealCamera => _options.UsesRealCamera || _problem is not null;

    /// <summary>True only for <c>SickTcp</c> with the Owner's recorded approval and usable settings.</summary>
    public bool UsesRealCamera => _problem is null && _options.UsesRealCamera && _options.RealDeviceConnectionApproved;

    /// <summary>The FakeCamera input is available only when the FakeCamera is the effective source.</summary>
    public bool AllowsFakeInput => _problem is null && !_options.UsesRealCamera;

    /// <summary>Why production cannot start because of the Camera source, or null.</summary>
    public string? StartBlocker =>
        _problem is { } problem ? $"the Camera settings cannot be used. {problem}"
        : _options.UsesRealCamera && !_options.RealDeviceConnectionApproved
            ? "SICK TCP is selected but this client has no real-device connection approval (Camera:RealDeviceConnectionApproved)."
              + " Select Fake Camera in Camera Settings, or start the client with the Owner's approval."
            : UsesRealCamera && TriggerProblem() is { } trigger ? $"the Camera trigger cannot be used: {trigger}"
            : null;

    private string? TriggerProblem()
    {
        if (_machine is null)
        {
            return null;
        }

        var options = _machine();
        if (BottleTriggerSettings.From(options, out var problem) is null)
        {
            return problem;
        }

        return _counters is null ? "this client cannot read the bottle counter."
            : _counters.Unavailable() is { } unavailable ? $"the bottle counter cannot be read: {unavailable}"
            : null;
    }

    /// <summary>
    /// True when the Camera settings may be saved and applied now: production is
    /// neither running nor starting, no Camera connection exists and no Start or
    /// Stop of the Camera is under way.
    /// </summary>
    public bool CanApply => !_disposed && !_console.IsRunning && !_console.IsStarting
                            && _lifecycle.CurrentCount == 1 && _adapter is null;

    /// <summary>
    /// Reserves the camera lifecycle for a short connection test. A probe cannot
    /// overlap production start/stop or another camera connection.
    /// </summary>
    public bool TryBeginConnectionTest(out IDisposable? lease)
    {
        lease = null;
        if (!_lifecycle.Wait(0))
        {
            return false;
        }

        if (_disposed || _console.IsRunning || _console.IsStarting || _adapter is not null)
        {
            _lifecycle.Release();
            return false;
        }

        lease = new LifecycleLease(_lifecycle);
        return true;
    }

    private sealed class LifecycleLease(SemaphoreSlim lifecycle) : IDisposable
    {
        private SemaphoreSlim? _lifecycle = lifecycle;

        public void Dispose()
        {
            Interlocked.Exchange(ref _lifecycle, null)?.Release();
        }
    }

    public string Endpoint => $"{_options.Host}:{_options.Port}";

    private CameraFeedStatus IdleStatus()
    {
        var now = _time.GetUtcNow();
        if (_problem is { } problem)
        {
            return new(CameraFeedState.Blocked, $"Camera settings: BLOCKED - {problem} Nothing connects; FakeCamera input is off.", now);
        }

        if (_options.UsesRealCamera && !_options.RealDeviceConnectionApproved)
        {
            return new(CameraFeedState.Blocked,
                $"Camera {Endpoint}: BLOCKED - SICK TCP is selected but this client has no real-device connection approval."
                + " Nothing connects; FakeCamera input is off.", now);
        }

        return _options.UsesRealCamera
            ? new(CameraFeedState.Stopped, $"Camera {Endpoint}: not connected (connects when production starts).", now)
            : new(CameraFeedState.Fake, "Camera: FakeCamera (synthetic input). No device is connected.", now);
    }

    /// <summary>
    /// Checks, saves and applies Camera settings entered in the window. Refused
    /// (nothing saved, nothing changed) while production is running, starting or
    /// stopping, or while a Camera connection exists. Applying never connects:
    /// the adapter is created only when production starts. The real-device
    /// approval is not part of the settings and is never changed here.
    /// </summary>
    public CameraSettingsResult SaveAndApply(string? mode, string? host, string? port)
    {
        var problems = CameraConnectionSettings.Validate(mode, host, port, out var settings);
        if (problems.Count > 0)
        {
            return new CameraSettingsResult(false, "Not saved: correct the Camera settings.", problems);
        }

        if (!_lifecycle.Wait(0))
        {
            return CameraSettingsResult.Refused("Not saved: the Camera is starting or stopping. Try again when production has stopped.");
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_console.IsRunning || _console.IsStarting || _adapter is not null)
            {
                return CameraSettingsResult.Refused(
                    "Not saved: Camera settings can only be changed while production is stopped. Stop Production first.");
            }

            var previous = _configuration.Saved.Settings;
            var failure = _configuration.Save(settings!);
            if (failure is not null)
            {
                _logger.LogError("The Camera settings could not be saved ({Problem}).", failure);
                return CameraSettingsResult.Refused($"Not saved: the settings file could not be written ({failure}). Nothing changed.");
            }

            try
            {
                var fields = AuditPresentation.ChangedFields(previous, settings!);
                if (fields.Count > 0 && _console.Factory is { } factory)
                {
                    _audit?.ReportSettingsChanged(factory.Id, "camera", fields);
                }
            }
            catch (Exception)
            {
                // Audit reporting cannot change a successful save.
            }
            _options = _configuration.Resolve();
            _problem = _configuration.Problem;
            _logger.LogInformation(
                "Camera settings saved and applied. Mode={Mode} UsesRealCamera={UsesRealCamera}", _options.Mode, UsesRealCamera);
            var status = IdleStatus();
            SetStatus(status.State, status.Text);
            var overridden = _configuration.Keys.Any
                ? " Values set by the startup configuration still take precedence (see In use now)."
                : "";
            return new CameraSettingsResult(true, $"Saved and applied. {Describe()}{overridden}", []);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private string Describe() =>
        _problem is not null ? "The Camera settings cannot be used."
        : !_options.UsesRealCamera ? "FakeCamera in use; no device connects."
        : _options.RealDeviceConnectionApproved ? $"SICK TCP {Endpoint}: connects when production starts."
        : $"SICK TCP {Endpoint} is BLOCKED: this client has no real-device connection approval.";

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

            // Read once for the session: a change in Settings applies from the next production start.
            var machine = _machine?.Invoke();
            var trigger = machine is null ? null : BottleTriggerSettings.From(machine, out _);
            if (machine is not null && TriggerProblem() is { } blocked)
            {
                _logger.LogError("The Camera trigger cannot be used: {Problem}", blocked);
                SetStatus(CameraFeedState.Error, $"Camera {Endpoint}: ERROR - the Camera trigger cannot be used: {blocked}");
                return;
            }

            SickCameraTcpAdapter adapter;
            try
            {
                adapter = SickCameraTcpAdapter.Create(_options, _time, _adapterLogger, _lineLog);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError("The real Camera adapter could not be created ({ExceptionType}).", ex.GetType().Name);
                SetStatus(CameraFeedState.Error, $"Camera {Endpoint}: ERROR - the real Camera could not be started. {ex.Message}");
                return;
            }

            _adapter = adapter;
            if (trigger is null)
            {
                _triggerNote = "";
                _bottleNumberDevice = "";
                _timing = null;
                adapter.Start();
                _pump = Task.Run(() => PumpAsync(adapter.Events, null, _exit.Token));
                return;
            }

            // Trigger mode: the Camera's events and the bottle counter's, in one ordered stream.
            _triggerNote = $" · one picture per bottle (counter {trigger.CounterDevice}"
                           + (trigger.NumberDevice.Length == 0 ? ")" : $", bottle number to {trigger.NumberDevice})");
            _bottleNumberDevice = trigger.NumberDevice;
            _timing = new BottleTimingBook(_time);
            _timedSinceNote = 0;
            var merged = Channel.CreateUnbounded<CameraAdapterEvent>(new UnboundedChannelOptions { SingleReader = true });
            var counter = _counters!.Open(machine!);
            _counter = counter;
            _triggerStop = new CancellationTokenSource();
            var loop = new BottleTriggerLoop(counter, trigger,
                (line, cancel) => adapter.SendLineAsync(line, trigger.AnswerTimeout, cancel), merged.Writer, _time, _logger);
            adapter.Start();
            var forward = Task.Run(async () =>
            {
                await foreach (var item in adapter.Events.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    merged.Writer.TryWrite(item);
                }

                merged.Writer.TryComplete();
            });
            var stop = _triggerStop.Token;
            _trigger = Task.Run(async () =>
            {
                try
                {
                    await loop.RunAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError("The bottle counter loop stopped unexpectedly ({ExceptionType}).", ex.GetType().Name);
                    merged.Writer.TryWrite(new BottleCounterEvent(
                        "The bottle counter stopped being read (internal error). No picture is taken: stop production.", true, _time.GetUtcNow()));
                }
            });
            _pump = Task.WhenAll(forward, Task.Run(() => PumpAsync(merged.Reader, new BottleAnswerBook(), _exit.Token)));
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
        // The counter first: no trigger is sent to a Camera that is closing.
        if (_triggerStop is { } triggerStop)
        {
            triggerStop.Cancel();
            if (_trigger is not null)
            {
                await _trigger.ConfigureAwait(false);
            }

            _trigger = null;
            triggerStop.Dispose();
            _triggerStop = null;
        }

        if (_counter is { } counter)
        {
            _counter = null;
            counter.Dispose();
        }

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
            var idle = IdleStatus();
            SetStatus(idle.State, idle.Text);
        }
    }

    private async Task PumpAsync(ChannelReader<CameraAdapterEvent> events, BottleAnswerBook? book, CancellationToken exit)
    {
        var wasConnected = false;
        try
        {
            await foreach (var item in events.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                switch (item)
                {
                    case CameraConnectionEvent connection:
                        wasConnected = OnConnection(connection, wasConnected);
                        break;
                    case CameraFrameEvent frame when book is null || frame.Result.Frame is null:
                        // Without trigger mode every frame; with it, a frame that cannot be read is a fault as before
                        // (its bottle gets its NO_READ when its answer is due).
                        await OnFrameAsync(frame, exit).ConfigureAwait(false);
                        break;
                    case CameraFrameEvent frame:
                        if (book.Answer(frame.Result.Frame!) is { } answered)
                        {
                            // The bottle's moment, not the answer's: the Reject time window runs from the bottle.
                            var result = await OnFrameAsync(
                                frame with { Timestamp = answered.Timestamp, Bottle = Mark(answered) }, exit).ConfigureAwait(false);
                            Timed(answered.Seq, frame.Timestamp, frame.Timestamp ?? _time.GetTimestamp(), "OK", result);
                        }
                        else
                        {
                            Fault(frame.At, "Camera: an answer no bottle is waiting for (no Seq, an unknown Seq, or too late). "
                                            + "Not a scan; that bottle already has its result.");
                        }

                        break;
                    case BottleArrivedEvent bottle when book is not null:
                        book.Arrived(bottle);
                        _timing?.Arrived(bottle);
                        break;
                    case BottleSentEvent sent:
                        _timing?.Sent(sent);
                        break;
                    case BottleAnswerDueEvent due when book is not null:
                        // Null when the answer came in time: nothing more for that bottle.
                        if (book.Due(due) is { } unanswered)
                        {
                            var madeAt = _time.GetTimestamp();
                            _logger.LogWarning("Bottle {Seq}: no Camera answer ({Why}); recorded as NO_READ.", due.Seq, due.Why);
                            var result = await OnFrameAsync(
                                new CameraFrameEvent(unanswered.NoRead, due.At)
                                {
                                    Timestamp = unanswered.Bottle.Timestamp, Bottle = Mark(unanswered.Bottle),
                                }, exit).ConfigureAwait(false);
                            Timed(due.Seq, null, madeAt, due.Why, result);
                        }

                        break;
                    case BottleCounterEvent counter:
                        if (counter.Fault)
                        {
                            Fault(counter.At, counter.Message);
                        }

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
                SetStatus(CameraFeedState.Connected, $"Camera {Endpoint}: CONNECTED{_triggerNote}");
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

    private void Fault(DateTimeOffset at, string message)
    {
        if (!_console.IsRunning)
        {
            return;
        }

        _console.RecordInputFault();
        FaultReceived?.Invoke(this, new InputFault(InputFaultKind.BottleTrigger, CameraEmissions.Microseconds(at), message));
    }

    // The bottle's number for the PLC, when a number register is set.
    private RejectBottle? Mark(BottleArrivedEvent bottle) =>
        _bottleNumberDevice.Length == 0 ? null : new RejectBottle(_bottleNumberDevice, bottle.Counter);

    // Trigger mode: one timing row per bottle, and now and then the summary in the Camera status.
    private void Timed(long seq, long? answeredAt, long handledFrom, string answer, ConsoleScanResult? result)
    {
        if (_timing?.Done(seq, answeredAt, handledFrom, answer, result) is not { } row)
        {
            return;
        }

        _timingLog?.Add(row);
        if (++_timedSinceNote >= 20 || row.Seq == 1)
        {
            _timedSinceNote = 0;
            var summary = _timing.Summary();
            _logger.LogInformation("Bottle timing: {Summary}.", summary);
            if (Status.State == CameraFeedState.Connected)
            {
                SetStatus(CameraFeedState.Connected, $"Camera {Endpoint}: CONNECTED{_triggerNote} · {summary}");
            }
        }
    }

    private async Task<ConsoleScanResult?> OnFrameAsync(CameraFrameEvent frame, CancellationToken exit)
    {
        var emission = _console.EmitCameraResult(frame.Result, frame.At, frame.Timestamp, frame.Bottle);
        if (emission is null)
        {
            FramesNotSubmitted++;
            _logger.LogInformation("A Camera frame was received while production was not running; it was not submitted.");
            return null;
        }

        if (emission.Fault is { } fault)
        {
            FaultReceived?.Invoke(this, fault);
            return null;
        }

        var scan = emission.Scan!;
        ScanEmitted?.Invoke(this, scan);
        // One at a time: the next frame waits, so results keep the Camera's order.
        var result = await _console.ProcessAsync(scan, exit).ConfigureAwait(false);
        ScanProcessed?.Invoke(this, result);
        return result;
    }

    private void SetStatus(CameraFeedState state, string text)
    {
        if (state == CameraFeedState.Blocked && state != Status.State)
        {
            _logger.LogWarning("Camera BLOCKED: {Reason}", text);
        }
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
            if (_timingLog is not null)
            {
                await _timingLog.DisposeAsync().ConfigureAwait(false);
            }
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
