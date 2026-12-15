using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>
/// The one-time permission to call the driver. One instance for the lifetime of
/// the process.
///
/// A permission is taken with one atomic operation, before the driver is called,
/// and is never given back. It is identified by the source event and the attempt;
/// because it is stored per source event, taking it for one attempt also refuses
/// every other attempt for that event. So within this process there is at most
/// one driver call per (source event, attempt), and at most one per source event.
///
/// It is in memory only. It is empty after a restart, which is why nothing in
/// the client ever dispatches a request outside the submission of its event (see
/// <see cref="RejectDispatcher"/>): an empty guard is never a reason to call.
/// </summary>
public sealed class DispatchAttemptGuard
{
    private readonly ConcurrentDictionary<Guid, Guid> _consumed = new();

    /// <summary>True exactly once per source event: for the caller that may make the call.</summary>
    public bool TryConsume(Guid sourceEventId, Guid attemptId) => _consumed.TryAdd(sourceEventId, attemptId);

    public bool IsConsumed(Guid sourceEventId, Guid attemptId) =>
        _consumed.TryGetValue(sourceEventId, out var attempt) && attempt == attemptId;
}

/// <summary>When a scan was captured: the wall-clock time for the record and, when known, the monotonic stamp for timing.</summary>
/// <param name="Bottle">Trigger mode: which bottle, written to the PLC before the Reject (null otherwise).</param>
public readonly record struct ScanCapture(DateTimeOffset At, long? Timestamp, RejectBottle? Bottle = null);

public enum DispatchStatus
{
    /// <summary>The scan needs no Reject Request.</summary>
    NotRequired,

    /// <summary>The event was submitted before this scan (a replay on the first attempt): never dispatched.</summary>
    NotDispatchedReplay,

    /// <summary>A dispatch attempt already exists for the event: the request was not PENDING.</summary>
    NotDispatchedNotPending,

    /// <summary>The outcome of dispatch-start is unknown. The driver was not called.</summary>
    StartUnconfirmed,

    /// <summary>The backend refused dispatch-start. The driver was not called.</summary>
    StartRefused,

    /// <summary>The backend did not authorise this attempt. The driver was not called.</summary>
    NotAuthorised,

    /// <summary>This authorisation was already used. The driver was not called again.</summary>
    AlreadyHandled,

    /// <summary>The adapter acknowledged the one call.</summary>
    Dispatched,

    /// <summary>The adapter reported a failure. Not resent.</summary>
    DispatchFailed,

    /// <summary>The outcome of the one call is unknown. Not resent.</summary>
    Uncertain,

    /// <summary>
    /// The scan is older than the driver's Reject time window: no authorisation was requested and the
    /// driver was not called. The request stays PENDING (shown as NOT_DISPATCHED) and is never sent later.
    /// </summary>
    NotDispatchedTooLate,
}

/// <param name="DriverInvoked">Whether this handling called the driver.</param>
/// <param name="BackendRecorded">Whether the backend confirmed that it recorded the outcome.</param>
/// <param name="BackendState">The last state the backend reported for the request, if any.</param>
public sealed record DispatchOutcome(
    DispatchStatus Status,
    bool DriverInvoked,
    bool BackendRecorded,
    RejectState? BackendState,
    Guid? AttemptId,
    string Message)
{
    public static DispatchOutcome NotRequired { get; } =
        new(DispatchStatus.NotRequired, false, false, null, null, "");

    /// <summary>The Reject driver this outcome is about, as shown to the operator. Set by the dispatcher.</summary>
    public string Driver { get; init; } = "FakePLC";

    /// <summary>When the driver call returned, on the process's monotonic clock (timing record); null when not called.</summary>
    public long? DriverFinishedTimestamp { get; init; }
}

