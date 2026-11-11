using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Api;

/// <summary>One SAP code and what the customer's picklist (or an administrator) says about it.</summary>
public sealed record SapMapping(string SapCode, string DnNumber, string Customer, string Source, string? SourceFile,
    DateTimeOffset UpdatedAt);

public sealed record SapMappingPage(IReadOnlyList<SapMapping> Items, int Total);

/// <summary>The picklist folder import's state. Folder paths are never sent to the client.</summary>
public sealed record SapImportStatus(bool Configured, bool Enabled, DateTimeOffset? LastPollAt, DateTimeOffset? LastSuccessAt,
    string? LastError, string? LastFile, int Mappings);

/// <summary>The automatic export's state. Folder paths are never sent to the client.</summary>
public sealed record SapExportStatus(bool Configured, bool Enabled, string? Mode, int? IntervalMinutes, string? Template,
    DateTimeOffset? LastRunAt, DateTimeOffset? LastSuccessAt, string? LastError, string? LastFile, int PendingBatches,
    string? ColumnsFrom = null);

/// <summary>The Batch a carton barcode names, and whether the backend created it now.</summary>
public sealed record CartonBatch(Guid Id, Guid FactoryId, string Code, bool Created);

/// <summary>What clearing a Factory's production data would delete now.</summary>
public sealed record ProductionDataSummary(int Scans, int Batches, int SapMappings, int PendingRejects);

public sealed record ProductionDataCleared(IReadOnlyDictionary<string, int> Deleted, string Backup);

/// <summary>
/// SAP -> DN mappings, carton Batches, the automatic export and clearing production data (Leschaco). Each request is
/// sent exactly once; a refusal comes back as a fixed, safe message.
/// </summary>
public sealed class SapApiClient(HttpClient http, BackendLink link, ILogger<SapApiClient> logger)
{
    /// <summary>Ordinary requests; only clearing production data (which waits for a database backup) may take longer.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string Unavailable = "Cannot reach the backend. Check that Smart Track is running.";
    private const string General = "The request could not be completed.";

