using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Scanning;

public enum CameraConnectionState
{
    Stopped,
    Connecting,
    Connected,
    Disconnected,
}

/// <summary>Stable reasons for a connection change. Never carry any received text.</summary>
public static class CameraConnectionReasons
{
    public const string Connecting = "CONNECTING";
    public const string Connected = "CONNECTED";
    public const string ConnectFailed = "CONNECT_FAILED";
    public const string ConnectTimeout = "CONNECT_TIMEOUT";
    public const string ClosedByCamera = "CLOSED_BY_CAMERA";
    public const string ConnectionLost = "CONNECTION_LOST";
    public const string Stopped = "STOPPED";
}

/// <summary>Something the Camera adapter observed, in the order it happened.</summary>
public abstract record CameraAdapterEvent(DateTimeOffset At);

/// <summary>
/// The connection changed. Never a scan: a disconnection is not a NO_READ and
/// produces no scan event of any kind.
/// </summary>
public sealed record CameraConnectionEvent(CameraConnectionState State, string Reason, DateTimeOffset At)
    : CameraAdapterEvent(At);

/// <summary>
/// One complete frame received from the Camera (a parsed result or an input fault),
/// and when its terminator arrived. Only a frame the Camera actually sent becomes
/// one of these; an empty OCR is a real NO_READ result sent by the Camera.
/// </summary>
public sealed record CameraFrameEvent(CameraLineResult Result, DateTimeOffset At) : CameraAdapterEvent(At)
{
    /// <summary>
    /// The same moment on the process's monotonic clock (the adapter's <see cref="TimeProvider.GetTimestamp"/>),
    /// for timing only. <see cref="CameraAdapterEvent.At"/> stays the recorded time. Metadata only: the protocol
    /// and the connection are unchanged.
    /// </summary>
    public long? Timestamp { get; init; }

    /// <summary>Trigger mode: the bottle this answer belongs to, for the PLC (set by the Camera feed, never by the adapter).</summary>
    public Dispatch.RejectBottle? Bottle { get; init; }
}

/// <summary>Where and how to connect. Built from validated <see cref="CameraOptions"/>.</summary>
public sealed record SickCameraEndpoint(
    IPAddress Address,
    int Port,
    TimeSpan ConnectTimeout,
    TimeSpan ReconnectDelay,
    TimeSpan MaxReconnectDelay);

/// <summary>
/// The real SICK InspectorP611 result stream (Phase 2, development). The Camera is
/// the TCP server; this adapter is the TCP client. It reads; the only bytes it
/// ever sends are trigger lines (<see cref="SendLineAsync"/>), and only in trigger
/// mode (a bottle counter is set, see BottleTriggerLoop): a SICK camera without it
/// is never written to (whether the SICK Camera expects any reply is open, P-05).
///
/// Bytes are split into frames and parsed by the same strict rules as the Fake
/// Camera line (<see cref="CameraLineReader"/>, <see cref="CameraLineParser"/>):
/// <c>OCR=&lt;text&gt;;Score=&lt;score&gt;;Count=&lt;count&gt;</c> terminated by LF (or CR LF).
/// The OCR text is kept exactly as received, leading zeros and spaces included.
///
/// Connection loss is reported as a <see cref="CameraConnectionEvent"/>, never as a
/// scan. A frame cut off by the disconnection becomes an input fault
/// (<c>FRAME_NOT_TERMINATED</c>), never a scan. The adapter reconnects by itself
/// with a doubling pause, and enables TCP keep-alive so a silent link loss is
/// detected. Events are delivered in order through <see cref="Events"/>; when the
/// reader falls behind, reading from the socket pauses (nothing is dropped).
///
/// Nothing of a frame is logged (D13): only connection reasons and fault codes.
/// </summary>
public sealed class SickCameraTcpAdapter : IAsyncDisposable
{
    private const int EventCapacity = 1024;
    private const int ReadBufferBytes = 4096;

