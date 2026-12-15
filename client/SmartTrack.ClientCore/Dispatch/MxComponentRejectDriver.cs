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

    /// <summary>
    /// Writes only if <paramref name="mayStart"/> still allows it at the moment the vendor call would begin,
    /// evaluated on the thread that makes the call (for the COM binding: inside the STA work item). Throws
    /// <see cref="RejectWriteNotStartedException"/> otherwise: nothing was written.
    /// </summary>
    int SetDeviceIfStillAllowed(string device, int value, Func<bool> mayStart) =>
        mayStart() ? SetDevice(device, value) : throw new RejectWriteNotStartedException();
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
/// It writes only when every write condition of <see cref="PlcOptions.WriteBlockReason"/> is met
/// (ON-only semantics, the confirmed field interface, a Reject time window, the Owner's
/// approval); otherwise it opens nothing and writes nothing. One call writes ON (1) to the
/// configured Reject device once, for example <c>M420</c>; it never writes OFF and never
/// pulses. It never retries; the at-most-once rule per RED request stays with
/// <see cref="RejectDispatcher"/> and <see cref="DispatchAttemptGuard"/>. After an
/// uncertain write the <see cref="RejectInterlock"/> blocks every further write until an
/// operator resumes; resuming resends nothing.
///
/// Results (what <see cref="DriverResult"/> means here):
/// - Acknowledged: MX Component returned 0 for the write. That is the API's
///   acknowledgement only, never proof of a physical rejection.
/// - Failed: known that nothing was written (signal behaviour not confirmed, MX
///   Component unavailable or its session could not be created, the station could
///   not be opened, a previous call is still running, the interlock is latched, or the
///   driver is closed).
/// - Uncertain: the write was attempted and its effect is unknown (an error code,
///   an exception or no answer in time). Not resent.
/// Calls are made one at a time; whoever holds the call gate owns the session.
/// Closing the driver never closes a session a call is still using: that call
/// closes it when it ends.
/// </summary>
public sealed partial class MxComponentRejectDriver : IRejectDriver, IDisposable
{
    private const int SignalOn = 1;

    private readonly PlcOptions _options;
    private readonly IMxComponentSessionFactory _factory;
    private readonly ILogger<MxComponentRejectDriver> _logger;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifecycle = new();
    private readonly RejectInterlock _interlock;
    private IMxComponentSession? _session;
    private volatile bool _disposed;

    public MxComponentRejectDriver(
        IOptions<PlcOptions> options, IMxComponentSessionFactory factory, ILogger<MxComponentRejectDriver> logger,
        RejectInterlock? interlock = null)
    {
        _options = options.Value;
        _factory = factory;
        _logger = logger;
        _interlock = interlock ?? new RejectInterlock();
        _timeout = TimeSpan.FromSeconds(_options.OperationTimeoutSeconds);
    }

    public string RejectDevice => _options.RejectDevice;

    public string DisplayName => $"MX Component ({_options.RejectDevice})";

    /// <summary>The window within which a scan's Reject may still be written (configuration; no default).</summary>
    public TimeSpan? RejectTimeWindow => _options.RejectTimeWindow;

    public RejectInterlock Interlock => _interlock;

    /// <summary>
    /// For display only: a PLC call, or the clean-up after an uncertain write, has not ended yet, so
    /// <see cref="ResumeAfterUncertain"/> would refuse now. A snapshot that may change at once; the resume
    /// itself still decides. Changes nothing.
    /// </summary>
    public bool CallInProgress => _gate.CurrentCount == 0;

    /// <summary>
    /// Clears the uncertain-write interlock after an operator checked the item. Writes nothing and resends
    /// nothing. Returns null when cleared, otherwise why not.
    /// </summary>
    public string? ResumeAfterUncertain()
    {
        // A PLC call that has not returned (including an UNCERTAIN write still running) keeps the gate: no resume until
        // it ends. Holding the gate meanwhile also keeps new requests out while the block is lifted.
        if (!_gate.Wait(0))
        {
            return "a PLC call has not returned yet; Reject output stays blocked. Try again when it has ended.";
        }

        try
        {
            var problem = _interlock.Resume();
            if (problem is null)
            {
                _logger.LogWarning("Reject output resumed by the operator after an uncertain write. Nothing was resent.");
            }

            return problem;
        }
        finally
        {
            ReleaseGate();
        }
    }

