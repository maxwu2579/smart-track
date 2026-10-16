using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>
/// The part of Mitsubishi MX Component's <c>ActUtlType</c> control the Reject driver
/// uses, and nothing more: open the logical station, set one device, close. Return
/// values are MX Component's: 0 is success, anything else an error code.
/// An implementation owns its own threading (the COM control expects a single
/// apartment thread). Reading devices, resetting the Reject bit and any other
/// device are deliberately not part of it.
/// </summary>
public interface IMxComponentSession : IDisposable
{
    int Open();

    int SetDevice(string device, int value);

    int Close();
}

/// <summary>Creates sessions for one logical station, or says why MX Component cannot be used.</summary>
public interface IMxComponentSessionFactory
{
    IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason);

    /// <summary>Whether MX Component can be used at all. Opens nothing and writes nothing.</summary>
    bool IsAvailable(out string unavailableReason);
}

/// <summary>
/// The only factory in this build. MX Component is not installed on the development
/// PC and its COM binding (ActUtlType vs ActUtlType64, bitness for the .NET 10
/// client, apartment threading) is unverified (P-16), so no binding is guessed:
/// every request is refused before anything is sent.
/// </summary>
public sealed class UnavailableMxComponentSessionFactory : IMxComponentSessionFactory
{
    private const string Reason = "MX Component is not available in this build: the ActUtlType binding is not implemented until"
        + " the SDK is installed and its version, bitness and threading are verified (P-16).";

    public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
    {
        unavailableReason = Reason;
        return null;
    }

    public bool IsAvailable(out string unavailableReason)
    {
        unavailableReason = Reason;
        return false;
    }
}

/// <summary>
/// The real Reject driver for a Mitsubishi PLC through MX Component (Phase 2,
/// development; selected only by <c>Plc:Mode=MxComponent</c> with
/// <c>Plc:RealDeviceWriteApproved=true</c>).
///
/// One call writes ON (1) to the configured Reject device once, for example
/// <c>M420</c> or <c>M430</c>. It never writes OFF, never pulses and never resets
/// the bit: the PLC program owns the reset and the mechanical action. It never
/// retries; the at-most-once rule per RED request stays with
/// <see cref="RejectDispatcher"/> and <see cref="DispatchAttemptGuard"/>.
///
/// Results (what <see cref="DriverResult"/> means here):
/// - Acknowledged: MX Component returned 0 for the write. That is the API's
///   acknowledgement only, never proof of a physical rejection.
/// - Failed: known that nothing was written (MX Component unavailable, the station
///   could not be opened, or a previous call is still running).
/// - Uncertain: the write was attempted and its effect is unknown (an error code,
///   an exception or no answer in time). Not resent.
/// Calls are made one at a time.
/// </summary>
public sealed class MxComponentRejectDriver : IRejectDriver, IDisposable
{
    private const int SignalOn = 1;

    private readonly PlcOptions _options;
    private readonly IMxComponentSessionFactory _factory;
    private readonly ILogger<MxComponentRejectDriver> _logger;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IMxComponentSession? _session;
    private bool _disposed;

    public MxComponentRejectDriver(
        IOptions<PlcOptions> options, IMxComponentSessionFactory factory, ILogger<MxComponentRejectDriver> logger)
    {
        _options = options.Value;
        _factory = factory;
        _logger = logger;
        _timeout = TimeSpan.FromSeconds(_options.OperationTimeoutSeconds);
    }

    public string RejectDevice => _options.RejectDevice;

    public string DisplayName => $"MX Component ({_options.RejectDevice})";

