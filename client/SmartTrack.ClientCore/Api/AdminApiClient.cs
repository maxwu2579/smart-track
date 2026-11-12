using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Api;

/// <summary>A safe-to-display result of an administrator request.</summary>
public sealed record AdminResult<T>(bool Ok, T? Value, string? ErrorCode, string Message);
public sealed record ManagedUser(Guid Id, string Username, string DisplayName, UserRole Role, Guid? FactoryId,
    bool Active, int VersionNumber);
public sealed record RoleFeatureOption(string Key, bool OperatorAllowed);
public sealed record RoleFeatures(int Version, IReadOnlyList<string> Admin, IReadOnlyList<string> Operator,
    IReadOnlyList<RoleFeatureOption> Features);
public sealed record AuditEntry(Guid Id, DateTimeOffset OccurredAt, string Action, string? ActorUsername,
    string? TargetType, Guid? TargetId, string? TargetUsername, IReadOnlyDictionary<string, JsonElement> Details);
public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, string? Next);

/// <summary>Administrator requests; each request is sent exactly once.</summary>
public sealed class AdminApiClient(HttpClient http, BackendLink link, ILogger<AdminApiClient> logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string Unavailable = "Cannot reach the backend. Check that Smart Track is running.";
    private const string General = "The account request could not be completed.";
    private sealed record UserWire(Guid Id, string Username, string DisplayName, string Role, Guid? FactoryId,
        bool Active, int VersionNumber);
    private sealed record SwitchWire(bool Enabled);
    private sealed class PasswordBody(string password)
    {
        public string Password { get; } = password;
        public override string ToString() => nameof(PasswordBody);
    }
    private sealed class CreateBody(string username, string displayName, string role, string password)
    {
        public string Username { get; } = username;
        public string DisplayName { get; } = displayName;
        public string Role { get; } = role;
        public string Password { get; } = password;
        public override string ToString() => nameof(CreateBody);
    }

    public async Task<AdminResult<IReadOnlyList<ManagedUser>>> ListUsersAsync(Guid factoryId, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/users", null, root =>
            (IReadOnlyList<ManagedUser>)root.Deserialize<UserWire[]>(Json)!.Select(ToUser).ToArray(), ct);

    public async Task<AdminResult<ManagedUser>> CreateUserAsync(Guid factoryId, string username, string displayName,
        UserRole role, string password, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Post, $"api/v1/factories/{factoryId}/users", new CreateBody(username, displayName, RoleText(role), password), root => ToUser(root.Deserialize<UserWire>(Json)!), ct);

    public async Task<AdminResult<ManagedUser>> UpdateUserAsync(Guid userId, int expectedVersion, string? displayName = null,
        bool? active = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object> { ["expected_version"] = expectedVersion };
        if (displayName is not null) body["display_name"] = displayName;
        if (active.HasValue) body["active"] = active.Value;
        return await SendAsync(HttpMethod.Patch, $"api/v1/users/{userId}", body,
            root => ToUser(root.Deserialize<UserWire>(Json)!), ct);
    }

    public Task<AdminResult<bool>> ResetPasswordAsync(Guid userId, string password, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/v1/users/{userId}/password-reset", new PasswordBody(password), _ => true, ct, noContent: true);

    public Task<AdminResult<bool>> GetOperatorRecordingAsync(Guid factoryId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/operator-recording", null,
            root => root.Deserialize<SwitchWire>(Json)!.Enabled, ct);
    public Task<AdminResult<bool>> SetOperatorRecordingAsync(Guid factoryId, bool enabled, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/v1/factories/{factoryId}/operator-recording", new { enabled },
            root => root.Deserialize<SwitchWire>(Json)!.Enabled, ct);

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

    public Task<AdminResult<RoleFeatures>> GetRoleFeaturesAsync(Guid factoryId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"api/v1/factories/{factoryId}/role-features", null,
            root => root.Deserialize<RoleFeatures>(Json) ?? throw new JsonException(), ct);

    public Task<AdminResult<RoleFeatures>> SetRoleFeaturesAsync(Guid factoryId, UserRole role, int expectedVersion,
        IReadOnlyList<string> features, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/v1/factories/{factoryId}/role-features/{RoleText(role)}",
            new { expected_version = expectedVersion, features },
            root => root.Deserialize<RoleFeatures>(Json) ?? throw new JsonException(), ct);

    private static ManagedUser ToUser(UserWire wire)
    {
        var role = AccountsApiClient.ParseRole(wire.Role) ?? throw new JsonException();
        if (wire.Id == Guid.Empty || wire.Username is null || wire.DisplayName is null) throw new JsonException();
        return new(wire.Id, wire.Username, wire.DisplayName, role, wire.FactoryId, wire.Active, wire.VersionNumber);
    }
    private static string RoleText(UserRole role) => role switch
    {
        UserRole.Super => "SUPER", UserRole.FactoryAdmin => "FACTORY_ADMIN", UserRole.Operator => "OPERATOR",
        _ => "UNKNOWN",
    };
    private static string Message(string? code) => code switch
    {
        "duplicate_username" => "This username is already in use.",
        "invalid_account" => "Check the username (a letter first, then letters, digits, _ . -) and the password (8–128 characters).",
        "role_required" => "Your account cannot do this.",
        "invalid_features" => "These features cannot be granted. Check the ADMIN column and reload.",
        "stale_features" => "Permissions changed elsewhere. Reload before saving.",
        "stale_version" => "This account was changed elsewhere. Reload the list and try again.",
        "not_found" => "Not found. Reload the list.",
        "session_required" => "Your session has ended. Log in again.",
        _ => General,
    };
    private static string? Code(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var value = document.RootElement.GetProperty("error_code").GetString();
            return value is "duplicate_username" or "invalid_account" or "role_required" or "stale_version"
                or "not_found" or "session_required" or "invalid_features" or "stale_features" ? value : null;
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
            link.Report(true, (int)response.StatusCode >= 500 ? "The backend could not complete the account request." : null);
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
