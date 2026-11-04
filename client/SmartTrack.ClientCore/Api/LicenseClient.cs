using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Api;

/// <summary>Backend license status; the code itself is never retained here.</summary>
public sealed record LicenseStatus(string? MachineId, string State, DateTimeOffset? ExpiresAt, int? DaysLeft, bool Enforced);

/// <summary>One request per operation, with fixed safe errors and no key logging.</summary>
public sealed class LicenseClient(HttpClient http, BackendLink link, ILogger<LicenseClient> logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string General = "The license request could not be completed.";
    private const string Unavailable = "Cannot reach the backend. Check that Smart Track is running.";
    private sealed class KeyBody(string key)
    {
        public string Key { get; } = key;
        public override string ToString() => nameof(KeyBody);
    }

    public Task<AdminResult<LicenseStatus>> GetStatusAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "api/v1/license", null, cancellationToken);

    public Task<AdminResult<LicenseStatus>> ApplyKeyAsync(string text, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "api/v1/license/keys", new KeyBody(text), cancellationToken);

    private static string? ErrorCode(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            var code = json.RootElement.GetProperty("error_code").GetString();
            return code is "invalid_license_key" or "license_wrong_machine" or "license_key_stale" or "license_key_used"
                or "license_clock_problem" or "not_configured" or "machine_id_unavailable" or "session_required"
                or "role_required" or "not_found" ? code : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static string Message(string? code) => code switch
    {
        "invalid_license_key" => "This is not a valid license key. Copy the whole key and try again.",
        "license_wrong_machine" => "This key was made for another computer. Send this computer's Machine ID to your supplier.",
        "license_key_stale" => "This key is too old. Keys must be entered within 14 days. Ask your supplier for a new key.",
        "license_key_used" => "This key has already been used.",
        "license_clock_problem" => "The computer's clock was set back. Correct the date and time, then try again.",
        "not_configured" => "License checking is not set up in this installation. Contact your supplier.",
        "machine_id_unavailable" => "The Machine ID cannot be read on this computer. Contact your supplier.",
        "session_required" => "Your session has ended. Log in again.",
        "role_required" => "Your account cannot do this.",
        "not_found" => "Not found. Reload the list.",
        _ => General,
    };

    private static LicenseStatus ParseStatus(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var state = root.GetProperty("state").GetString();
        if (state is not ("not_configured" or "machine_id_unavailable" or "none" or "active" or "expiring" or "expired" or "clock_problem"))
        {
            throw new JsonException();
        }
        var enforced = root.GetProperty("enforced").GetBoolean();
        var machine = root.GetProperty("machine_id");
        var expires = root.GetProperty("expires_at");
        var days = root.GetProperty("days_left");
        return new(machine.ValueKind == JsonValueKind.Null ? null : machine.GetString(), state,
            expires.ValueKind == JsonValueKind.Null ? null : expires.GetDateTimeOffset(),
            days.ValueKind == JsonValueKind.Null ? null : days.GetInt32(), enforced);
    }

    private async Task<AdminResult<LicenseStatus>> SendAsync(HttpMethod method, string route, KeyBody? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }
        try
        {
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            logger.LogInformation("License request. Status={Status}", (int)response.StatusCode);
            // A refused key or login is shown on its own page; only a server error is a backend fault.
            link.Report(true, (int)response.StatusCode >= 500 ? "The backend could not complete the license request." : null);
            if (!response.IsSuccessStatusCode)
            {
                var code = ErrorCode(text);
                return new(false, null, code, Message(code));
            }
            return new(true, ParseStatus(text), null, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogWarning("License request failed.");
            link.Report(false, Unavailable);
            return new(false, null, null, Unavailable);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return new(false, null, null, General);
        }
    }
}