/// <summary>
/// Carries one Reject Request from the backend's authorisation to one driver call
/// and back to the backend's record.
///
/// The order is fixed: the backend records the attempt durably and answers
/// "authorised"; the local one-time permission is taken; the driver is called
/// once; the outcome is reported. Every step that fails or is unclear ends the
/// attempt without a driver call, or without a second one:
///
/// - an unknown or refused dispatch-start: no call;
/// - the same authorisation delivered again, also concurrently: no second call;
/// - an unknown driver outcome: reported as UNCERTAIN, never called again;
/// - a failed report: the outcome is reported again, the driver is not called.
///
/// The dispatcher is only ever started by <see cref="Scanning.ScanProcessor"/> for
/// the RED event it is submitting, while its request is PENDING. Nothing reads a list of requests in
/// order to dispatch them. The only timing rule is the driver's own Reject time window
/// (<see cref="IRejectDriver.RejectTimeWindow"/>; none for the FakePLC, a configured value for MX
/// Component): a scan older than it is never written, so a stall cannot deliver an old Reject late.
/// </summary>
public sealed class RejectDispatcher(
    FakeScanApiClient api,
    IRejectDriver driver,
    DispatchAttemptGuard guard,
    ILogger<RejectDispatcher> logger,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Starts the one attempt for the PENDING Reject Request of the event being submitted.</summary>
    public Task<DispatchOutcome> DispatchAsync(Guid sourceEventId, CancellationToken cancellationToken) =>
        DispatchAsync(sourceEventId, capture: null, cancellationToken);

    /// <summary>
    /// As above, with the scan's capture. When the driver has a Reject time window, the deadline is derived from
    /// the capture's monotonic stamp and enforced before dispatch-start, before the driver is called, and by the
    /// driver up to the device call itself. Without a monotonic stamp a windowed driver is never called and no
    /// authorisation is requested (fail closed); the wall-clock time is never used for the deadline.
    /// </summary>
    public async Task<DispatchOutcome> DispatchAsync(Guid sourceEventId, ScanCapture? capture, CancellationToken cancellationToken)
    {
        var deadline = DeadlineFor(capture);
        if (driver.RejectTimeWindow is not null && (deadline is null || deadline.Value.IsExpired))
        {
            var why = deadline is null
                ? "the scan has no monotonic capture stamp, so the Reject time window cannot be checked"
                : $"the scan is older than the Reject time window ({(long)deadline.Value.Overdue.TotalMilliseconds} ms late)";
            logger.LogWarning("Reject not dispatched: {Why}. SourceEventId={SourceEventId}", why, sourceEventId);
            return new(
                DispatchStatus.NotDispatchedTooLate, false, false, RejectState.Pending, null,
                $"Not dispatched: {why}. It is never sent later.")
            { Driver = driver.DisplayName };
        }

        // Generated once. Every repetition of dispatch-start carries this same ID.
        var attemptId = Guid.NewGuid();
        var start = await api.StartDispatchAsync(sourceEventId, attemptId, cancellationToken);
        if (!start.IsConfirmed)
        {
            var status = start.Outcome == ApiOutcome.Refused
                ? DispatchStatus.StartRefused
                : DispatchStatus.StartUnconfirmed;
            logger.LogWarning(
                "Reject dispatch not started ({Status}). SourceEventId={SourceEventId}", status, sourceEventId);
            return new(status, false, false, null, attemptId, start.Message) { Driver = driver.DisplayName };
        }

        return await HandleAuthorisationAsync(sourceEventId, attemptId, start.Value!, cancellationToken, deadline, capture?.Bottle);
    }

    // The request's deadline on the monotonic clock, or null when the driver has no window or the capture has no
    // monotonic stamp. Never derived from the wall clock.
    private RejectDeadline? DeadlineFor(ScanCapture? capture) =>
        driver.RejectTimeWindow is { } window && capture?.Timestamp is { } stamp
            ? RejectDeadline.AfterCapture(stamp, window, _time)
            : null;

    /// <summary>
    /// Acts on one dispatch-start answer. Safe to call any number of times, from
    /// any number of threads, with the same answer: the driver is called by one
    /// of them at most.
    /// </summary>
    public async Task<DispatchOutcome> HandleAuthorisationAsync(
        Guid sourceEventId, Guid attemptId, DispatchStartResponse response, CancellationToken cancellationToken,
        RejectDeadline? deadline = null, RejectBottle? bottle = null) =>
        (await HandleCoreAsync(sourceEventId, attemptId, response, deadline, bottle, cancellationToken)) with { Driver = driver.DisplayName };

    private async Task<DispatchOutcome> HandleCoreAsync(
        Guid sourceEventId, Guid attemptId, DispatchStartResponse response, RejectDeadline? deadline,
        RejectBottle? bottle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        var request = response.RejectRequest;
        if (!response.Authorised
            || request.SourceEventId != sourceEventId
            || request.DispatchAttemptId != attemptId
            || request.State != RejectState.Dispatching)
        {
            return new(
                DispatchStatus.NotAuthorised, false, false, request.State, attemptId,
                "The backend did not authorise this attempt.");
        }

        // Taken before the call, atomically, and never released.
        if (!guard.TryConsume(sourceEventId, attemptId))
        {
            logger.LogWarning(
                "Authorisation already used; driver not called again. SourceEventId={SourceEventId}", sourceEventId);
            return new(
                DispatchStatus.AlreadyHandled, false, false, request.State, attemptId,
                "This authorisation was already used.");
        }

        DriverResult result;
        var invoked = false;
        long? finished = null;
        if (deadline is { IsExpired: true } passed)
        {
            // Authorised, but the window passed while waiting for it: nothing is written.
            logger.LogWarning(
                "Reject not written: the Reject time window passed before the device call ({Overdue} ms late). SourceEventId={SourceEventId}",
                (long)passed.Overdue.TotalMilliseconds, sourceEventId);
            result = DriverResult.Failed;
        }
        else
        {
            invoked = true;
            try
            {
                // The deadline goes on to the device call itself.
                result = await driver.SendRejectAsync(sourceEventId, attemptId, deadline, bottle, cancellationToken);
            }
            catch (Exception ex)
            {
                // Whatever went wrong, including a timeout or the window closing: it
                // is not known what the device received.
                logger.LogWarning(
                    "Reject driver call did not complete ({ExceptionType}). SourceEventId={SourceEventId}",
                    ex.GetType().Name, sourceEventId);
                result = DriverResult.Uncertain;
            }

            finished = _time.GetTimestamp();
        }

        var (status, report) = result switch
        {
            DriverResult.Acknowledged => (DispatchStatus.Dispatched, DispatchReport.Dispatched),
            DriverResult.Failed => (DispatchStatus.DispatchFailed, DispatchReport.DispatchFailed),
            _ => (DispatchStatus.Uncertain, DispatchReport.Uncertain),
        };
        logger.LogInformation(
            "Reject driver called once ({Status}). SourceEventId={SourceEventId}", status, sourceEventId);

        // Reporting may be repeated; the driver call above is not.
        ApiResult<RejectRequestResponse> recorded;
        try
        {
            recorded = await api.ReportDispatchResultAsync(sourceEventId, attemptId, report, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new(status, invoked, false, null, attemptId, "The outcome was not reported: the client is closing.")
            { DriverFinishedTimestamp = finished };
        }

        return new(
            status, invoked, recorded.IsConfirmed, recorded.Value?.State, attemptId,
            recorded.IsConfirmed ? "" : recorded.Message)
        { DriverFinishedTimestamp = finished };
    }
}
