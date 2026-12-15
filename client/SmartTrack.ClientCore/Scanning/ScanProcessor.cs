using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.ClientCore.Scanning;

public enum ScanStatus
{
    /// <summary>The backend committed the scan and decided PASS.</summary>
    Pass,

    /// <summary>The backend committed the scan and decided RED.</summary>
    Red,

    /// <summary>The backend committed the scan and decided NO_READ (rejected like a RED).</summary>
    NoRead,

    /// <summary>The backend refused the scan, or the input was a fault. Nothing was recorded as a scan.</summary>
    Fault,

    /// <summary>It is not known whether the backend recorded the scan. Never shown as PASS.</summary>
    Unconfirmed,
}

/// <summary>Everything known about one scan after its processing ended.</summary>
/// <param name="Response">The committed decision, present only for Pass, Red and NoRead.</param>
/// <param name="ProtocolFault">
/// The backend answered with success, but the answer contradicted itself or the
/// request. Always Unconfirmed, with nothing dispatched.
/// </param>
public sealed record ScanOutcome(
    ScanObservation Observation,
    ScanStatus Status,
    ScanEventResponse? Response,
    DispatchOutcome Dispatch,
    string Message,
    int Attempts,
    bool ProtocolFault = false);

/// <summary>
/// The active scan flow: submits one observation, and for a RED result that this
/// submission has had confirmed, hands its Reject Request to the dispatcher.
///
/// It decides nothing about the scan. PASS, RED, NO_READ and the reasons are read
/// from the backend's answer; there is no rule here to compare a Score or a Count.
///
/// A success answer becomes a result only after <see cref="ScanResponseConsistency"/>
/// has accepted it. That check runs before the result is shown and before any
/// dispatch step; an answer it refuses is unconfirmed, starts no dispatch, and is
/// not sent again.
///
/// Dispatch happens here and nowhere else, for the event that is being submitted
/// now, and only while its Reject Request is PENDING (no attempt was ever made):
///
/// - the answer says the event was recorded by this request (<c>replayed</c> false); or
/// - an earlier attempt of this same submission ended without a known outcome,
///   and the repetition of the same event returned the replay. That is the lost
///   answer of the active event: the scan is confirmed only now, and is dispatched now.
///
/// A replay returned to the first attempt is something else: the event was
/// submitted before this submission began (an earlier call, or an earlier run of
/// the client). Its request is shown and never dispatched. Whatever leads here,
/// the backend's dispatch-start authorisation and the once-only guard still
/// decide whether the driver is called, so one event gets one call at most.
/// </summary>
public sealed class ScanProcessor(
    FakeScanApiClient api, RejectDispatcher dispatcher, ILogger<ScanProcessor> logger)
{
    public async Task<ScanOutcome> ProcessAsync(ScanObservation observation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var submitted = await api.SubmitScanAsync(observation, cancellationToken);
        if (submitted.Outcome == ApiOutcome.Refused)
        {
            return new(
                observation, ScanStatus.Fault, null, DispatchOutcome.NotRequired, submitted.Message,
                submitted.Attempts);
        }

        if (!submitted.IsConfirmed)
        {
            logger.LogWarning(
                "Scan not confirmed. SourceEventId={SourceEventId} Attempts={Attempts}",
                observation.SourceEventId, submitted.Attempts);
            return new(
                observation, ScanStatus.Unconfirmed, null, DispatchOutcome.NotRequired, submitted.Message,
                submitted.Attempts);
        }

        // The one gate: nothing below runs for an answer that contradicts itself
        // or the request. The answer is not kept, and the event is not sent again.
        var response = submitted.Value!;
        if (ScanResponseConsistency.Problem(observation, response, submitted.StatusCode) is { } problem)
        {
            // The description names a field and a rule, never a value.
            logger.LogError(
                "Scan answer is inconsistent ({Problem}). SourceEventId={SourceEventId}",
                problem, observation.SourceEventId);
            return new(
                observation, ScanStatus.Unconfirmed, null, DispatchOutcome.NotRequired,
                $"The backend's answer is inconsistent: {problem}.", submitted.Attempts, ProtocolFault: true);
        }

        var status = response.Result switch
        {
            ScanResult.Pass => ScanStatus.Pass,
            ScanResult.Red => ScanStatus.Red,
            _ => ScanStatus.NoRead,
        };

        var dispatch = DispatchOutcome.NotRequired;
        // Only RED and NO_READ have a Reject Request (checked above); the result is
        // asked again here so that a PASS can never reach the dispatcher.
        if (status is ScanStatus.Red or ScanStatus.NoRead && response.RejectRequest is { } request)
        {
            // More than one attempt means every earlier one ended unknown: a
            // replay then answers this submission's own lost request.
            if (response.Replayed && submitted.Attempts == 1)
            {
                dispatch = new(
                    DispatchStatus.NotDispatchedReplay, false, false, request.State, request.DispatchAttemptId,
                    "The event was submitted before this scan; not dispatched by this scan.");
            }
            else if (request.State != RejectState.Pending)
            {
                dispatch = new(
                    DispatchStatus.NotDispatchedNotPending, false, false, request.State,
                    request.DispatchAttemptId, "A dispatch attempt was already made for this event.");
            }
            else
            {
                dispatch = await dispatcher.DispatchAsync(
                    observation.SourceEventId, new ScanCapture(observation.CapturedAt, observation.CapturedTimestamp, observation.Bottle), cancellationToken);
            }
        }

        return new(observation, status, response, dispatch, "", submitted.Attempts);
    }
}