    public async Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken)
    {
        if (!_options.UsesRealPlc || !_options.RealDeviceWriteApproved || !PlcOptions.IsValidRejectDevice(_options.RejectDevice))
        {
            _logger.LogError("Reject not written: the MX Component driver is not enabled and approved. SourceEventId={SourceEventId}", sourceEventId);
            return DriverResult.Failed;
        }

        // A call still running (for example one that did not answer in time) keeps the gate: nothing new is started.
        bool entered;
        try
        {
            entered = await _gate.WaitAsync(_timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            entered = false;
        }

        if (!entered)
        {
            _logger.LogWarning("Reject not written: a previous PLC call has not finished. SourceEventId={SourceEventId}", sourceEventId);
            return DriverResult.Failed;
        }

        var keepGate = false;
        try
        {
            if (_disposed)
            {
                _logger.LogWarning("Reject not written: the PLC driver is closed. SourceEventId={SourceEventId}", sourceEventId);
                return DriverResult.Failed;
            }

            if (_session is null)
            {
                var session = _factory.TryCreate(_options.LogicalStationNumber, out var reason);
                if (session is null)
                {
                    _logger.LogError("Reject not written: {Reason} SourceEventId={SourceEventId}", reason, sourceEventId);
                    return DriverResult.Failed;
                }

                var open = Bounded(session.Open);
                if (!await CompletesAsync(open, cancellationToken).ConfigureAwait(false))
                {
                    // Open did not answer; no write was attempted. The gate is released when it ends.
                    keepGate = true;
                    _ = open.ContinueWith(_ => { Discard(session); _gate.Release(); }, TaskScheduler.Default);
                    _logger.LogWarning("Reject not written: opening logical station {Station} did not answer in time. SourceEventId={SourceEventId}",
                        _options.LogicalStationNumber, sourceEventId);
                    return DriverResult.Failed;
                }

                var opened = open.IsCompletedSuccessfully ? open.Result : int.MinValue;
                if (opened != 0)
                {
                    Discard(session);
                    _logger.LogWarning("Reject not written: opening logical station {Station} failed (0x{Code:X8}). SourceEventId={SourceEventId}",
                        _options.LogicalStationNumber, opened, sourceEventId);
                    return DriverResult.Failed;
                }

                _session = session;
            }

            var current = _session;
            var write = Bounded(() => current.SetDevice(_options.RejectDevice, SignalOn));
            if (!await CompletesAsync(write, cancellationToken).ConfigureAwait(false))
            {
                keepGate = true;
                _ = write.ContinueWith(_ => { ResetSession(current); _gate.Release(); }, TaskScheduler.Default);
                _logger.LogWarning("Reject write to {Device} did not answer in time: outcome unknown, not resent. SourceEventId={SourceEventId}",
                    _options.RejectDevice, sourceEventId);
                return DriverResult.Uncertain;
            }

            if (!write.IsCompletedSuccessfully)
            {
                ResetSession(current);
                _logger.LogWarning("Reject write to {Device} raised {ExceptionType}: outcome unknown, not resent. SourceEventId={SourceEventId}",
                    _options.RejectDevice, write.Exception?.InnerException?.GetType().Name, sourceEventId);
                return DriverResult.Uncertain;
            }

            if (write.Result != 0)
            {
                ResetSession(current);
                _logger.LogWarning("Reject write to {Device} returned 0x{Code:X8}: outcome unknown, not resent. SourceEventId={SourceEventId}",
                    _options.RejectDevice, write.Result, sourceEventId);
                return DriverResult.Uncertain;
            }

            _logger.LogInformation("Reject signal {Device} set ON (MX Component acknowledged the write; not a confirmed physical rejection). SourceEventId={SourceEventId}",
                _options.RejectDevice, sourceEventId);
            return DriverResult.Acknowledged;
        }
        finally
        {
            if (!keepGate)
            {
                _gate.Release();
            }
        }
    }

    // A blocking vendor call on its own thread, so a call that never returns cannot hold the caller.
    private static Task<int> Bounded(Func<int> call) =>
        Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private async Task<bool> CompletesAsync(Task call, CancellationToken cancellationToken)
    {
        try
        {
            var finished = await Task.WhenAny(call, Task.Delay(_timeout, cancellationToken)).ConfigureAwait(false);
            return finished == call;
        }
        catch (OperationCanceledException)
        {
            return call.IsCompleted;
        }
    }

    private void ResetSession(IMxComponentSession session)
    {
        if (ReferenceEquals(_session, session))
        {
            _session = null;
        }

        Discard(session);
    }

    private static void Discard(IMxComponentSession session)
    {
        try
        {
            session.Close();
        }
        catch (Exception)
        {
            // Closing a broken station must not hide the outcome already decided.
        }

        session.Dispose();
    }

    /// <summary>
    /// RELEASE GATE for any real MX Component binding (independent review): this closes the
    /// session without coordinating with a write that may still be running on it (for example
    /// one that did not answer in time). Before a real binding is enabled, Stop/Dispose must
    /// wait for or safely detach from an in-flight write, must never dispose a session a write
    /// is still using, and must keep timeouts UNCERTAIN and never retried. Not solved here on
    /// purpose: it depends on the real SDK's threading (P-16).
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_session is { } session)
        {
            _session = null;
            Discard(session);
        }
    }
}
