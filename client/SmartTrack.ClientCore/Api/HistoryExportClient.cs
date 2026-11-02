using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.History;

namespace SmartTrack.ClientCore.Api;

public enum HistoryExportOutcome
{
    /// <summary>The whole workbook was received and is at the destination.</summary>
    Saved,
    /// <summary>The backend refused the export (too many rows, invalid filters, unknown Batch or Product).</summary>
    Refused,
    /// <summary>No complete answer (timeout, connection lost, unexpected answer). Never retried automatically.</summary>
    Unknown,
    /// <summary>The operator cancelled.</summary>
    Cancelled,
    /// <summary>The workbook could not be written to the destination.</summary>
    Failed,
}

public sealed record HistoryExportResult(
    HistoryExportOutcome Outcome,
    string Message,
    int? StatusCode = null,
    string? ErrorCode = null,
    long? Rows = null,
    long Bytes = 0)
{
    public bool Saved => Outcome == HistoryExportOutcome.Saved;
    public string? BlankWarning { get; init; }
}

/// <summary>
/// Downloads the History Excel export (Phase 1.1G-M3-3B): GET /api/v1/history/scans/export.xlsx
/// with the filters of the applied History search. The workbook is the backend's, byte for byte:
/// this class checks that it arrived whole and writes it, nothing else (the historical values,
/// the dynamic columns and the cell safety are the backend's, M3-3A).
///
/// - Its own HttpClient with the bounded HistoryExportTimeoutSeconds (a 100 000-row export takes
///   about 70 s); sent ONCE: an export whose outcome is unknown is never retried automatically.
/// - The body goes to a temporary file next to the destination; only a complete, checked
///   workbook (status, media type, Content-Length, ZIP signature) replaces the destination, in
///   one move. On a refusal, a failure, a timeout or a cancellation the temporary file is
///   removed and the destination is untouched (an existing file there stays as it was).
/// - Logs name the route, the status, the error code, the row and byte counts: never the query
///   (it may hold a Barcode) and never the destination path.
/// </summary>
public sealed class HistoryExportClient(
    HttpClient httpClient,
    IOptions<ClientOptions> options,
    BackendLink link,
    ILogger<HistoryExportClient> logger)
{
    public const string Route = "api/v1/history/scans/export.xlsx";
    public const string MediaType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string RowsHeader = "X-SmartTrack-Export-Rows";

    private const int MaxErrorBodyBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static readonly byte[] ZipSignature = [0x50, 0x4B, 0x03, 0x04];

    private readonly ClientOptions _options = options.Value;

    // 1 while an export runs: a second export is refused, never started alongside.
    private int _running;

    public TimeSpan Timeout => TimeSpan.FromSeconds(_options.HistoryExportTimeoutSeconds);

    public async Task<HistoryExportResult> ExportAsync(
        HistoryQuery query, string destination, CancellationToken cancellationToken, Guid? templateId = null, string fileFormat = "xlsx")
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return new(HistoryExportOutcome.Refused, "An export is already in progress.", ErrorCode: "export_in_progress");
        }

        try
        {
            if (fileFormat is not ("xlsx" or "csv") || fileFormat == "csv" && templateId is null)
            {
                return new(HistoryExportOutcome.Refused, "Choose a valid export template and format.");
            }
            return await ExportOnceAsync(query, destination, cancellationToken, templateId, fileFormat);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<HistoryExportResult> ExportOnceAsync(
        HistoryQuery query, string destination, CancellationToken cancellationToken, Guid? templateId, string fileFormat)
    {
        if (!_options.BusinessApiEnabled)
        {
            return new(
                HistoryExportOutcome.Refused, "No backend business connection is configured (no station credential).",
                ErrorCode: "business_api_not_configured");
        }

        // The page size is the History tab's, not the export's: it is never sent.
        if (query.FilterProblem() is { } problem)
        {
            return new(HistoryExportOutcome.Refused, problem);
        }

        if (!Path.IsPathFullyQualified(destination) || Path.GetDirectoryName(destination) is not { Length: > 0 } directory
            || !Directory.Exists(directory))
        {
            return new(HistoryExportOutcome.Failed, "Choose a file in an existing folder.");
        }

        // Same folder, so the final move is a rename on the same volume.
        var temporary = Path.Combine(directory, $"~smarttrack-export-{Guid.NewGuid():N}.partial");
        var correlationId = Guid.NewGuid().ToString();
        var watch = Stopwatch.StartNew();
        var csv = fileFormat == "csv";
        byte[] signature = csv ? [0xEF, 0xBB, 0xBF] : ZipSignature;
        var expectedMediaType = csv ? "text/csv" : MediaType;
        var fileDescription = csv ? "UTF-8 CSV file" : "Excel workbook";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, query.ExportPath(templateId, fileFormat));
            request.Headers.Add(BackendHealthClient.CorrelationIdHeader, correlationId);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return await RefusalAsync(response, status, correlationId, timeout.Token, templateId is not null);
            }

            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, expectedMediaType, StringComparison.OrdinalIgnoreCase))
            {
                return Unexpected(status, correlationId, $"Backend answered with something other than an {fileDescription}. No file was saved.");
            }

            var expected = response.Content.Headers.ContentLength;
            long? rows = response.Headers.TryGetValues(RowsHeader, out var values)
                         && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
            long written;
            var start = new byte[signature.Length];
            await using (var body = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                written = await CopyAsync(body, file, start, timeout.Token);
                await file.FlushAsync(timeout.Token);
                file.Flush(flushToDisk: true);
            }

            if (expected is { } length && length != written)
            {
                return Unexpected(status, correlationId, "The export did not arrive complete. No file was saved.");
            }

            if (written < signature.Length || !start.AsSpan().SequenceEqual(signature))
            {
                return Unexpected(status, correlationId, $"The answer is not an {fileDescription}. No file was saved.");
            }

            // One move: the destination is either the previous file or the complete workbook.
            File.Move(temporary, destination, overwrite: true);
            link.Report(true, null);
            logger.LogInformation(
                "History export saved. Route={Route} Status={Status} Rows={Rows} Bytes={Bytes} ElapsedMs={ElapsedMs} CorrelationId={CorrelationId}",
                Route, status, rows, written, watch.ElapsedMilliseconds, correlationId);
            var blankWarning = response.Headers.TryGetValues("X-SmartTrack-Export-Blanks", out var blankHeaders)
                ? ExportBlankNotice.Parse(blankHeaders.FirstOrDefault()) : null;
            return new(
                HistoryExportOutcome.Saved,
                $"Saved {(rows is { } n ? n.ToString("N0", CultureInfo.InvariantCulture) + " recorded scan(s)" : "the export")} ({written:N0} bytes)." + (blankWarning is null ? "" : " " + blankWarning),
                status, null, rows, written) { BlankWarning = blankWarning };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                "History export cancelled. Route={Route} ElapsedMs={ElapsedMs} CorrelationId={CorrelationId}",
                Route, watch.ElapsedMilliseconds, correlationId);
            return new(HistoryExportOutcome.Cancelled, "Export cancelled. No file was saved.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or HttpIOException)
        {
            // Only the exception type: messages can contain host names and URLs.
            logger.LogWarning(
                "History export failed ({ExceptionType}). Route={Route} ElapsedMs={ElapsedMs} CorrelationId={CorrelationId}",
                ex.GetType().Name, Route, watch.ElapsedMilliseconds, correlationId);
            var message = ex is OperationCanceledException
                ? $"The export did not finish within {Timeout.TotalSeconds:0} s. No file was saved. It is not retried automatically: narrow the filters or try again."
                : "Backend is not reachable. No file was saved.";
            link.Report(ex is OperationCanceledException, message);
            return new(HistoryExportOutcome.Unknown, message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A local file problem (or the connection dropping while the body was read).
            logger.LogWarning(
                "History export could not be written ({ExceptionType}). Route={Route} ElapsedMs={ElapsedMs} CorrelationId={CorrelationId}",
                ex.GetType().Name, Route, watch.ElapsedMilliseconds, correlationId);
            return new(
                HistoryExportOutcome.Failed,
                $"The export could not be saved ({ex.GetType().Name}). The chosen file was not changed.");
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static async Task<long> CopyAsync(Stream body, Stream file, byte[] start, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (total < start.Length)
            {
                Array.Copy(buffer, 0, start, (int)total, (int)Math.Min(read, start.Length - total));
            }

            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
        }

        return total;
    }

    private async Task<HistoryExportResult> RefusalAsync(
        HttpResponseMessage response, int status, string correlationId, CancellationToken cancellationToken, bool hasTemplate)
    {
        var error = await ReadErrorAsync(response, cancellationToken);
        logger.LogWarning(
            "History export refused. Route={Route} Status={Status} ErrorCode={ErrorCode} CorrelationId={CorrelationId}",
            Route, status, error?.ErrorCode, correlationId);
        // The backend's messages are fixed text; its validation details name a field and a rule,
        // never the rejected value.
        var (outcome, message) = (status, error?.ErrorCode) switch
        {
            (404, _) when hasTemplate => (HistoryExportOutcome.Refused, "This template no longer exists. Refresh templates and export again. No file was saved."),
            (422, "export_template_format_mismatch") => (HistoryExportOutcome.Refused, "The template format changed. Refresh templates and export again. No file was saved."),
            (422, "export_too_large") =>
                (HistoryExportOutcome.Refused, $"Too many recorded scans for one export. {error!.Message} No file was saved."),
            (422, _) => (HistoryExportOutcome.Refused, "The backend refused the filters" + Details(error) + ". No file was saved."),
            (404, _) => (HistoryExportOutcome.Refused, "The Batch or Product of these filters no longer exists. No file was saved."),
            (403, _) => (HistoryExportOutcome.Refused, "The backend refused the export (loopback connections only). No file was saved."),
            (503, _) => (HistoryExportOutcome.Unknown, "The backend's database is not available. No file was saved."),
            _ when status >= 500 => (HistoryExportOutcome.Unknown, $"The backend failed (HTTP {status}). No file was saved."),
            _ => (HistoryExportOutcome.Refused, $"The backend refused the export (HTTP {status}). No file was saved."),
        };
        link.Report(true, message);
        return new(outcome, message, status, error?.ErrorCode);
    }

    private HistoryExportResult Unexpected(int status, string correlationId, string message)
    {
        logger.LogWarning(
            "History export answer not understood. Route={Route} Status={Status} CorrelationId={CorrelationId}",
            Route, status, correlationId);
        link.Report(true, message);
        return new(HistoryExportOutcome.Unknown, message, status);
    }

    private static string Details(ExportError? error) =>
        error?.Details is { Count: > 0 } details
            ? ": " + string.Join("; ", details.Take(5).Select(d => $"{d.Field}: {d.Message}"))
            : "";

    private static async Task<ExportError?> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxErrorBodyBytes];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0)
            {
                length += read;
            }

            return JsonSerializer.Deserialize<ExportError>(buffer.AsSpan(0, length), Json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or HttpRequestException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record ExportError(string? ErrorCode, string? Message, List<ExportErrorDetail>? Details);

    private sealed record ExportErrorDetail(string? Field, string? Message);
}
