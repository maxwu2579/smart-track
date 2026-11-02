using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Presentation;

/// <summary>How a scan's Reject handling is shown as one badge. Never a physical rejection.</summary>
public enum DispatchBadgeKind
{
    /// <summary>The scan has no Reject Request (PASS, NO_READ, FAULT, UNCONFIRMED).</summary>
    None,

    /// <summary>The request was not dispatched by this scan (PENDING, too late, or handled by an earlier attempt).</summary>
    NotDispatched,

    /// <summary>The Reject driver was not called (dispatch-start unknown, refused or not authorised).</summary>
    NotCalled,

    /// <summary>The adapter acknowledged one call.</summary>
    Dispatched,

    /// <summary>The adapter reported a failure, or the output was unavailable. Not resent.</summary>
    DispatchFailed,

    /// <summary>The call began and its outcome is unknown. Not resent.</summary>
    Uncertain,
}

/// <param name="Label">Short upper-case text for the badge, e.g. <c>DISPATCHED</c>.</param>
public sealed record DispatchBadge(DispatchBadgeKind Kind, string Label)
{
    public static DispatchBadge None { get; } = new(DispatchBadgeKind.None, "");

    /// <summary>The badge for one dispatch outcome. Reads the outcome only; decides nothing.</summary>
    public static DispatchBadge Of(DispatchOutcome dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        return dispatch.Status switch
        {
            DispatchStatus.NotRequired => None,
            DispatchStatus.Dispatched => new(DispatchBadgeKind.Dispatched, "DISPATCHED"),
            DispatchStatus.DispatchFailed => new(DispatchBadgeKind.DispatchFailed, "DISPATCH_FAILED"),
            DispatchStatus.Uncertain => new(DispatchBadgeKind.Uncertain, "UNCERTAIN"),
            DispatchStatus.NotDispatchedTooLate => new(DispatchBadgeKind.NotDispatched, "PENDING · NOT DISPATCHED"),
            // Handled before this scan: the badge shows the request's state as the backend reported it.
            DispatchStatus.NotDispatchedReplay or DispatchStatus.NotDispatchedNotPending => Earlier(dispatch.BackendState),
            DispatchStatus.StartUnconfirmed or DispatchStatus.StartRefused or DispatchStatus.NotAuthorised
                or DispatchStatus.AlreadyHandled => new(DispatchBadgeKind.NotCalled, "NOT CALLED"),
            _ => new(DispatchBadgeKind.NotCalled, dispatch.Status.ToString().ToUpperInvariant()),
        };
    }

    private static DispatchBadge Earlier(RejectState? state) => state switch
    {
        RejectState.Dispatched => new(DispatchBadgeKind.Dispatched, "DISPATCHED · EARLIER"),
        RejectState.DispatchFailed => new(DispatchBadgeKind.DispatchFailed, "DISPATCH_FAILED · EARLIER"),
        RejectState.Uncertain => new(DispatchBadgeKind.Uncertain, "UNCERTAIN · EARLIER"),
        RejectState.Dispatching => new(DispatchBadgeKind.NotDispatched, "DISPATCHING · EARLIER"),
        RejectState.Pending => new(DispatchBadgeKind.NotDispatched, "PENDING · NOT DISPATCHED"),
        _ => new(DispatchBadgeKind.NotDispatched, "UNKNOWN · NOT DISPATCHED"),
    };
}

public enum HistoryRecordKind
{
    /// <summary>This scan's response says a complete Scan History record was written.</summary>
    Recorded,

    /// <summary>This scan's response says no Scan History record was written, or the scan was refused.</summary>
    NotRecorded,

    /// <summary>It is not known whether the scan was recorded at all.</summary>
    Unknown,
}

/// <summary>
/// Whether one scan has a Scan History record, as known from that scan's own outcome. Never inferred from the
/// History setting last read by the window: an UNKNOWN setting is not OFF, and an UNCONFIRMED scan is not "not recorded".
/// </summary>
public sealed record HistoryRecordText(HistoryRecordKind Kind, string Text)
{
    public static HistoryRecordText Of(ScanOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Status switch
        {
            ScanStatus.Pass or ScanStatus.Red or ScanStatus.NoRead when outcome.Response is { } response =>
                response.HistoryRecorded
                    ? new(HistoryRecordKind.Recorded, "History: recorded (this scan's response)")
                    : new(HistoryRecordKind.NotRecorded, "History: not recorded (this scan's response)"),
            ScanStatus.Fault => new(HistoryRecordKind.NotRecorded, "History: not recorded (the scan was refused)"),
            _ => new(HistoryRecordKind.Unknown, "History: unknown (not known whether the scan was recorded)"),
        };
    }
}
