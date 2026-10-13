using System.Globalization;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Presentation;

public enum ScanRowStatus
{
    Submitting,
    Pass,
    Red,
    NoRead,
    Fault,
    Unconfirmed,
}

/// <summary>
/// One line of the live view, as text. The window adds a colour to
/// <see cref="Status"/> and nothing else: every fact is also in the text.
/// </summary>
public sealed record ScanRow(
    Guid? SourceEventId,
    DateTimeOffset Time,
    string Barcode,
    string Score,
    string Count,
    ScanRowStatus Status,
    string StatusText,
    string Reasons,
    string Dispatch,
    string Detail)
{
    public static ScanRow Submitting(ScanObservation observation) =>
        Of(observation, ScanRowStatus.Submitting, "SUBMITTING", "", "", "Waiting for the backend.");

    public static ScanRow From(InputFault fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        return new(
            null, fault.OccurredAt, "", "", "", ScanRowStatus.Fault, "FAULT", "", "",
            $"Input fault: {fault.Message} Not submitted.");
    }

    public static ScanRow From(ScanOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var response = outcome.Response;
        switch (outcome.Status)
        {
            case ScanStatus.Fault:
                return Of(
                    outcome.Observation, ScanRowStatus.Fault, "FAULT", "", "",
                    $"Refused by the backend; not recorded as this scan. {outcome.Message}");
            case ScanStatus.Unconfirmed when outcome.ProtocolFault:
                return Of(
                    outcome.Observation, ScanRowStatus.Unconfirmed, "UNCONFIRMED", "", "",
                    $"PROTOCOL FAULT: {outcome.Message} The result is not confirmed, nothing was dispatched"
                    + " and the event was not sent again.");
            case ScanStatus.Unconfirmed:
                return Of(
                    outcome.Observation, ScanRowStatus.Unconfirmed, "UNCONFIRMED", "", "",
                    $"Not known whether the scan was recorded ({outcome.Attempts} attempt(s)). {outcome.Message}");
        }

        var (status, text) = outcome.Status switch
        {
            ScanStatus.Pass => (ScanRowStatus.Pass, "PASS"),
            ScanStatus.Red => (ScanRowStatus.Red, "RED"),
            _ => (ScanRowStatus.NoRead, "NO_READ"),
        };
        var details = new List<string>();
        if (response!.Replayed)
        {
            details.Add("Replay: the backend returned the result it recorded earlier for this event.");
        }

        if (response.BarcodeClaim == BarcodeClaim.Duplicate)
        {
            details.Add("The Barcode was recorded before.");
        }

        if (!response.HistoryRecorded)
        {
            details.Add("No Scan History record (History OFF).");
        }

        if (outcome.Dispatch.Message.Length > 0)
        {
            details.Add(outcome.Dispatch.Message);
        }

        return Of(
            outcome.Observation, status, text,
            string.Join(", ", response.Reasons.Select(ReasonText)),
            DispatchText(outcome.Dispatch),
            string.Join(" ", details));
    }

    public static string ReasonText(RedReason reason) => reason switch
    {
        RedReason.Duplicate => "DUPLICATE",
        RedReason.LowScore => "LOW_SCORE",
        RedReason.CountTooShort => "COUNT_TOO_SHORT",
        _ => reason.ToString(),
    };

    public static string StateText(RejectState state) => state switch
    {
        RejectState.Pending => "PENDING",
        RejectState.Dispatching => "DISPATCHING",
        RejectState.Dispatched => "DISPATCHED",
        RejectState.DispatchFailed => "DISPATCH_FAILED",
        RejectState.Uncertain => "UNCERTAIN",
        _ => state.ToString(),
    };

    /// <summary>
    /// The dispatch state in words. DISPATCHED is described as what it is: the
    /// FakePLC adapter acknowledged a call. Nothing here claims a physical rejection.
    /// </summary>
    public static string DispatchText(DispatchOutcome dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        var unrecorded = dispatch.BackendRecorded ? "" : " Backend record NOT confirmed.";
        return dispatch.Status switch
        {
            DispatchStatus.NotRequired => "",
            DispatchStatus.NotDispatchedReplay =>
                $"{BackendState(dispatch)} - NOT dispatched by this scan (confirmed by replay):"
                + " the event was submitted before this scan. Never sent later.",
            DispatchStatus.NotDispatchedNotPending =>
                $"{BackendState(dispatch)} - NOT dispatched again: a dispatch attempt was already made.",
            DispatchStatus.StartUnconfirmed =>
                "START UNCONFIRMED - FakePLC NOT called. Not retried later.",
            DispatchStatus.StartRefused => "START REFUSED - FakePLC NOT called.",
            DispatchStatus.NotAuthorised =>
                $"{BackendState(dispatch)} - NOT authorised for this attempt. FakePLC NOT called.",
            DispatchStatus.AlreadyHandled => "Authorisation already used - FakePLC NOT called again.",
            DispatchStatus.Dispatched =>
                "DISPATCHED - FakePLC adapter acknowledged one call (not a confirmed physical rejection)."
                + unrecorded,
            DispatchStatus.DispatchFailed => "DISPATCH_FAILED - FakePLC reported a failure. Not resent." + unrecorded,
            DispatchStatus.Uncertain => "UNCERTAIN - FakePLC outcome unknown. Not resent." + unrecorded,
            _ => dispatch.Status.ToString(),
        };
    }

    private static string BackendState(DispatchOutcome dispatch) =>
        dispatch.BackendState is { } state ? StateText(state) : "UNKNOWN";

    private static ScanRow Of(
        ScanObservation observation, ScanRowStatus status, string text, string reasons, string dispatch,
        string detail) =>
        new(
            observation.SourceEventId,
            observation.CapturedAt,
            observation.Barcode,
            observation.CameraScore.ToString(CultureInfo.InvariantCulture),
            observation.CameraCount.ToString(CultureInfo.InvariantCulture),
            status, text, reasons, dispatch, detail.Trim());
}

/// <summary>What the user is told about the History setting. Wording PROPOSED (MVP Requirements 8.3).</summary>
public static class HistoryNotice
{
    public const string Off =
        "History OFF does not mean \"nothing is stored\". New complete Scan History records are not written."
        + " Still stored: Global Barcode keys, Event Receipts, Scan Decisions and Reject Requests."
        + " A Reject Request of a RED scan keeps the original Barcode text and its reasons."
        + " History recorded earlier is not deleted.";

    public const string On = "Complete Scan History records are written for new scans.";

    public static string StateText(HistorySettingResponse? setting) => setting switch
    {
        null => "History: UNKNOWN",
        { Enabled: true } => "History: ON",
        _ => "History: OFF",
    };

    public static string NoticeText(HistorySettingResponse? setting) => setting switch
    {
        null => "The History setting could not be read.",
        { Enabled: true } => On,
        _ => Off,
    };
}
