using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Tests;

public class AdminApiTests
{
    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new Stub(send)) { BaseAddress = new Uri("http://127.0.0.1/") };
    private static HttpResponseMessage Response(HttpStatusCode status, string body = "{}") => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
    private static string UserJson(Guid id) => JsonSerializer.Serialize(new { id, username = "alice", display_name = "Alice",
        role = "OPERATOR", factory_id = (Guid?)null, can_export_history = false, active = true, version_number = 2 });
    private static AdminApiClient Api(HttpClient client, ILogger<AdminApiClient>? logger = null) =>
        new(client, new BackendLink(TimeProvider.System), logger ?? NullLogger<AdminApiClient>.Instance);
    private static AuditReporter Reporter(HttpClient client) =>
        new(client, Options.Create(new ClientOptions { FakeScanEnabled = true }), NullLogger<AuditReporter>.Instance);

    [Fact]
    public async Task Update_sends_only_supplied_fields()
    {
        string? payload = null;
        var id = Guid.NewGuid();
        using var client = Client(async (request, ct) =>
        {
            payload = await request.Content!.ReadAsStringAsync(ct);
            return Response(HttpStatusCode.OK, UserJson(id));
        });
        var result = await Api(client).UpdateUserAsync(id, 7, active: false);
        Assert.True(result.Ok);
        Assert.Equal(UserRole.Operator, result.Value!.Role);
        using var doc = JsonDocument.Parse(payload!);
        Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
        Assert.Equal(7, doc.RootElement.GetProperty("expected_version").GetInt32());
        Assert.False(doc.RootElement.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Known_errors_have_displayable_messages_and_writes_are_not_retried()
    {
        var count = 0;
        using var client = Client((_, _) => Task.FromResult(Response(HttpStatusCode.Conflict,
            ++count == 1 ? "{\"error_code\":\"duplicate_username\"}" : "{\"error_code\":\"stale_version\"}")));
        var api = Api(client);
        var first = await api.CreateUserAsync(Guid.NewGuid(), "alice", "Alice", UserRole.Operator, "password", false);
        var second = await api.UpdateUserAsync(Guid.NewGuid(), 1, active: false);
        Assert.Equal("This username is already in use.", first.Message);
        Assert.Equal("This account was changed elsewhere. Reload the list and try again.", second.Message);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task Audit_page_and_query_are_decoded_and_encoded()
    {
        Uri? uri = null;
        var id = Guid.NewGuid();
        using var client = Client((request, _) =>
        {
            uri = request.RequestUri;
            return Task.FromResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(new { items = new[] {
                new { id, occurred_at = "2026-11-03T01:02:03Z", action = "login", actor_username = "alice", target_type = (string?)null,
                    target_id = (Guid?)null, target_username = (string?)null, details = new { enabled = true } } }, next = "a+b/=" })));
        });
        var from = DateTimeOffset.Parse("2026-11-03T01:02:03+08:00");
        var result = await Api(client).ListAuditAsync(Guid.NewGuid(), occurredFrom: from, action: "login & more", limit: 2, before: "a+b/=");
        Assert.True(result.Ok);
        Assert.Equal("a+b/=", result.Value!.Next);
        Assert.Equal(id, Assert.Single(result.Value.Items).Id);
        Assert.True(result.Value.Items[0].Details["enabled"].GetBoolean());
        Assert.Contains("action=login%20%26%20more", uri!.Query);
        Assert.Contains("before=a%2Bb%2F%3D", uri.Query);
        Assert.Contains("%2B08%3A00", uri.Query);
    }

    [Fact]
    public async Task Reporter_returns_immediately_when_backend_does_not_respond()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (_, ct) => { received.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Response(HttpStatusCode.OK); });
        using var reporter = Reporter(client);
        var watch = Stopwatch.StartNew();
        reporter.ReportProductionStopped(Guid.NewGuid(), "P", "B", 1);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Reporter_validates_and_emits_only_fixed_fields()
    {
        var bodies = new List<string>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            if (bodies.Count == 2) received.TrySetResult();
            return Response(HttpStatusCode.NoContent);
        });
        using var reporter = Reporter(client);
        var factory = Guid.NewGuid();
        reporter.ReportSettingsChanged(factory, "wrong", ["Name"]);
        reporter.ReportSettingsChanged(factory, "camera", ["bad name"]);
        reporter.ReportSettingsChanged(factory, "camera", ["Name\n"]);
        reporter.ReportProductionStarted(factory, null, "B", 3);
        reporter.ReportSettingsChanged(factory, "plc", ["Mode", "Port.Number"]);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var first = JsonDocument.Parse(bodies[0]);
        Assert.Equal(new[] { "action", "details", "factory_id" }, first.RootElement.EnumerateObject().Select(x => x.Name).Order().ToArray());
        Assert.Equal(new[] { "batch_code", "session" }, first.RootElement.GetProperty("details").EnumerateObject().Select(x => x.Name).Order().ToArray());
        using var second = JsonDocument.Parse(bodies[1]);
        Assert.Equal("Mode,Port.Number", second.RootElement.GetProperty("details").GetProperty("fields").GetString());
        Assert.Equal(2, bodies.Count);
    }

    [Fact]
    public async Task Reporter_failures_do_not_escape_or_retry()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        using var client = Client((_, _) => { Interlocked.Increment(ref count); received.TrySetResult(); throw new HttpRequestException(); });
        using var reporter = Reporter(client);
        reporter.ReportProductionStopped(Guid.NewGuid(), null, null, 1);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reporter.Dispose();
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Passwords_never_appear_in_client_logs_or_result()
    {
        const string secret = "synthetic-password-secret";
        var logger = new CaptureLogger<AdminApiClient>();
        using var client = Client((_, _) => Task.FromResult(Response(HttpStatusCode.Conflict,
            "{\"error_code\":\"duplicate_username\",\"message\":\"" + secret + "\"}")));
        var api = Api(client, logger);
        var create = await api.CreateUserAsync(Guid.NewGuid(), "alice", "Alice", UserRole.Operator, secret, false);
        var reset = await api.ResetPasswordAsync(Guid.NewGuid(), secret);
        Assert.DoesNotContain(secret, create.ToString());
        Assert.DoesNotContain(secret, reset.ToString());
        Assert.All(logger.Lines, line => Assert.DoesNotContain(secret, line));
        Assert.Equal(2, logger.Lines.Count);
    }
}
