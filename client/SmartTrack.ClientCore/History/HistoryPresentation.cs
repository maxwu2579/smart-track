using System.Globalization;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.History;

public enum HistoryRowColour
{
    Pass,
    Red,
    NoRead,
}

/// <summary>
/// The text of the History tab (Phase 1.1G-M3-2). Every value is shown as recorded; nothing is
/// recomputed. Colour only repeats the written status (requirements section 9, P-20).
/// </summary>
public static class HistoryPresentation
{
    /// <summary>
    /// Site time (Singapore, <see cref="SiteTime.Label"/>), <c>yyyy-MM-dd HH:mm:ss.fff</c>, like the Excel export. Display
    /// only; the cursor keeps microseconds and the backend keeps UTC.
    /// </summary>
    public const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>Shown where a scan recorded no value for a column. Never a guessed or current value.</summary>
    public const string Missing = "—";

    public static readonly IReadOnlyList<string> CoreHeaders =
    [
        "Recorded (" + SiteTime.Label + ")", "Captured (" + SiteTime.Label + ")", "Factory", "Product", "Batch", "Barcode", "Camera Score", "Camera Count",
        "Score Threshold", "Expected Count", "Result", "Reasons", "Reject Request Status", "Operator",
        // The scan-time SAP snapshot (Leschaco); "—" for a Product whose code is not a SAP code.
        "SAP", "DN", "Customer", "Carton extra",
    ];

    public static string Time(DateTimeOffset value) => SiteTime.Text(value, TimeFormat);

    /// <summary>
    /// A per-field column header. Always labelled by its source (D8), the same labels as the
    /// Console's CAMERA:/FIXED: column, so a Camera Brand and a Fixed Brand, or a Camera field
    /// called Batch, can never be mistaken for one another or for a core column.
    /// </summary>
    public static string Header(HistoryColumnView column) =>
        $"{(column.Source == FieldSource.Camera ? "CAMERA" : "FIXED")}: {column.DisplayName}";

    /// <summary>The header of the source-labelled aggregate column (D11).</summary>
    public static string AggregateHeader(HistoryViewKind view) =>
        view == HistoryViewKind.All ? "Fields (CAMERA / FIXED)" : "Other fields (CAMERA / FIXED)";

    public static string Cell(ColumnValueView value) => value.Present ? value.Value ?? "" : Missing;

    /// <summary><c>CAMERA: SAP=1; Brand=X | FIXED: Line=A</c>; empty when the scan recorded none.</summary>
    public static string Aggregate(IReadOnlyList<SourcedFieldView> fields)
    {
        string Part(FieldSource source, string label)
        {
            var values = fields.Where(f => f.Source == source).Select(f => $"{f.Name}={f.Value}").ToList();
            return values.Count == 0 ? "" : $"{label}: {string.Join("; ", values)}";
        }

        return string.Join(" | ", new[] { Part(FieldSource.Camera, "CAMERA"), Part(FieldSource.Fixed, "FIXED") }.Where(p => p.Length > 0));
    }

    public static string Result(ScanResult result) => result switch
    {
        ScanResult.Pass => "PASS",
        ScanResult.Red => "RED",
        ScanResult.NoRead => "NO_READ",
        _ => result.ToString(),
    };

    public static string Reasons(IReadOnlyList<RedReason> reasons) => string.Join("; ", reasons.Select(reason => reason switch
    {
        RedReason.Duplicate => "DUPLICATE",
        RedReason.LowScore => "LOW_SCORE",
        RedReason.CountTooShort => "COUNT_TOO_SHORT",
        _ => reason.ToString(),
    }));

    /// <summary>The Reject Request state as recorded. No state ever means a confirmed physical rejection.</summary>
    public static string RejectStatus(RejectState? state) => state switch
    {
        null => "",
        RejectState.Pending => "PENDING",
        RejectState.Dispatching => "DISPATCHING",
        RejectState.Dispatched => "DISPATCHED (adapter acknowledged; not a confirmed physical rejection)",
        RejectState.DispatchFailed => "DISPATCH_FAILED",
        RejectState.Uncertain => "UNCERTAIN",
        _ => state.ToString()!,
    };

    /// <summary>Marks a scan whose Camera line had extra-field issues (M1), without any rejected value.</summary>
    public static string Issues(HistoryScanView scan) =>
        scan.CameraFieldIssues.Count == 0 ? "" : $"Incomplete traceability: {scan.CameraFieldIssues.Count} issue(s)";

    public static HistoryRowColour Colour(ScanResult result) => result switch
    {
        ScanResult.Red => HistoryRowColour.Red,
        ScanResult.NoRead => HistoryRowColour.NoRead,
        _ => HistoryRowColour.Pass,
    };

    /// <summary>The cells of one row: core columns, then the pinned columns, then the aggregate column.</summary>
    public static IReadOnlyList<string> Cells(HistoryScanView scan) =>
    [
        Time(scan.RecordedAt), Time(scan.CapturedAt), scan.FactoryCode, scan.ProductCode, scan.BatchCode ?? "",
        scan.Barcode, scan.CameraScore, scan.CameraCount.ToString(CultureInfo.InvariantCulture), scan.ScoreThreshold,
        scan.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture), Result(scan.Result), Reasons(scan.Reasons),
        RejectStatus(scan.RejectRequestState), scan.Operator ?? Missing,
        scan.SapCode ?? Missing, scan.DnNumber ?? Missing, scan.Customer ?? Missing, scan.CartonExtra ?? Missing,
        .. scan.ColumnValues.Select(Cell),
        string.Join(" ", new[] { Aggregate(scan.OtherFields), Issues(scan) }.Where(t => t.Length > 0)),
    ];

    /// <summary>The most rows one Excel export holds (owner decision D12; the backend enforces it).</summary>
    public const int ExportRowLimit = 100_000;

    /// <summary>
    /// What an Excel export will contain (Phase 1.1G-M3-3B): the filters of the applied search,
    /// every one named, and that it is every matching recorded scan, not the rows on screen.
    /// <paramref name="batch"/> and <paramref name="product"/> are the names shown for the IDs.
    /// </summary>
    public static string ExportFilters(HistoryQuery? query, string? batch, string? product)
    {
        if (query is null)
        {
            return "Excel export: press Search first; the export uses the filters of the last Search.";
        }

        static string Bound(DateTimeOffset? value) =>
            value is { } v ? SiteTime.Text(v, "yyyy-MM-dd HH:mm:ss") + " " + SiteTime.Label : "(none)";

        var parts = new[]
        {
            $"Batch {(query.BatchId is null ? "(any)" : batch ?? query.BatchId.ToString())}",
            $"Product {(query.ProductId is null ? "(any)" : product ?? query.ProductId.ToString())}",
            $"Result {(query.Result is { } result ? Result(result) : "(any)")}",
            $"Reason {(query.Reason is { } reason ? Reasons([reason]) : "(any)")}",
            $"Recorded from {Bound(query.RecordedFrom)} to {Bound(query.RecordedTo)} (exclusive)",
            $"Barcode {(query.Barcode is null ? "(any)" : "exactly \"" + query.Barcode + "\"")}",
        };
        var scope = query.BatchId is null && query.ProductId is null ? " Without a Batch or Product: every Factory." : "";
        return $"Excel export uses the last Search's filters: {string.Join("; ", parts)}. Every matching recorded scan, not only the rows shown (at most {ExportRowLimit:N0}; the page size does not apply).{scope}";
    }
}
