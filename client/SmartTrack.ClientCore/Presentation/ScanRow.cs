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
    string Detail,
    string Fields = "",
    string Traceability = "",
    string FixedFields = "")
{
    /// <summary>The live warning while History is OFF (owner decision D6). Wording PROPOSED.</summary>
    public const string NotRecordedWhileHistoryOff =
        "History is OFF: the extra Camera field values and the issue details of this scan are shown here only and"
        + " are NOT durably recorded. Only the scan's result and the mandatory records (receipt, Barcode key,"
        + " decision, Reject Request) are stored.";

    public static ScanRow Submitting(ScanObservation observation) =>
        Of(observation, ScanRowStatus.Submitting, "SUBMITTING", "", "", "Waiting for the backend.")
        with { Traceability = IssuesText(observation) };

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
            string.Join(" ", details)) with
        {
            Traceability = TraceabilityText(outcome.Observation, response),
            FixedFields = FixedText(response),
        };
    }

    /// <summary>
    /// The operator fixed fields the backend recorded with this scan (Phase 1.1G-M2),
    /// as text: <c>Brand=Special; Line=A</c>. Empty when none were recorded.
    /// </summary>
    public static string FixedText(ScanEventResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return string.Join("; ", (response.FixedFields ?? []).Select(field => $"{field.Name}={field.Value}"));
    }

    /// <summary>
    /// The traceability column of a row, every value labelled by its source (owner
    /// decision D8): <c>CAMERA: SAP=1; Brand=X | FIXED: Brand=Y</c>, then any warning.
    /// </summary>
    public string TraceabilityColumn()
    {
        var parts = new List<string>();
        if (Fields.Length > 0)
        {
            parts.Add($"CAMERA: {Fields}");
        }

        if (FixedFields.Length > 0)
        {
            parts.Add($"FIXED: {FixedFields}");
        }

        var values = string.Join(" | ", parts);
        return string.Join(" ", new[] { values, Traceability }.Where(text => text.Length > 0));
    }

    /// <summary>The accepted extra fields as text, in position order: <c>SAP=00114503; Model=100 Plus</c>.</summary>
    public static string FieldsText(ScanObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return string.Join("; ", observation.CameraFields.Select(field => $"{field.Name}={field.Value}"));
    }

    /// <summary>
    /// The incomplete-traceability warning (owner decision D2): how many segments
    /// could not be used, with their positions and codes. Never a rejected value.
    /// </summary>
    public static string IssuesText(ScanObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var issues = observation.CameraFieldIssues;
        if (issues.Count == 0)
        {
            return "";
        }

        var listed = string.Join("; ", issues.Select(issue =>
            issue.Name is null
                ? $"position {issue.Position} {issue.Code}"
                : $"position {issue.Position} {issue.Code} ({issue.Name})"));
        return $"INCOMPLETE TRACEABILITY: {issues.Count} Camera field issue(s): {listed}.";
    }

    private static string TraceabilityText(ScanObservation observation, ScanEventResponse response)
    {
        var parts = new List<string>();
        var issues = IssuesText(observation);
        if (issues.Length > 0)
        {
            parts.Add(issues);
        }

        var carried = observation.CameraFields.Count > 0 || observation.CameraFieldIssues.Count > 0;
        if (carried && !response.TraceabilityRecorded)
        {
            parts.Add(NotRecordedWhileHistoryOff);
        }

        if (response.UncataloguedFieldNames.Count > 0)
        {
            parts.Add(
                $"Recorded but not shown as a column (this Batch already has {CameraFieldRules.MaxCatalogueEntries}"
                + $" Camera columns): {string.Join(", ", response.UncataloguedFieldNames)}.");
        }

        return string.Join(" ", parts);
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
    /// The dispatch state in words, naming the driver that was used (FakePLC, or
    /// MX Component with its Reject signal). DISPATCHED is described as what it is: the
    /// adapter acknowledged a call. Nothing here claims a physical rejection.
    /// </summary>
    public static string DispatchText(DispatchOutcome dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        var plc = string.IsNullOrEmpty(dispatch.Driver) ? "FakePLC" : dispatch.Driver;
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
                $"START UNCONFIRMED - {plc} NOT called. Not retried later.",
            DispatchStatus.StartRefused => $"START REFUSED - {plc} NOT called.",
            DispatchStatus.NotAuthorised =>
                $"{BackendState(dispatch)} - NOT authorised for this attempt. {plc} NOT called.",
            DispatchStatus.AlreadyHandled => $"Authorisation already used - {plc} NOT called again.",
            DispatchStatus.Dispatched =>
                $"DISPATCHED - {plc} adapter acknowledged one call (not a confirmed physical rejection)."
                + unrecorded,
            DispatchStatus.DispatchFailed => $"DISPATCH_FAILED - {plc} reported a failure. Not resent." + unrecorded,
            DispatchStatus.Uncertain => $"UNCERTAIN - {plc} outcome unknown. Not resent." + unrecorded,
            DispatchStatus.NotDispatchedTooLate =>
                $"PENDING - NOT dispatched: the scan is older than the Reject time window. {plc} NOT called. Never sent later.",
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
            status, text, reasons, dispatch, detail.Trim(), FieldsText(observation), IssuesText(observation));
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
