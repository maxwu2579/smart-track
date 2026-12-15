using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Scanning;

/// <summary>
/// Checks that a successful scan answer is the answer to this observation and
/// does not contradict itself. The one gate between "the backend answered 2xx"
/// and "this is a confirmed result that may be shown and, for RED, dispatched".
///
/// Protocol consistency only. It compares parts of the answer with each other
/// and with what was sent; it never compares a Score or a Count with a limit and
/// never decides whether a Barcode is a duplicate. Every rule below is a
/// relation the backend's response model guarantees
/// (backend/app/api/internal_fake_scan_events.py, app/domain/scan_event.py):
///
/// - the answer names the event, Product and Batch that were sent;
/// - 201 means newly recorded (<c>replayed</c> false), 200 means a replay;
/// - PASS: no reasons, no Reject Request, the Barcode was a first occurrence;
/// - NO_READ: no reasons, no Barcode claim, and exactly one Reject Request, for
///   this event, with no reasons and the empty Barcode that was sent (a bottle
///   without a readable code is rejected);
/// - RED: at least one reason, each once and in the backend's order, and exactly
///   one Reject Request, for this event, with the same reasons and the Barcode
///   that was sent;
/// - the DUPLICATE reason is present exactly when the Barcode claim is DUPLICATE;
/// - the Reject Request's state agrees with its attempt ID, its timestamps and
///   its warning, and a newly recorded request is PENDING.
///
/// Anything else is not understood: the scan is unconfirmed and nothing is dispatched.
/// </summary>
public static class ScanResponseConsistency
{
    /// <summary>
    /// Null when the answer is consistent; otherwise a short description of the
    /// first broken rule. The description names fields and rules, never values.
    /// </summary>
    public static string? Problem(ScanObservation observation, ScanEventResponse? response, int? statusCode)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (response is null)
        {
            return "the answer is empty";
        }

        if (response.SourceEventId != observation.SourceEventId)
        {
            return "source_event_id is not the event that was sent";
        }

        if (response.ProductId != observation.ProductId)
        {
            return "product_id is not the Product that was sent";
        }

        if (response.BatchId != observation.BatchId)
        {
            return "batch_id is not the Batch that was sent";
        }

        if (response.ProfileVersionId == Guid.Empty)
        {
            return "profile_version_id is missing";
        }

        if (response.RecordedAt == default)
        {
            return "recorded_at is missing";
        }

        if (statusCode is not (200 or 201) || response.Replayed != (statusCode == 200))
        {
            return "replayed does not agree with the HTTP status";
        }

        if (TraceabilityProblem(observation, response) is { } traceability)
        {
            return traceability;
        }

        if (!Enum.IsDefined(response.Result) || !Enum.IsDefined(response.BarcodeClaim))
        {
            return "result or barcode_claim is not a known value";
        }

        var reasons = response.Reasons;
        if (reasons is null)
        {
            return "reasons is missing";
        }

        if (!IsOrderedSet(reasons))
        {
            return "reasons holds an unknown, repeated or misplaced value";
        }

        if (reasons.Contains(RedReason.Duplicate) != (response.BarcodeClaim == BarcodeClaim.Duplicate))
        {
            return "the DUPLICATE reason does not agree with barcode_claim";
        }

        if ((response.Result == ScanResult.NoRead) != (response.BarcodeClaim == BarcodeClaim.NotApplicable))
        {
            return "barcode_claim does not agree with result";
        }

        var request = response.RejectRequest;
        if (response.Result != ScanResult.Red && reasons.Count > 0)
        {
            return "a result that is not RED carries RED reasons";
        }

        if (response.Result == ScanResult.Pass)
        {
            return request is null ? null : "PASS carries a Reject Request";
        }

        if (response.Result == ScanResult.Red && reasons.Count == 0)
        {
            return "RED carries no reason";
        }

        if (request is null)
        {
            return response.Result == ScanResult.Red ? "RED carries no Reject Request" : "NO_READ carries no Reject Request";
        }

        if (request.SourceEventId != observation.SourceEventId)
        {
            return "the Reject Request belongs to another event";
        }

        if (request.Reasons is null || !request.Reasons.SequenceEqual(reasons))
        {
            return "the Reject Request's reasons differ from the scan's";
        }

        if (!string.Equals(request.Barcode, observation.Barcode, StringComparison.Ordinal))
        {
            return "the Reject Request's Barcode is not the one that was sent";
        }

        if (request.CreatedAt == default)
        {
            return "the Reject Request's created_at is missing";
        }

        if (!response.Replayed && request.State != RejectState.Pending)
        {
            return "a newly recorded Reject Request is not PENDING";
        }

