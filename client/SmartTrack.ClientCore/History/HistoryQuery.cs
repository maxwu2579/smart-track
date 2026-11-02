using System.Globalization;
using System.Text;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.History;

/// <summary>
/// The filters of one History sequence (Phase 1.1G-M3-2). The backend validates; this only
/// builds the request exactly. The Barcode is sent byte for byte (no trim, no case change).
/// The History API has no Factory filter: without a Batch or Product the backend lists the
/// scans of every Factory, each row naming its own.
/// </summary>
public sealed record HistoryQuery
{
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 500;

    public Guid? BatchId { get; init; }
    public Guid? ProductId { get; init; }
    public DateTimeOffset? RecordedFrom { get; init; }
    public DateTimeOffset? RecordedTo { get; init; }
    public string? Barcode { get; init; }
    public ScanResult? Result { get; init; }
    public RedReason? Reason { get; init; }
    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>
    /// The range the History tab's From/To boxes start at: the current UTC day (From 00:00:00, To
    /// 00:00:00 of the next day, exclusive). Returned as wall times for a picker, in UTC, never the
    /// computer's local time.
    /// </summary>
    public static (DateTime From, DateTime To) DefaultUtcPickerRange(DateTimeOffset now)
    {
        var day = now.UtcDateTime.Date;
        return (DateTime.SpecifyKind(day, DateTimeKind.Unspecified), DateTime.SpecifyKind(day.AddDays(1), DateTimeKind.Unspecified));
    }

    /// <summary>
    /// A picker's wall time read as UTC, exactly as typed: 08:00 means 08:00 UTC whatever the
    /// computer's time zone, and is never converted as if it were local time.
    /// </summary>
    public static DateTimeOffset FromUtcWallTime(DateTime wallTime) =>
        new(DateTime.SpecifyKind(wallTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// One time bound of the History tab: none while its box is unticked (whatever the picker
    /// holds), otherwise the picker's wall time read as UTC, never shifted from local time.
    /// </summary>
    public static DateTimeOffset? UtcBound(bool enabled, DateTime wallTime) =>
        enabled ? FromUtcWallTime(wallTime) : null;

    /// <summary>A problem the operator can fix before anything is sent, or null.</summary>
    public string? Problem() =>
        PageSize is < 1 or > MaxPageSize ? $"The page size must be 1 to {MaxPageSize}." : FilterProblem();

    /// <summary>A problem of the filters alone (the Excel export has no page size), or null.</summary>
    public string? FilterProblem()
    {
        if (RecordedFrom is { } from && RecordedTo is { } to && from >= to)
        {
            return "The end of the time range must be later than its start.";
        }

        if (Barcode is { Length: 0 })
        {
            return "Enter a Barcode or leave the Barcode filter off.";
        }

        if (Barcode is { Length: > 256 })
        {
            return "A Barcode has at most 256 characters.";
        }

        return Barcode is not null && Barcode.Contains('\0', StringComparison.Ordinal)
            ? "A Barcode cannot contain a NUL character."
            : null;
    }

    /// <summary>The relative request path, with the cursor of the next page when given.</summary>
    public string Path(string? cursor)
    {
        var parts = FilterParts();
        parts.Add($"limit={PageSize.ToString(CultureInfo.InvariantCulture)}");
        if (cursor is not null)
        {
            parts.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        return "api/v1/history/scans?" + string.Join("&", parts);
    }

    /// <summary>
    /// The Excel export path (Phase 1.1G-M3-3B): the same filters, with neither a page size nor a
    /// cursor: every matching recorded scan, not the pages the tab has read.
    /// </summary>
    public string ExportPath(Guid? templateId = null, string fileFormat = "xlsx")
    {
        var parts = FilterParts();
        if (templateId is not null)
        {
            parts.Add($"template_id={templateId}");
        }
        var route = fileFormat == "csv" ? "api/v1/history/scans/export.csv" : Api.HistoryExportClient.Route;
        return route + (parts.Count == 0 ? "" : "?" + string.Join("&", parts));
    }

    private List<string> FilterParts()
    {
        var parts = new List<string>();
        void Add(string name, string? value)
        {
            if (value is not null)
            {
                parts.Add($"{name}={Uri.EscapeDataString(value)}");
            }
        }

        Add("batch_id", BatchId?.ToString());
        Add("product_id", ProductId?.ToString());
        Add("recorded_from", RecordedFrom?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture));
        Add("recorded_to", RecordedTo?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture));
        Add("barcode", Barcode);
        Add("result", Result is { } result ? SnakeUpper(result.ToString()) : null);
        Add("reason", Reason is { } reason ? SnakeUpper(reason.ToString()) : null);
        return parts;
    }

    private static string SnakeUpper(string pascal)
    {
        var text = new StringBuilder();
        foreach (var c in pascal)
        {
            if (char.IsUpper(c) && text.Length > 0)
            {
                text.Append('_');
            }

            text.Append(char.ToUpperInvariant(c));
        }

        return text.ToString();
    }
}
