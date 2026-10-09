using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Api;

/// <summary>Outcome of a health check, with a message that is safe to show to a user.</summary>
public sealed record BackendHealthResult(bool IsHealthy, string Message, string CorrelationId);

/// <summary>Calls the backend health endpoint. Connectivity only; no business rules.</summary>
public sealed class BackendHealthClient(HttpClient httpClient, ILogger<BackendHealthClient> logger)
{
    public const string CorrelationIdHeader = "X-Correlation-ID";
    public const string HealthPath = "api/v1/health";

    public async Task<BackendHealthResult> CheckAsync(CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Get, HealthPath);
        request.Headers.Add(CorrelationIdHeader, correlationId);

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Backend health check returned HTTP {StatusCode}. CorrelationId={CorrelationId}",
                    (int)response.StatusCode, correlationId);
                return new(false, $"Backend returned HTTP {(int)response.StatusCode}.", correlationId);
            }

            var body = await response.Content.ReadFromJsonAsync<HealthBody>(cancellationToken);
            if (body?.Status != "ok")
            {
                logger.LogWarning(
                    "Backend health check returned an unexpected body. CorrelationId={CorrelationId}",
                    correlationId);
                return new(false, "Backend returned an unexpected health response.", correlationId);
            }

            logger.LogInformation("Backend health check OK. CorrelationId={CorrelationId}", correlationId);
            return new(true, "Backend is reachable.", correlationId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            // Only the exception type is logged: messages can contain host names and URLs.
            logger.LogWarning(
                "Backend health check failed ({ExceptionType}). CorrelationId={CorrelationId}",
                ex.GetType().Name, correlationId);
            var message = ex switch
            {
                OperationCanceledException => "Backend did not respond in time.",
                JsonException => "Backend returned an unexpected health response.",
                _ => "Backend is not reachable.",
            };
            return new(false, message, correlationId);
        }
    }

    private sealed record HealthBody([property: JsonPropertyName("status")] string? Status);
}
