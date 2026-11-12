using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Api;

/// <summary>A safe-to-display login outcome. It never contains a password or token.</summary>
public sealed record LoginResult(bool Ok, string? ErrorCode, int? RetryAfterSeconds, string Message);

/// <summary>Account requests are sent once and retain credentials only in memory.</summary>
public sealed class AccountsApiClient(HttpClient http, UserSession session, BackendLink link, ILogger<AccountsApiClient> logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string Unavailable = "Cannot reach the backend. Check that Smart Track is running.";
    private const string GeneralFailure = "The account request could not be completed.";

    /// <summary>Signs in or switches users after the new login is confirmed.</summary>
    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken)
    {
        using var reply = await SendAsync(HttpMethod.Post, "api/v1/auth/login", new { username, password }, null, cancellationToken);
        if (reply.Status is null)
        {
            return new(false, null, null, Unavailable);
        }
        if (reply.Status is >= 200 and < 300 && TryLogin(reply.Body, out var token, out var user))
        {
            var old = session.Start(token!, user!);
            if (old is not null && old != token)
            {
                _ = LogoutTokenAsync(old, CancellationToken.None);
            }
            return new(true, null, null, "Signed in.");
        }
        var code = ErrorCode(reply.Body);
        var message = code switch
        {
            "invalid_login" => "Wrong username or password.",
            "account_locked" => $"Too many failed attempts. Try again in {Math.Max(1, (int)Math.Ceiling((reply.RetryAfter ?? 60) / 60d))} minutes.",
            _ => GeneralFailure,
        };
        return new(false, code, reply.RetryAfter, message);
    }

    /// <summary>Signs out locally immediately and makes one best-effort remote request.</summary>
    public Task LogoutAsync(CancellationToken cancellationToken)
    {
        var token = session.Clear(SignedOutReason.LoggedOut);
        if (token is not null)
        {
            _ = LogoutTokenAsync(token, cancellationToken);
        }
        return Task.CompletedTask;
    }

    /// <summary>Changes the current user's password without ending the current session.</summary>
    public async Task<(bool Ok, string? ErrorCode, string Message)> ChangePasswordAsync(
        string current, string newPassword, CancellationToken cancellationToken)
    {
        using var reply = await SendAsync(HttpMethod.Post, "api/v1/auth/password",
            new { current_password = current, new_password = newPassword }, null, cancellationToken);
        if (reply.Status is null)
        {
            return (false, null, Unavailable);
        }
        if (reply.Status is >= 200 and < 300)
        {
            return (true, null, "Password changed.");
        }
        var code = ErrorCode(reply.Body);
        return (false, code, code switch
        {
            "wrong_password" => "The current password is incorrect.",
            "invalid_account" => "The new password must be 8–128 characters.",
            _ => GeneralFailure,
        });
    }

    /// <summary>Refreshes user permissions without allowing an old response to replace a newer session.</summary>
    public async Task<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        var token = session.Token;
        if (token is null)
        {
            return false;
        }
        using var reply = await SendAsync(HttpMethod.Get, "api/v1/auth/me", null, token, cancellationToken);
        if (reply.Status is >= 200 and < 300 && TryUser(reply.Body, out var user))
        {
            session.UpdateIf(token, user!);
            return session.Token == token;
        }
        return false;
    }

    private async Task LogoutTokenAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            using var reply = await SendAsync(HttpMethod.Post, "api/v1/auth/logout", null, token, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Local sign-out already succeeded; never retry the remote request.
        }
        catch (Exception)
        {
            // Best effort; do not surface exception text or credentials.
        }
    }

    private async Task<Reply> SendAsync(HttpMethod method, string route, object? body, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, route);
        if (route == "api/v1/auth/me") request.Options.Set(UserSessionHandler.KeepSessionOnRefreshFailure, true);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(UserSessionHandler.HeaderName, token);
        }
        try
        {
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var seconds = response.Headers.RetryAfter?.Delta is { } delay ? (int)Math.Min(int.MaxValue, Math.Max(0, Math.Ceiling(delay.TotalSeconds))) : (int?)null;
            logger.LogInformation("Account request. Route={Route} Status={Status}", route, (int)response.StatusCode);
            // A wrong password is shown in the dialog; only a server error is a backend fault.
            link.Report(true, (int)response.StatusCode >= 500 ? "The backend could not complete the account request." : null);
            return new Reply((int)response.StatusCode, text, seconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogWarning("Account request failed. Route={Route}", route);
            link.Report(false, Unavailable);
            return new Reply(null, null, null);
        }
    }

    private static string? ErrorCode(string? text)
    {
        try
        {
            using var json = JsonDocument.Parse(text ?? "");
            if (json.RootElement.TryGetProperty("error_code", out var value) && value.ValueKind == JsonValueKind.String)
            {
                var code = value.GetString();
                return code is "invalid_login" or "account_locked" or "wrong_password" or "invalid_account"
                    or "session_required" or "role_required" ? code : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }
        return null;
    }

    private static bool TryLogin(string? text, out string? token, out CurrentUser? user)
    {
        token = null;
        user = null;
        try
        {
            using var json = JsonDocument.Parse(text ?? "");
            var root = json.RootElement;
            var value = root.GetProperty("session_token").GetString();
            if (value is null || value.Length != 43 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                || !ReadUser(root.GetProperty("user"), out user))
            {
                return false;
            }
            token = value;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }

    private static bool TryUser(string? text, out CurrentUser? user)
    {
        user = null;
        try
        {
            using var json = JsonDocument.Parse(text ?? "");
            return ReadUser(json.RootElement, out user);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }

    internal static UserRole? ParseRole(string? role) => role switch
    {
        "SUPER" => UserRole.Super,
        "FACTORY_ADMIN" => UserRole.FactoryAdmin,
        "OPERATOR" => UserRole.Operator,
        _ => null,
    };

    private static bool ReadUser(JsonElement json, out CurrentUser? user)
    {
        user = null;
        var role = ParseRole(json.GetProperty("role").GetString());
        var factory = json.GetProperty("factory_id");
        var id = json.GetProperty("id").GetGuid();
        var username = json.GetProperty("username").GetString();
        var display = json.GetProperty("display_name").GetString();
        if (role is null || username is null || display is null || id == Guid.Empty)
        {
            return false;
        }
        user = new CurrentUser(id, username, display, role.Value,
            factory.ValueKind == JsonValueKind.Null ? null : factory.GetGuid(), json.TryGetProperty("features", out var features)
                ? features.EnumerateArray().Select(item => item.GetString() ?? throw new JsonException()).ToArray() : []);
        return true;
    }

    // A class, not a record: its default ToString never includes the response body.
    private sealed class Reply(int? status, string? body, int? retryAfter) : IDisposable
    {
        public int? Status { get; } = status;
        public string? Body { get; } = body;
        public int? RetryAfter { get; } = retryAfter;
        public void Dispose() { }
    }
}