    public Task<AdminResult<SapMappingPage>> ListMappingsAsync(Guid factoryId, string? q, int limit, int offset,
        CancellationToken ct = default)
    {
        var query = $"limit={limit.ToString(CultureInfo.InvariantCulture)}&offset={offset.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(q))
        {
            query += "&q=" + Uri.EscapeDataString(q.Trim());
        }
        return SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/sap-mappings?{query}", null,
            root => root.Deserialize<SapMappingPage>(Json) ?? throw new JsonException(), ct);
    }

    /// <summary>The mapping of one SAP code; Ok with a null value when there is none.</summary>
    public async Task<AdminResult<SapMapping?>> LookupAsync(Guid factoryId, string sapCode, CancellationToken ct = default)
    {
        var result = await SendAsync<SapMapping?>(HttpMethod.Get,
            $"api/v1/factories/{factoryId}/sap-mappings/{Uri.EscapeDataString(sapCode)}", null,
            root => root.Deserialize<SapMapping>(Json) ?? throw new JsonException(), ct);
        return !result.Ok && result.ErrorCode == "mapping_not_found" ? new(true, null, null, "") : result;
    }

    public Task<AdminResult<SapMapping>> SaveMappingAsync(Guid factoryId, string sapCode, string dnNumber, string customer,
        CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/v1/factories/{factoryId}/sap-mappings/{Uri.EscapeDataString(sapCode)}",
            new { dn_number = dnNumber, customer }, root => root.Deserialize<SapMapping>(Json) ?? throw new JsonException(), ct);

    public Task<AdminResult<bool>> DeleteMappingAsync(Guid factoryId, string sapCode, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/v1/factories/{factoryId}/sap-mappings/{Uri.EscapeDataString(sapCode)}", null,
            _ => true, ct, noContent: true);

    public Task<AdminResult<SapImportStatus>> ImportStatusAsync(Guid factoryId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/sap-import-status", null,
            root => root.Deserialize<SapImportStatus>(Json) ?? throw new JsonException(), ct);

    public Task<AdminResult<SapExportStatus>> ExportStatusAsync(Guid factoryId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/sap-export-status", null,
            root => root.Deserialize<SapExportStatus>(Json) ?? throw new JsonException(), ct);

    /// <summary>Queues the unlocked Batch for the automatic export. Never blocks production; the result is only logged.</summary>
    public Task<AdminResult<bool>> RequestExportAsync(Guid factoryId, Guid batchId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/v1/factories/{factoryId}/sap-export/requests", new { batch_id = batchId },
            root => root.GetProperty("queued").GetBoolean(), ct);

    /// <summary>The Batch of a scanned carton for this Product: created by the backend when the Factory has none.</summary>
    public Task<AdminResult<CartonBatch>> CartonBatchAsync(Guid productId, string batchCode, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/v1/products/{productId}/carton-batch", new { batch_code = batchCode },
            root => root.Deserialize<CartonBatch>(Json) ?? throw new JsonException(), ct);

    public Task<AdminResult<ProductionDataSummary>> ProductionDataSummaryAsync(Guid factoryId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/production-data/summary", null,
            root => root.Deserialize<ProductionDataSummary>(Json) ?? throw new JsonException(), ct);

    /// <summary>Backs up the database, then clears. Waits for the backup (up to the client's long timeout).</summary>
    public Task<AdminResult<ProductionDataCleared>> ClearProductionDataAsync(Guid factoryId, string confirmFactoryCode,
        bool includeBatches, bool includeSapMappings, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/v1/factories/{factoryId}/production-data/clear",
            new { confirm_factory_code = confirmFactoryCode, include_batches = includeBatches, include_sap_mappings = includeSapMappings },
            root => root.Deserialize<ProductionDataCleared>(Json) ?? throw new JsonException(), ct, longRunning: true);

    internal static string Message(string? code) => code switch
    {
        "mapping_not_found" => "The SAP code has no mapping.",
        "invalid_sap_code" => "The SAP code must be six digits.",
        "invalid_mapping" => "DN must be 1–64 and Customer 1–200 characters.",
        "batch_product_mismatch" => "This batch number already belongs to another product. Check the carton.",
        "invalid_carton_batch" => "The carton batch number is not valid.",
        "batch_not_found" => "The batch does not exist.",
        "confirmation_mismatch" => "The Factory code does not match. Nothing was cleared.",
        "reject_in_progress" => "A Reject Request is still pending. Stop production and wait, then try again. Nothing was cleared.",
        "batch_fields_exist" => "Batch fixed fields refer to the Batches. Clear without Batches. Nothing was cleared.",
        "backup_failed" => "The database backup failed. Nothing was cleared.",
        "backup_unavailable" => "No database backup is possible on this installation. Nothing was cleared.",
        "role_required" => "Your account cannot do this.",
        "session_required" => "Your session has ended. Log in again.",
        "not_found" => "Not found. Reload and try again.",
        _ => General,
    };

    private static readonly HashSet<string> KnownCodes =
    [
        "mapping_not_found", "invalid_sap_code", "invalid_mapping", "batch_product_mismatch", "invalid_carton_batch",
        "batch_not_found", "confirmation_mismatch", "reject_in_progress", "batch_fields_exist", "backup_failed",
        "backup_unavailable", "role_required", "session_required", "not_found",
    ];

    private static string? Code(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var value = document.RootElement.GetProperty("error_code").GetString();
            return value is not null && KnownCodes.Contains(value) ? value : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private async Task<AdminResult<T>> SendAsync<T>(HttpMethod method, string route, object? body,
        Func<JsonElement, T> read, CancellationToken ct, bool noContent = false, bool longRunning = false)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!longRunning)
        {
            timeout.CancelAfter(RequestTimeout);
        }
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            logger.LogInformation("SAP request. Status={Status}", (int)response.StatusCode);
            link.Report(true, (int)response.StatusCode >= 500 && (int)response.StatusCode != 503
                ? "The backend could not complete the request." : null);
            if (!response.IsSuccessStatusCode)
            {
                var code = Code(text);
                return new(false, default, code, Message(code));
            }
            if (noContent) return new(true, read(default), null, "");
            using var document = JsonDocument.Parse(text);
            return new(true, read(document.RootElement), null, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogWarning("SAP request failed.");
            link.Report(false, Unavailable);
            return new(false, default, null, Unavailable);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException
                                       or NullReferenceException or KeyNotFoundException)
        {
            return new(false, default, null, General);
        }
    }
}