    private readonly SickCameraEndpoint _endpoint;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CameraLineLog? _lineLog;
    private readonly Channel<CameraAdapterEvent> _events = Channel.CreateBounded<CameraAdapterEvent>(
        new BoundedChannelOptions(EventCapacity) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private Task? _loop;
    private Socket? _connected;
    private volatile CameraConnectionState _state = CameraConnectionState.Stopped;

    internal SickCameraTcpAdapter(SickCameraEndpoint endpoint, TimeProvider time, ILogger logger, CameraLineLog? lineLog = null)
    {
        _endpoint = endpoint;
        _time = time;
        _logger = logger;
        _lineLog = lineLog;
    }

    /// <summary>
    /// The real adapter for validated options. Refused unless the configuration both
    /// selects <see cref="CameraOptions.SickTcpMode"/> and records the Owner's
    /// approval to connect, with a literal device address.
    /// </summary>
    public static SickCameraTcpAdapter Create(
        CameraOptions options, TimeProvider time, ILogger<SickCameraTcpAdapter> logger, CameraLineLog? lineLog = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var validation = new CameraOptionsValidator().Validate(null, options);
        if (validation.Failed)
        {
            throw new InvalidOperationException("The Camera configuration is invalid: " + validation.FailureMessage);
        }

        if (!options.UsesRealCamera || !options.RealDeviceConnectionApproved
            || !CameraOptionsValidator.TryEndpointAddress(options.Host, out var address))
        {
            throw new InvalidOperationException(
                "The real Camera adapter is disabled: Camera:Mode is not SickTcp or the connection is not approved.");
        }

        return new SickCameraTcpAdapter(
            new SickCameraEndpoint(
                address, options.Port, TimeSpan.FromSeconds(options.ConnectTimeoutSeconds),
                TimeSpan.FromMilliseconds(options.ReconnectDelayMilliseconds),
                TimeSpan.FromMilliseconds(options.MaxReconnectDelayMilliseconds)),
            time, logger, lineLog);
    }

    public ChannelReader<CameraAdapterEvent> Events => _events.Reader;

    public CameraConnectionState State => _state;

    /// <summary>Starts connecting in the background. Once only.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            if (_loop is not null)
            {
                throw new InvalidOperationException("The Camera adapter was already started.");
            }

            _loop = Task.Run(() => RunAsync(_stop.Token));
        }
    }

    /// <summary>Closes the connection and completes <see cref="Events"/>. Sends nothing to the Camera.</summary>
    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (!_stop.IsCancellationRequested)
            {
                _stop.Cancel();
            }

            loop = _loop;
        }

        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }

        _events.Writer.TryComplete();
        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        var next = _endpoint.ReconnectDelay;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var connected = await ConnectAndReadAsync(stop).ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                {
                    break;
                }

                // After a connection the pause starts again at the first value; each failed attempt doubles it.
                var pause = connected ? _endpoint.ReconnectDelay : next;
                next = connected ? _endpoint.ReconnectDelay : Min(next + next, _endpoint.MaxReconnectDelay);
                await Task.Delay(pause, _time, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            await PublishStateAsync(CameraConnectionState.Stopped, CameraConnectionReasons.Stopped).ConfigureAwait(false);
        }
    }

    /// <summary>One connection attempt and, if it succeeds, reading until it ends. True when it was connected.</summary>
    private async Task<bool> ConnectAndReadAsync(CancellationToken stop)
    {
        await PublishStateAsync(CameraConnectionState.Connecting, CameraConnectionReasons.Connecting).ConfigureAwait(false);
        using var socket = new Socket(_endpoint.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        EnableKeepAlive(socket);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(_endpoint.ConnectTimeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(_endpoint.Address, _endpoint.Port), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                await PublishStateAsync(CameraConnectionState.Disconnected, CameraConnectionReasons.ConnectTimeout).ConfigureAwait(false);
                return false;
            }
        }
        catch (SocketException)
        {
            await PublishStateAsync(CameraConnectionState.Disconnected, CameraConnectionReasons.ConnectFailed).ConfigureAwait(false);
            return false;
        }

        Volatile.Write(ref _connected, socket);
        await PublishStateAsync(CameraConnectionState.Connected, CameraConnectionReasons.Connected).ConfigureAwait(false);
        var reader = new CameraLineReader(_lineLog);
        var reason = CameraConnectionReasons.ConnectionLost;
        var buffer = new byte[ReadBufferBytes];
        try
        {
            while (true)
            {
                var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, stop).ConfigureAwait(false);
                if (read == 0)
                {
                    reason = CameraConnectionReasons.ClosedByCamera;
                    break;
                }

                var at = _time.GetUtcNow();
                var stamp = _time.GetTimestamp();
                foreach (var result in reader.Feed(buffer.AsSpan(0, read), at))
                {
                    await PublishFrameAsync(result, at, stamp).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            reason = CameraConnectionReasons.Stopped;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            reason = stop.IsCancellationRequested ? CameraConnectionReasons.Stopped : CameraConnectionReasons.ConnectionLost;
        }

        Volatile.Write(ref _connected, null);

        // A frame cut off by the end of the connection is a fault, never a scan.
        var closedAt = _time.GetUtcNow();
        if (reader.Close(closedAt) is { } unfinished)
        {
            await PublishFrameAsync(unfinished, closedAt, _time.GetTimestamp()).ConfigureAwait(false);
        }

        if (reason != CameraConnectionReasons.Stopped)
        {
            await PublishStateAsync(CameraConnectionState.Disconnected, reason).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Sends one line (a trigger) to the Camera, LF-terminated. False when not connected or the send failed or took
    /// longer than <paramref name="timeout"/>; the connection itself is left to the reading loop. Printable ASCII only.
    /// </summary>
    public async ValueTask<bool> SendLineAsync(string line, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length is 0 or > 256 || line.Any(c => c is < ' ' or > '~'))
        {
            throw new ArgumentException("A line to the Camera is 1 to 256 printable ASCII characters.", nameof(line));
        }

        var bytes = System.Text.Encoding.ASCII.GetBytes(line + "\n");
        if (Volatile.Read(ref _connected) is null)
        {
            return false;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await _sendGate.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            // Read again under the gate: the connection may have ended meanwhile.
            if (Volatile.Read(ref _connected) is not { } socket)
            {
                return false;
            }

            var sent = 0;
            while (sent < bytes.Length)
            {
                sent += await socket.SendAsync(bytes.AsMemory(sent), SocketFlags.None, limit.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async ValueTask PublishFrameAsync(CameraLineResult result, DateTimeOffset at, long stamp)
    {
        if (result.IsFault)
        {
            _logger.LogWarning("Camera frame could not be used: {FaultCode}", result.FaultCode);
        }

        await PublishAsync(new CameraFrameEvent(result, at) { Timestamp = stamp }).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for room while running (the socket is not read meanwhile, nothing is dropped).
    /// Once the adapter is being disposed nobody may be reading any more: then only
    /// what fits is delivered.
    /// </summary>
    private async ValueTask PublishAsync(CameraAdapterEvent item)
    {
        if (_events.Writer.TryWrite(item))
        {
            return;
        }

        try
        {
            await _events.Writer.WriteAsync(item, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Camera event not delivered: the adapter was stopped while its events were not being read.");
        }
    }

    private async ValueTask PublishStateAsync(CameraConnectionState state, string reason)
    {
        _state = state;
        if (state is CameraConnectionState.Disconnected)
        {
            _logger.LogWarning("Camera connection {State}: {Reason}. Endpoint={Address}:{Port}", state, reason, _endpoint.Address, _endpoint.Port);
        }
        else
        {
            _logger.LogInformation("Camera connection {State}: {Reason}. Endpoint={Address}:{Port}", state, reason, _endpoint.Address, _endpoint.Port);
        }

        await PublishAsync(new CameraConnectionEvent(state, reason, _time.GetUtcNow())).ConfigureAwait(false);
    }

    private static void EnableKeepAlive(Socket socket)
    {
        // Detects a Camera that disappears without closing the connection (power or cable loss):
        // first probe after 10 s of silence, then every 2 s, given up after 3 lost probes.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
            // Older platforms: the system keep-alive timing applies.
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