        return RejectRequestProblem(request);
    }

    /// <summary>Whether the state of a Reject Request agrees with its other members.</summary>
    internal static string? RejectRequestProblem(RejectRequestResponse request)
    {
        // state -> attempt started, result recorded, warning
        (bool Started, bool Finished, RejectWarning? Warning)? expected = request.State switch
        {
            RejectState.Pending => (false, false, RejectWarning.NotDispatched),
            RejectState.Dispatching => (true, false, RejectWarning.OutcomeUncertain),
            RejectState.Dispatched => (true, true, null),
            RejectState.DispatchFailed => (true, true, RejectWarning.DispatchFailed),
            RejectState.Uncertain => (true, true, RejectWarning.OutcomeUncertain),
            _ => null,
        };
        if (expected is not { } rule)
        {
            return "the Reject Request's state is not a known value";
        }

        if (request.DispatchAttemptId is { } attempt && attempt == Guid.Empty)
        {
            return "the Reject Request's dispatch_attempt_id is empty";
        }

        if ((request.DispatchAttemptId is not null) != rule.Started
            || (request.DispatchStartedAt is not null) != rule.Started
            || (request.DispatchResultAt is not null) != rule.Finished)
        {
            return "the Reject Request's state does not agree with its attempt or timestamps";
        }

        return request.Warning == rule.Warning ? null : "the Reject Request's warning does not agree with its state";
    }

    /// <summary>
    /// Phase 1.1G-M1: the extra Camera fields and issues are echoed exactly when
    /// the backend says it recorded them (with the History row), and not at all
    /// otherwise. Names fields and rules only, never values.
    /// </summary>
    internal static string? TraceabilityProblem(ScanObservation observation, ScanEventResponse response)
    {
        // The two flags state the same fact (the History row exists): both directions.
        if (response.TraceabilityRecorded != response.HistoryRecorded)
        {
            return "traceability_recorded does not agree with history_recorded";
        }

        if (!response.TraceabilityRecorded)
        {
            return response.CameraFields is { Count: > 0 } || response.CameraFieldIssues is { Count: > 0 }
                   || response.UncataloguedFieldNames.Count > 0
                   || response.FixedFields is { Count: > 0 } || response.UncataloguedFixedFieldNames.Count > 0
                ? "camera or fixed fields are echoed although they were not recorded"
                : null;
        }

        // JSON may carry null elements inside a list (nullable annotations cover members,
        // not list elements): such an answer is not understood, before any element is read.
        if (response.CameraFields?.Any(field => field is null) == true)
        {
            return "camera_fields holds a null element";
        }

        if (response.CameraFieldIssues?.Any(issue => issue is null) == true)
        {
            return "camera_field_issues holds a null element";
        }

        if (response.UncataloguedFieldNames.Any(name => name is null))
        {
            return "uncatalogued_field_names holds a null element";
        }

        // Phase 1.1G-M2: the fixed-field snapshot is the backend's (it cannot be compared
        // with the request), but it must be readable: no null element.
        if (response.FixedFields?.Any(field => field is null) == true)
        {
            return "fixed_fields holds a null element";
        }

        if (response.UncataloguedFixedFieldNames.Any(name => name is null))
        {
            return "uncatalogued_fixed_field_names holds a null element";
        }

        var fields = response.CameraFields ?? [];
        if (fields.Count != observation.CameraFields.Count
            || fields.Zip(observation.CameraFields).Any(pair =>
                pair.First.Position != pair.Second.Position
                || !string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)
                || !string.Equals(pair.First.Value, pair.Second.Value, StringComparison.Ordinal)))
        {
            return "camera_fields are not the fields that were sent";
        }

        var issues = response.CameraFieldIssues ?? [];
        if (issues.Count != observation.CameraFieldIssues.Count
            || issues.Zip(observation.CameraFieldIssues).Any(pair =>
                pair.First.Position != pair.Second.Position
                || !string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)
                || !string.Equals(pair.First.Code, pair.Second.Code, StringComparison.Ordinal)))
        {
            return "camera_field_issues are not the issues that were sent";
        }

        return response.UncataloguedFieldNames.All(name =>
            observation.CameraFields.Any(field => string.Equals(field.Name, name, StringComparison.Ordinal)))
            ? null
            : "uncatalogued_field_names names a field that was not sent";
    }

    // Known values only, each at most once, in the order the backend lists them.
    private static bool IsOrderedSet(IReadOnlyList<RedReason> reasons)
    {
        for (var i = 0; i < reasons.Count; i++)
        {
            if (!Enum.IsDefined(reasons[i]) || (i > 0 && reasons[i] <= reasons[i - 1]))
            {
                return false;
            }
        }

        return true;
    }
}
