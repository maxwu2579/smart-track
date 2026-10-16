using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>
/// The part of Mitsubishi MX Component's <c>ActUtlType</c> control the Reject driver
/// uses, and nothing more: open the logical station, set one device, close. Return
/// values are MX Component's: 0 is success, anything else an error code.
/// An implementation owns its own threading, as the installed SDK requires (P-16);
/// the driver calls it one call at a time and never closes it while a call runs.
/// Reading devices, resetting the Reject bit and any other device are deliberately
/// not part of it.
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
/// The real Reject driver for a Mitsubishi PLC through MX Component (Phase 2,
/// development; selected only by <c>Plc:Mode=MxComponent</c> with
/// <c>Plc:RealDeviceWriteApproved=true</c>).
///
/// It writes only with a confirmed <see cref="PlcOptions.RejectSignalBehaviour"/>; in this
/// build none is accepted (ON only versus ON then OFF is unresolved, P-15), so it writes
/// nothing. With <c>OnOnly</c>, one call writes ON (1) to the configured Reject device
/// once, for example <c>M420</c> or <c>M430</c>; it never writes OFF and never pulses.
/// It never retries; the at-most-once rule per RED request stays with
/// <see cref="RejectDispatcher"/> and <see cref="DispatchAttemptGuard"/>.
///
/// Results (what <see cref="DriverResult"/> means here):
/// - Acknowledged: MX Component returned 0 for the write. That is the API's
///   acknowledgement only, never proof of a physical rejection.
/// - Failed: known that nothing was written (signal behaviour not confirmed, MX
///   Component unavailable or its session could not be created, the station could
///   not be opened, a previous call is still running, or the driver is closed).
/// - Uncertain: the write was attempted and its effect is unknown (an error code,
///   an exception or no answer in time). Not resent.
/// Calls are made one at a time; whoever holds the call gate owns the session.
/// Closing the driver never closes a session a call is still using: that call
/// closes it when it ends.
/// </summary>
public sealed class MxComponentRejectDriver : IRejectDriver, IDisposable
{
    private const int SignalOn = 1;

    private readonly PlcOptions _options;
    private readonly IMxComponentSessionFactory _factory;
    private readonly ILogger<MxComponentRejectDriver> _logger;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifecycle = new();
    private IMxComponentSession? _session;
    private volatile bool _disposed;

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

        if (!_options.RejectSignalConfirmed)
        {
            _logger.LogError(
                "Reject not written: whether the Reject signal is set ON only or ON then OFF is not confirmed. SourceEventId={SourceEventId}",
                sourceEventId);
            return DriverResult.Failed;
        }

        if (_disposed)
        {
            _logger.LogWarning("Reject not written: the PLC driver is closed. SourceEventId={SourceEventId}", sourceEventId);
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
                IMxComponentSession? session;
                string reason;
                try
                {
                    session = _factory.TryCreate(_options.LogicalStationNumber, out reason);
                }
                catch (Exception exception)
                {
                    // For example a COM class that is not registered or cannot be loaded: nothing was opened.
                    session = null;
                    reason = $"creating the MX Component session raised {exception.GetType().Name}.";
                }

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
                    _ = open.ContinueWith(_ => { Discard(session); ReleaseGate(); }, TaskScheduler.Default);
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

            // The write starts under the same lock Dispose uses to mark the driver closed, so a close requested
            // while Open (or the wait for the gate) was running is always seen here: nothing is written, and the
            // session is closed once by ReleaseGate now that no call uses it.
            var current = _session;
            Task<int> write;
            lock (_lifecycle)
            {
                if (_disposed)
                {
                    _logger.LogWarning("Reject not written: the PLC driver was closed before the write started. SourceEventId={SourceEventId}",
                        sourceEventId);
                    return DriverResult.Failed;
                }

                write = Bounded(() => current.SetDevice(_options.RejectDevice, SignalOn));
            }

            if (!await CompletesAsync(write, cancellationToken).ConfigureAwait(false))
            {
                keepGate = true;
                _ = write.ContinueWith(_ => { ResetSession(current); ReleaseGate(); }, TaskScheduler.Default);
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
                ReleaseGate();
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

    // Ends a call. If the driver was closed meanwhile, the call that held the session closes it
    // now that nothing uses it; a later call sees the driver closed and writes nothing.
    private void ReleaseGate()
    {
        lock (_lifecycle)
        {
            if (!_disposed)
            {
                _gate.Release();
                return;
            }
        }

        var session = _session;
        _session = null;
        if (session is not null)
        {
            Discard(session);
        }

        _gate.Release();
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
    /// Closes the driver without closing a session underneath a call. When no call is
    /// running, the session is closed here (bounded by the operation timeout). When a call
    /// is running, including one that did not answer in time, Dispose returns at once and
    /// that call closes the session when it ends; no new call starts. A call's outcome is
    /// never changed and nothing is retried.
    /// </summary>
    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_gate.Wait(0))
            {
                _logger.LogInformation("PLC driver closed while a call is running: the session is closed when that call ends.");
                return;
            }
        }

        var session = _session;
        _session = null;
        if (session is not null)
        {
            var closing = Bounded(() =>
            {
                Discard(session);
                return 0;
            });
            if (!closing.Wait(_timeout))
            {
                _logger.LogWarning("Closing the MX Component session did not finish in time; it continues in the background.");
            }
        }

        // Requests still waiting now see the driver closed and write nothing.
        _gate.Release();
    }
}
