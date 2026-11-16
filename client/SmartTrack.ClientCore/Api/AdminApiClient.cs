using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Api;

/// <summary>A safe-to-display result of an administrator request.</summary>
public sealed record AdminResult<T>(bool Ok, T? Value, string? ErrorCode, string Message);
public sealed record AuditEntry(Guid Id, DateTimeOffset OccurredAt, string Action, string? ActorUsername,
    string? TargetType, Guid? TargetId, string? TargetUsername, IReadOnlyDictionary<string, JsonElement> Details);
public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, string? Next);

/// <summary>Audit log requests; each request is sent exactly once.</summary>
public sealed class AdminApiClient(HttpClient http, BackendLink link, ILogger<AdminApiClient> logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string Unavailable = "Cannot reach the backend. Check that Smart Track is running.";
    private const string General = "The request could not be completed.";
    public Task<AdminResult<AuditPage>> ListAuditAsync(Guid factoryId, DateTimeOffset? occurredFrom = null,
        DateTimeOffset? occurredTo = null, string? action = null, int limit = 200, string? before = null,
        CancellationToken ct = default)
    {
        var query = new List<string> { $"limit={limit.ToString(CultureInfo.InvariantCulture)}" };
        void Add(string name, string? value) { if (value is not null) query.Add($"{name}={Uri.EscapeDataString(value)}"); }
        Add("occurred_from", occurredFrom?.ToString("O", CultureInfo.InvariantCulture));
        Add("occurred_to", occurredTo?.ToString("O", CultureInfo.InvariantCulture));
        Add("action", action);
        Add("before", before);
        return SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/audit-events?{string.Join("&", query)}", null,
            root => root.Deserialize<AuditPage>(Json) ?? throw new JsonException(), ct);
    }

    private static string Message(string? code) => code switch
    {
        "not_found" => "Not found. Reload the list.",
        _ => General,
    };
    private static string? Code(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var value = document.RootElement.GetProperty("error_code").GetString();
            return value is "not_found" ? value : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }
    private async Task<AdminResult<T>> SendAsync<T>(HttpMethod method, string route, object? body,
        Func<JsonElement, T> read, CancellationToken ct, bool noContent = false)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        try
        {
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            logger.LogInformation("Administrator request. Status={Status}", (int)response.StatusCode);
            // A refused change is shown on its own page; only a server error is a backend fault.
            link.Report(true, (int)response.StatusCode >= 500 ? "The backend could not complete the request." : null);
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
            logger.LogWarning("Administrator request failed.");
            link.Report(false, Unavailable);
            return new(false, default, null, Unavailable);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or NullReferenceException)
        {
            return new(false, default, null, General);
        }
    }
}
