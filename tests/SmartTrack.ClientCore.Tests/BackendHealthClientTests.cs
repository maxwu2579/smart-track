using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Tests;

public class BackendHealthClientTests
{
    private const string OkBody = """{"status":"ok","service":"smart-track-backend","version":"0.1.0"}""";

    [Fact]
    public async Task Healthy_backend_is_reported_and_request_carries_a_correlation_id()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, OkBody));

        var result = await CreateClient(handler).CheckAsync(CancellationToken.None);

        Assert.True(result.IsHealthy);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://backend.example.invalid/api/v1/health", request.RequestUri!.ToString());
        Assert.Equal(result.CorrelationId, request.Headers.GetValues(BackendHealthClient.CorrelationIdHeader).Single());
        Assert.True(Guid.TryParse(result.CorrelationId, out _));
    }

    [Fact]
    public async Task Each_check_uses_a_new_correlation_id()
    {
        var client = CreateClient(new StubHandler(_ => Json(HttpStatusCode.OK, OkBody)));

        var first = await client.CheckAsync(CancellationToken.None);
        var second = await client.CheckAsync(CancellationToken.None);

        Assert.NotEqual(first.CorrelationId, second.CorrelationId);
    }

    [Fact]
    public async Task Error_status_is_reported_as_unhealthy()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.ServiceUnavailable, """{"error_code":"service_unavailable"}"""));

        var result = await CreateClient(handler).CheckAsync(CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("503", result.Message);
    }

    [Theory]
    [InlineData("""{"status":"degraded"}""")]
    [InlineData("{}")]
    [InlineData("this is not json")]
    public async Task Unexpected_body_is_reported_as_unhealthy(string body)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, body));

        var result = await CreateClient(handler).CheckAsync(CancellationToken.None);

        Assert.False(result.IsHealthy);
    }

    [Fact]
    public async Task Connection_failure_gives_a_safe_message()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("synthetic: host internal-name refused"));

        var result = await CreateClient(handler).CheckAsync(CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Equal("Backend is not reachable.", result.Message);
        Assert.DoesNotContain("internal-name", result.Message);
    }

    [Fact]
    public async Task Timeout_is_reported_as_unhealthy()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("synthetic timeout"));

        var result = await CreateClient(handler).CheckAsync(CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Equal("Backend did not respond in time.", result.Message);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = CreateClient(new StubHandler(_ => Json(HttpStatusCode.OK, OkBody)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CheckAsync(cts.Token));
    }

    private static BackendHealthClient CreateClient(StubHandler handler) =>
        new(
            new HttpClient(handler) { BaseAddress = new Uri("http://backend.example.invalid/") },
            NullLogger<BackendHealthClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>In-memory handler: no test in this project opens a network connection.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}
