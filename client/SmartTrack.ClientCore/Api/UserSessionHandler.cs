using System.Net;
using System.Text.Json;

namespace SmartTrack.ClientCore.Api;

/// <summary>Adds the current session and only expires the token that received session_required.</summary>
public sealed class UserSessionHandler(UserSession session) : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<bool> KeepSessionOnRefreshFailure = new("KeepSessionOnRefreshFailure");
    public const string HeaderName = "X-SmartTrack-Session";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = request.Headers.TryGetValues(HeaderName, out var supplied)
            ? supplied.SingleOrDefault() : session.Token;
        if (token is not null && !request.Headers.Contains(HeaderName))
        {
            request.Headers.TryAddWithoutValidation(HeaderName, token);
        }
        var response = await base.SendAsync(request, cancellationToken);
        if (token is null || response.StatusCode != HttpStatusCode.Unauthorized
            || request.Options.TryGetValue(KeepSessionOnRefreshFailure, out var keepSession) && keepSession)
        {
            return response;
        }
        try
        {
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error_code", out var code)
                && code.ValueKind == JsonValueKind.String && code.GetString() == "session_required")
            {
                session.ExpireIf(token);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or NotSupportedException)
        {
            // Leave the session intact if the refusal is not understood.
        }
        return response;
    }
}