    /// <summary>
    /// Opens the logical station when production starts, so the first Reject does not wait for Open. Writes
    /// nothing. Only when every write condition is met; a failure is logged and the next request tries again.
    /// </summary>
    public async Task PrepareAsync(CancellationToken cancellationToken) =>
        _ = await PrepareWithResultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<PlcPreparationResult> PrepareWithResultAsync(CancellationToken cancellationToken)
    {
        PlcPreparationResult Result(bool ok, int? code, string reason) => new(ok, _options.LogicalStationNumber, code, reason);
        if (_options.WriteBlockReason is not null || _disposed || _interlock.IsLatched)
        {
            return Result(false, null, _options.WriteBlockReason ?? (_disposed ? "the PLC driver is closed." : "the Reject interlock is latched."));
        }

        bool entered;
        try
        {
            entered = await _gate.WaitAsync(_timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Result(false, null, "cancelled; nothing written.");
        }

        if (!entered)
        {
            return Result(false, null, "the PLC is busy (wait timed out); nothing written.");
        }

        var keepGate = false;
        try
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return Result(false, null, "cancelled or the driver is closed; nothing written.");
            }
            if (_session is not null) return Result(true, 0, "session already open (no write; not a live link check).");
            var opened = await OpenStationAsync(_options.LogicalStationNumber, "Reject preparation", null, cancellationToken).ConfigureAwait(false);
            keepGate = opened.Result == Opening.FailedKeepGate;
            if (opened.Result == Opening.Ready) _session = opened.Session;
            return Result(opened.Result == Opening.Ready, opened.OpenCode,
                opened.Result == Opening.Ready ? "session opened (no write; not a live link check)." : opened.Reason);
        }
        finally
        {
            if (!keepGate)
            {
                ReleaseGate();
            }
        }
    }

    public Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken) =>
        SendRejectAsync(sourceEventId, attemptId, deadline: null, cancellationToken);

    /// <summary>
    /// One Reject write for an authorised request, at most once, never after <paramref name="deadline"/>. The
    /// deadline is checked before and after waiting for the device, after opening the station, and finally on the
    /// device's own thread immediately before the vendor call. Once the vendor call has begun it cannot be stopped:
    /// an unclear outcome from then on is UNCERTAIN and latches the interlock.
    /// </summary>
    public Task<DriverResult> SendRejectAsync(
        Guid sourceEventId, Guid attemptId, RejectDeadline? deadline, CancellationToken cancellationToken) =>
        SendRejectAsync(sourceEventId, attemptId, deadline, null, cancellationToken);

    /// <summary>
    /// As above; with a <paramref name="bottle"/> (trigger mode) its number is written to its D register first, on the
    /// same station and under the same conditions. When that write is refused, fails or does not answer in time, the
    /// Reject signal is NOT written (Failed): the PLC could not tell which bottle it is for. Nothing is retried.
    /// </summary>
    public async Task<DriverResult> SendRejectAsync(
        Guid sourceEventId, Guid attemptId, RejectDeadline? deadline, RejectBottle? bottle, CancellationToken cancellationToken)
    {
        if (_options.WriteBlockReason is { } blocked)
        {
            _logger.LogError("Reject not written: {Reason} SourceEventId={SourceEventId}", blocked, sourceEventId);
            return DriverResult.Failed;
        }

        if (_interlock.IsLatched)
        {
            _logger.LogError(
                "Reject not written: Reject output is blocked after an earlier uncertain write until an operator resumes."
                + " SourceEventId={SourceEventId}", sourceEventId);
            return DriverResult.Failed;
        }

        if (_disposed)
        {
            _logger.LogWarning("Reject not written: the PLC driver is closed. SourceEventId={SourceEventId}", sourceEventId);
            return DriverResult.Failed;
        }

        if (Expired(deadline, sourceEventId, "before waiting for the device"))
        {
            return DriverResult.Failed;
        }

        // A call still running (for example one that did not answer in time) keeps the gate: nothing new is started.
        // The wait never outlasts the deadline.
        var wait = deadline is { } d && d.Remaining < _timeout ? d.Remaining : _timeout;
        bool entered;
        try
        {
            entered = wait > TimeSpan.Zero && await _gate.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            entered = false;
        }

        if (!entered)
        {
            _logger.LogWarning("Reject not written: a previous PLC call has not finished in time. SourceEventId={SourceEventId}", sourceEventId);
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
                var opening = await EnsureSessionAsync(sourceEventId, cancellationToken).ConfigureAwait(false);
                if (opening != Opening.Ready)
                {
                    keepGate = opening == Opening.FailedKeepGate;
                    return DriverResult.Failed;
                }
            }

            if (Expired(deadline, sourceEventId, "while waiting for the device or opening the station"))
            {
                return DriverResult.Failed;
            }

            // Write-ahead: recorded as in flight before the device call, so a process that ends during the write
            // restarts latched. Not recorded = not written.
            if (_interlock.BeginWrite(sourceEventId) is { } notRecorded)
            {
                _logger.LogError("Reject not written: {Reason} SourceEventId={SourceEventId}", notRecorded, sourceEventId);
                return DriverResult.Failed;
            }

            // Set above (EnsureSessionAsync returned Ready) or kept from an earlier call; only this gate holder changes it.
            var current = _session!;
            if (bottle is not null)
            {
                var (written, holdGate) = await WriteBottleNumberAsync(current, bottle, sourceEventId, deadline, cancellationToken).ConfigureAwait(false);
                if (!written)
                {
                    keepGate = holdGate;
                    return DriverResult.Failed;
                }
            }

            var ticket = new WriteTicket();
            bool MayStart() => ticket.TryStart(() =>
                !_disposed && !_interlock.IsLatched && !(deadline?.IsExpired ?? false) && !cancellationToken.IsCancellationRequested);

            Task<int> write;
            lock (_lifecycle)
            {
                // Dispose marks the driver closed under the same lock: a close requested meanwhile is always seen here.
                if (_disposed)
                {
                    _interlock.EndWrite(sourceEventId);
                    _logger.LogWarning("Reject not written: the PLC driver was closed before the write started. SourceEventId={SourceEventId}",
                        sourceEventId);
                    return DriverResult.Failed;
                }

                write = Bounded(() => current.SetDeviceIfStillAllowed(_options.RejectDevice, SignalOn, MayStart));
            }

            if (!await CompletesAsync(write, cancellationToken).ConfigureAwait(false))
            {
                keepGate = true;
                if (ticket.TryAbandon())
                {
                    // Still queued, not started: it never will (MayStart now refuses). Known: nothing written. The gate is
                    // kept until the queued item has been refused, so nothing overtakes it.
                    _ = write.ContinueWith(_ => { _interlock.EndWrite(sourceEventId); ReleaseGate(); }, TaskScheduler.Default);
                    _logger.LogWarning("Reject not written: the write was still queued when the wait ended; it will not start. SourceEventId={SourceEventId}",
                        sourceEventId);
                    return DriverResult.Failed;
                }

                // Started: the vendor call is running and cannot be stopped. Latched (persisted) first; a late answer only
                // ends the call (session closed, gate released); it never changes this outcome and never clears the interlock.
                Latch(sourceEventId, "a Reject write did not answer in time.");
                _logger.LogWarning("Reject write to {Device} did not answer in time: outcome unknown, not resent. SourceEventId={SourceEventId}",
                    _options.RejectDevice, sourceEventId);
                _ = write.ContinueWith(_ => { ResetSession(current); ReleaseGate(); }, TaskScheduler.Default);
                return DriverResult.Uncertain;
            }

            if (write.Exception?.InnerException is RejectWriteNotStartedException)
            {
                _interlock.EndWrite(sourceEventId);
                _logger.LogWarning("Reject not written: refused on the device thread just before the call (deadline, interlock,"
                    + " closing or cancellation). SourceEventId={SourceEventId}", sourceEventId);
                return DriverResult.Failed;
            }

            if (!write.IsCompletedSuccessfully || write.Result != 0)
            {
                var failure = write.IsCompletedSuccessfully
                    ? $"returned error code 0x{write.Result:X8}"
                    : $"raised {write.Exception?.InnerException?.GetType().Name}";

                // The outcome is decided and the interlock persisted before any clean-up.
                Latch(sourceEventId, $"a Reject write {failure}.");
                _logger.LogWarning("Reject write to {Device} {Failure}: outcome unknown, not resent. SourceEventId={SourceEventId}",
                    _options.RejectDevice, failure, sourceEventId);

                // Closing and releasing the session may block. It runs off this path, so UNCERTAIN is returned (and
                // reported) now, and it keeps the call gate until it ends: no new write and no resume meanwhile, and the
                // session is never released concurrently. Nothing is written by it and nothing is retried.
                keepGate = true;
                _ = Task.Factory.StartNew(
                    () => { ResetSession(current); ReleaseGate(); },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return DriverResult.Uncertain;
            }

            if (_options.UsesPulse)
            {
                // "10": the 1 was acknowledged, so the Reject was sent. Now the 0, after the pulse time. The in-flight record
                // stays until the 0 is acknowledged, so a process that ends meanwhile restarts latched.
                var (problem, off) = await ReleasePulseAsync(current, _options.RejectDevice, _options.RejectPulseMilliseconds).ConfigureAwait(false);
                if (problem is not null)
                {
                    LatchStuck(sourceEventId, _options.RejectDevice, problem);
                    keepGate = true;
                    _ = off.ContinueWith(_ => { ResetSession(current); ReleaseGate(); }, TaskScheduler.Default);
                    return DriverResult.Acknowledged;
                }
            }

            _interlock.EndWrite(sourceEventId);
            _logger.LogInformation("Reject signal {Device} set ({Signal}; MX Component acknowledged Code=0x00000000; not a confirmed physical rejection). SourceEventId={SourceEventId}",
                _options.RejectDevice, _options.UsesPulse ? $"1, then 0 after {_options.RejectPulseMilliseconds} ms" : "1", sourceEventId);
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

    /// <summary>
    /// Writes the bottle's number before its Reject (under the gate, after the write-ahead record). Returns whether it
    /// was acknowledged; when not, the in-flight record is ended (no Reject signal was written) and, when a call may
    /// still be running, it keeps the gate (<c>HoldGate</c>) until that call ends and the session is reset.
    /// </summary>
    private async Task<(bool Written, bool HoldGate)> WriteBottleNumberAsync(
        IMxComponentSession current, RejectBottle bottle, Guid sourceEventId, RejectDeadline? deadline, CancellationToken cancellationToken)
    {
        if (BottleNumberDevicePattern().IsMatch(bottle.Device) is false)
        {
            _interlock.EndWrite(sourceEventId);
            _logger.LogError("Reject not written: the bottle number register is not a D register. SourceEventId={SourceEventId}", sourceEventId);
            return (false, false);
        }

        var ticket = new WriteTicket();
        bool MayStart() => ticket.TryStart(() =>
            !_disposed && !_interlock.IsLatched && !(deadline?.IsExpired ?? false) && !cancellationToken.IsCancellationRequested);

        Task<int> write;
        lock (_lifecycle)
        {
            if (_disposed)
            {
                _interlock.EndWrite(sourceEventId);
                _logger.LogWarning("Reject not written: the PLC driver was closed before the bottle number was written. SourceEventId={SourceEventId}",
                    sourceEventId);
                return (false, false);
            }

            write = Bounded(() => current.SetDeviceIfStillAllowed(bottle.Device, bottle.Number, MayStart));
        }

        if (!await CompletesAsync(write, cancellationToken).ConfigureAwait(false))
        {
            // Queued or running: either way no Reject signal follows. The gate is kept until the call has ended.
            ticket.TryAbandon();
            _logger.LogWarning("Reject not written: the bottle number {Number} to {Device} did not answer in time. SourceEventId={SourceEventId}",
                bottle.Shown, bottle.Device, sourceEventId);
            _ = write.ContinueWith(_ => { _interlock.EndWrite(sourceEventId); ResetSession(current); ReleaseGate(); }, TaskScheduler.Default);
            return (false, true);
        }

        if (write.Exception?.InnerException is RejectWriteNotStartedException)
        {
            _interlock.EndWrite(sourceEventId);
            _logger.LogWarning("Reject not written: refused just before the bottle number write (deadline, interlock, closing or"
                + " cancellation). SourceEventId={SourceEventId}", sourceEventId);
            return (false, false);
        }

        if (!write.IsCompletedSuccessfully || write.Result != 0)
        {
            var failure = write.IsCompletedSuccessfully
                ? $"returned error code 0x{write.Result:X8}"
                : $"raised {write.Exception?.InnerException?.GetType().Name}";
            _interlock.EndWrite(sourceEventId);
            _logger.LogWarning("Reject not written: the bottle number {Number} to {Device} {Failure}. SourceEventId={SourceEventId}",
                bottle.Shown, bottle.Device, failure, sourceEventId);
            _ = Task.Factory.StartNew(
                () => { ResetSession(current); ReleaseGate(); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return (false, true);
        }

        _logger.LogInformation("Bottle number {Number} written to {Device} before the Reject. SourceEventId={SourceEventId}",
            bottle.Shown, bottle.Device, sourceEventId);
        return (true, false);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^D(0|[1-9][0-9]{0,4})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex BottleNumberDevicePattern();

    /// <summary>
    /// The "0" of a "10" signal: waits <paramref name="pulseMilliseconds"/> after an acknowledged 1, then writes 0 once on
    /// the same session. Under the gate. Not cancellable by the caller (a 1 left without its 0 is worse than a late 0) and
    /// never retried. Returns null with the completed call when the 0 was acknowledged; otherwise why not, with the call
    /// (it may still be running: the caller keeps the gate until it ends).
    /// </summary>
    private async Task<(string? Problem, Task<int> Off)> ReleasePulseAsync(IMxComponentSession session, string device, int pulseMilliseconds)
    {
        await Task.Delay(pulseMilliseconds).ConfigureAwait(false);
        var off = Bounded(() => session.SetDevice(device, 0));
        if (!await CompletesAsync(off, CancellationToken.None).ConfigureAwait(false))
        {
            return ("the 0 did not answer in time", off);
        }

        return off.IsCompletedSuccessfully && off.Result == 0
            ? (null, off)
            : (off.IsCompletedSuccessfully ? $"the 0 returned error code 0x{off.Result:X8}" : $"the 0 raised {off.Exception?.InnerException?.GetType().Name}", off);
    }

    // After a "10" whose 0 was not acknowledged: the signal may still be 1, so no further write is made until an operator checks.
    private void LatchStuck(Guid id, string device, string problem)
    {
        _interlock.Latch(id,
            $"Reject output BLOCKED: {problem} after the 1 on {device}; {device} may still be 1. Check the machine, resume on the"
            + $" Console, then write 0 to {device} with PLC Test (0) if it is still 1.");
        _logger.LogError("Signal {Device}: {Problem} after an acknowledged 1; it may still be 1. Output blocked until an operator resumes. Id={Id}",
            device, problem, id);
    }

    /// <summary>
    /// One manual PLC test (Settings › PLC › Test): "1" = <c>SetDevice(device, 1)</c>, "0" = <c>SetDevice(device, 0)</c>
    /// (for example to bring back a signal left at 1), "10" = 1, then after the pulse time 0; each call at most once, on
    /// the logical station of <paramref name="request"/>, through the same device gate, STA session factory, write
    /// permission and Reject interlock as a production Reject. Never retried, never waits for a busy gate (a running
    /// PLC call refuses the test). The production session, if one is open, is closed first, so
    /// this process holds one station connection at a time; the test's own session is closed when the test ends.
    /// An outcome that is not known (error code, exception, no answer, cancellation after the call began) latches the
    /// persistent interlock exactly as an uncertain Reject does. Never touches a scan, a Reject Request or the backend.
    /// </summary>
    public async Task<PlcTestWriteResult> SendManualTestAsync(PlcManualTestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PlcTestWriteResult NotCalled(string reason, int? openCode = null) => new(PlcTestWriteOutcome.NotCalled, openCode, null, reason);

        if (_options.ManualTestBlockReason is { } blocked)
        {
            return new(PlcTestWriteOutcome.Blocked, null, null, blocked);
        }

        if (_interlock.IsLatched)
        {
            return new(PlcTestWriteOutcome.Blocked, null, null, "the Reject interlock is latched after an uncertain write; resume it on the Console first.");
        }

        if (_disposed)
        {
            return new(PlcTestWriteOutcome.Blocked, null, null, "the PLC driver is closed.");
        }

        // No waiting: a production call, its clean-up or an earlier test still holding the gate refuses the test.
        if (!_gate.Wait(0))
        {
            return new(PlcTestWriteOutcome.Blocked, null, null, "a PLC call (or its clean-up) has not ended yet.");
        }

        var keepGate = false;
        IMxComponentSession? test = null;
        try
        {
            if (_disposed)
            {
                return new(PlcTestWriteOutcome.Blocked, null, null, "the PLC driver is closed.");
            }

            if (_session is { } production)
            {
                // Production is stopped (checked by the caller); its open station is closed so only the test's is open.
                // Writes nothing. The next production start opens it again (PrepareAsync).
                _session = null;
                var closing = Bounded(() => { Discard(production); return 0; });
                if (!await CompletesAsync(closing, cancellationToken).ConfigureAwait(false))
                {
                    keepGate = true;
                    _ = closing.ContinueWith(_ => ReleaseGate(), TaskScheduler.Default);
                    return NotCalled("closing the production station did not finish in time (or the wait was cancelled); SetDevice was not called.");
                }
            }

            var (opening, session, openCode, reason) = await OpenStationAsync(
                request.LogicalStationNumber, "PLC test", request.Id, cancellationToken).ConfigureAwait(false);
            if (opening != Opening.Ready)
            {
                keepGate = opening == Opening.FailedKeepGate;
                return NotCalled(reason, openCode);
            }

            test = session!;
            if (_interlock.BeginWrite(request.Id) is { } notRecorded)
            {
                return NotCalled($"the in-flight record could not be written ({notRecorded}); SetDevice was not called.", 0);
            }

            var ticket = new WriteTicket();
            bool MayStart() => ticket.TryStart(() => !_disposed && !_interlock.IsLatched && !cancellationToken.IsCancellationRequested);

            Task<int> write;
            lock (_lifecycle)
            {
                if (_disposed)
                {
                    _interlock.EndWrite(request.Id);
                    return NotCalled("the PLC driver was closed before the write started; SetDevice was not called.", 0);
                }

                var current = test;
                write = Bounded(() => current.SetDeviceIfStillAllowed(request.Device, request.Value, MayStart));
            }

            var owned = test;
            test = null; // From here each path below closes the test session itself.
            keepGate = true;
            if (!await CompletesAsync(write, cancellationToken).ConfigureAwait(false))
            {
                if (ticket.TryAbandon())
                {
                    // Still queued: it never starts (MayStart refuses from now on). The gate is kept until it has been refused.
                    _ = write.ContinueWith(_ => { _interlock.EndWrite(request.Id); Discard(owned); ReleaseGate(); }, TaskScheduler.Default);
                    _logger.LogWarning("PLC test: the wait ended while the write was still queued; it will not start. TestId={TestId}", request.Id);
                    return new(PlcTestWriteOutcome.Abandoned, 0, null,
                        "the wait ended (time-out, cancellation or the window closing) while the write was still queued; the queued call was withdrawn and will never run.");
                }

                LatchTest(request, "did not answer in time (or the wait was cancelled after it began)");
                _ = write.ContinueWith(_ => { Discard(owned); ReleaseGate(); }, TaskScheduler.Default);
                return new(PlcTestWriteOutcome.Uncertain, 0, null,
                    "SetDevice began but did not answer in time (or the wait was cancelled); the PLC may have received it.");
            }

            if (write.Exception?.InnerException is RejectWriteNotStartedException)
            {
                _interlock.EndWrite(request.Id);
                _ = Task.Factory.StartNew(() => { Discard(owned); ReleaseGate(); },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return new(PlcTestWriteOutcome.Abandoned, 0, null,
                    "refused on the device thread just before the call (cancelled, closing or the interlock latched); SetDevice did not run.");
            }

            if (!write.IsCompletedSuccessfully || write.Result != 0)
            {
                int? code = write.IsCompletedSuccessfully ? write.Result : null;
                var failure = code is { } c ? $"returned error code 0x{c:X8}" : $"raised {write.Exception?.InnerException?.GetType().Name}";
                LatchTest(request, failure);
                _ = Task.Factory.StartNew(() => { Discard(owned); ReleaseGate(); },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return new(PlcTestWriteOutcome.Uncertain, 0, code, $"SetDevice {failure}; its effect is unknown.");
            }

            if (request.Kind == PlcTestKind.Pulse)
            {
                // "10": the 1 was acknowledged; the 0 follows after the pulse time, once, whatever the caller does meanwhile.
                var (problem, off) = await ReleasePulseAsync(owned, request.Device, request.PulseMilliseconds).ConfigureAwait(false);
                if (problem is not null)
                {
                    LatchStuck(request.Id, request.Device, problem);
                    _ = off.ContinueWith(_ => { Discard(owned); ReleaseGate(); }, TaskScheduler.Default);
                    return new(PlcTestWriteOutcome.Uncertain, 0, 0,
                        $"the 1 was acknowledged, but {problem}; {request.Device} may still be 1.");
                }
            }

            _interlock.EndWrite(request.Id);
            _logger.LogInformation("PLC test: {Signal} to {Device} on logical station {Station} acknowledged. TestId={TestId}",
                request.Describe, request.Device, request.LogicalStationNumber, request.Id);
            _ = Task.Factory.StartNew(() => { Discard(owned); ReleaseGate(); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return new(PlcTestWriteOutcome.Acknowledged, 0, 0,
                request.Kind == PlcTestKind.Pulse ? "MX Component acknowledged the 1 and the 0 (return code 0)." : "MX Component acknowledged the write (return code 0).");
        }
        finally
        {
            if (test is not null)
            {
                Discard(test);
            }

            if (!keepGate)
            {
                ReleaseGate();
            }
        }
    }

    private void LatchTest(PlcManualTestRequest request, string failure)
    {
        _interlock.Latch(request.Id,
            $"Reject output BLOCKED: a manual PLC test write SetDevice({request.Device}, {request.Value}) on logical station {request.LogicalStationNumber}"
            + $" {failure}; its outcome is unknown. Check the machine, then resume.");
        _logger.LogError("PLC test write to {Device} {Failure}: outcome unknown, not resent; Reject output blocked until an operator resumes."
            + " TestId={TestId}", request.Device, failure, request.Id);
    }

    private bool Expired(RejectDeadline? deadline, Guid sourceEventId, string when)
    {
        if (deadline is not { IsExpired: true } passed)
        {
            return false;
        }

        _logger.LogWarning("Reject not written: the Reject time window passed {When} ({Overdue} ms late). SourceEventId={SourceEventId}",
            when, (long)passed.Overdue.TotalMilliseconds, sourceEventId);
        return true;
    }

    /// <summary>
    /// One write's permission to begin. Exactly one of "started" (on the device thread, if every condition still
    /// holds) and "abandoned" (by the waiting caller, or by a failed condition) wins.
    /// </summary>
    private sealed class WriteTicket
    {
        private const int Pending = 0, Started = 1, Abandoned = 2;
        private int _state;

        public bool TryStart(Func<bool> stillAllowed)
        {
            if (Volatile.Read(ref _state) != Pending)
            {
                return false;
            }

            if (!stillAllowed())
            {
                Interlocked.CompareExchange(ref _state, Abandoned, Pending);
                return false;
            }

            return Interlocked.CompareExchange(ref _state, Started, Pending) == Pending;
        }

        public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Pending) is Pending or Abandoned;
    }

    private enum Opening
    {
        Ready,
        Failed,

        /// <summary>Creating or opening did not answer: the call that is still running keeps the gate.</summary>
        FailedKeepGate,
    }

    // Under the gate. Creates the session and opens the station, both off the caller's thread (never the UI
    // thread) and bounded; no write. On a failure nothing is kept; on no answer, the late answer discards it.
    private async Task<Opening> EnsureSessionAsync(Guid? sourceEventId, CancellationToken cancellationToken)
    {
        var (opening, session, _, _) = await OpenStationAsync(_options.LogicalStationNumber, "Reject", sourceEventId, cancellationToken)
            .ConfigureAwait(false);
        if (opening == Opening.Ready)
        {
            _session = session;
        }

        return opening;
    }

    // Under the gate. Creates a session for one logical station and opens it; no write. Returns the session only when
    // it is open (Ready); the Open return code when Open answered; the reason otherwise. Nothing is kept on a failure.
    private async Task<(Opening Result, IMxComponentSession? Session, int? OpenCode, string Reason)> OpenStationAsync(
        int station, string what, Guid? sourceEventId, CancellationToken cancellationToken)
    {
        var create = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    var created = _factory.TryCreate(station, out var why);
                    return (Session: created, Reason: why);
                }
                catch (Exception exception)
                {
                    // For example a COM class that is not registered or cannot be loaded: nothing was opened.
                    return (Session: (IMxComponentSession?)null, Reason: $"creating the MX Component session raised {exception.GetType().Name}.");
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (!await CompletesAsync(create, cancellationToken).ConfigureAwait(false))
        {
            _ = create.ContinueWith(t => { if (t.Result.Session is { } late) { Discard(late); } ReleaseGate(); }, TaskScheduler.Default);
            _logger.LogWarning("{What} not written: creating the MX Component session did not answer in time. SourceEventId={SourceEventId}",
                what, sourceEventId);
            return (Opening.FailedKeepGate, null, null,
                "creating the MX Component session did not answer in time (or the wait was cancelled); SetDevice was not called.");
        }

        var (session, reason) = create.Result;
        if (session is null)
        {
            _logger.LogError("{What} not written: {Reason} SourceEventId={SourceEventId}", what, reason, sourceEventId);
            return (Opening.Failed, null, null, reason);
        }

        var open = Bounded(session.Open);
        if (!await CompletesAsync(open, cancellationToken).ConfigureAwait(false))
        {
            // Open did not answer; no write was attempted. The gate is released when it ends.
            _ = open.ContinueWith(_ => { Discard(session); ReleaseGate(); }, TaskScheduler.Default);
            _logger.LogWarning("{What} not written: opening logical station {Station} did not answer in time. SourceEventId={SourceEventId}",
                what, station, sourceEventId);
            return (Opening.FailedKeepGate, null, null,
                $"opening logical station {station} did not answer in time (or the wait was cancelled); SetDevice was not called.");
        }

        if (!open.IsCompletedSuccessfully)
        {
            Discard(session);
            var raised = open.Exception?.InnerException?.GetType().Name;
            _logger.LogWarning("{What} not written: opening logical station {Station} raised {Exception}. SourceEventId={SourceEventId}",
                what, station, raised, sourceEventId);
            return (Opening.Failed, null, null, $"opening logical station {station} raised {raised}; SetDevice was not called.");
        }

        var opened = open.Result;
        if (opened != 0)
        {
            Discard(session);
            _logger.LogWarning("{What} not written: opening logical station {Station} failed (0x{Code:X8}). SourceEventId={SourceEventId}",
                what, station, opened, sourceEventId);
            return (Opening.Failed, null, opened, $"opening logical station {station} failed; SetDevice was not called.");
        }

        _logger.LogInformation("MX Component logical station {Station} opened Code=0x00000000 (no write).", station);
        return (Opening.Ready, session, 0, "");
    }

    private void Latch(Guid sourceEventId, string reason)
    {
        _interlock.Latch(sourceEventId, $"Reject output BLOCKED: {reason} Check the product and the machine, then resume.");
        _logger.LogError("Reject output blocked after an uncertain write; no further Reject is written until an operator resumes."
            + " SourceEventId={SourceEventId}", sourceEventId);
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

        try
        {
            session.Dispose();
        }
        catch (Exception)
        {
            // A release that fails must not keep the call gate held or change any outcome; nothing is written here.
        }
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
