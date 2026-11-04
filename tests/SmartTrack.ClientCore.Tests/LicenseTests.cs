using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

public class LicenseTests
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
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception));
        }
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static string StatusJson(string state, bool enforced = true) => JsonSerializer.Serialize(new
    {
        machine_id = "0000-1111-2222-3333", state, expires_at = (string?)null, days_left = (int?)null, enforced,
    });

    private static UserSession SignedIn()
    {
        var session = new UserSession();
        session.Start(new string('A', 43), new CurrentUser(Guid.NewGuid(), "synthetic", "Synthetic", UserRole.Operator, Guid.NewGuid(), false));
        return session;
    }

    private static LicenseClient Client(HttpClient http, ILogger<LicenseClient>? logger = null) =>
        new(http, new BackendLink(TimeProvider.System), logger ?? NullLogger<LicenseClient>.Instance);

    [Theory]
    [InlineData(68.0, "2 days 20 hours")]
    [InlineData(24.0, "1 day")]
    [InlineData(5.5, "5 hours")]
    [InlineData(0.5, "less than 1 hour")]
    [InlineData(-1.0, "0 hours")]
    public void Remaining_time_is_shown_in_days_and_hours(double hours, string expected)
    {
        var now = new DateTimeOffset(2026, 11, 4, 3, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, LicenseMonitor.Remaining(now.AddHours(hours), now));
    }

    [Theory]
    [InlineData("none", true, true)]
    [InlineData("expired", true, true)]
    [InlineData("clock_problem", true, true)]
    [InlineData("not_configured", true, true)]
    [InlineData("machine_id_unavailable", true, true)]
    [InlineData("active", true, false)]
    [InlineData("expiring", true, false)]
    [InlineData("none", false, false)]
    [InlineData("expired", false, false)]
    [InlineData("clock_problem", false, false)]
    [InlineData("not_configured", false, false)]
    [InlineData("machine_id_unavailable", false, false)]
    [InlineData("active", false, false)]
    [InlineData("expiring", false, false)]
    public void Block_and_banner_follow_enforcement(string state, bool enforced, bool blocked)
    {
        var status = new LicenseStatus(null, state, null, 2, enforced);
        Assert.Equal(blocked, LicenseMonitor.StartBlock(status) is not null);
        var banner = LicenseMonitor.Banner(status);
        if (state == "expiring")
        {
            Assert.Equal("The license expires in 2 day(s). Renew it in Settings › LICENSE.", banner!.Text);
            Assert.Equal(LicenseBannerTone.Warn, banner.Tone);
        }
        else
        {
            Assert.Equal(blocked, banner is not null);
        }
        Assert.Null(LicenseMonitor.StartBlock(null));
    }

    [Fact]
    public async Task Client_maps_errors_without_leaking_key_or_retrying()
    {
        var logger = new CaptureLogger<LicenseClient>();
        var sends = 0;
        var codes = new[] { "invalid_license_key", "license_wrong_machine", "license_key_stale", "license_key_used",
            "license_clock_problem", "not_configured", "machine_id_unavailable" };
        using var http = new HttpClient(new Stub((_, _) => Task.FromResult(Reply(HttpStatusCode.UnprocessableEntity,
            JsonSerializer.Serialize(new { error_code = codes[sends++] }))))) { BaseAddress = new Uri("http://127.0.0.1/") };
        var api = Client(http, logger);
        const string key = "SYNTHETIC-LICENSE-DO-NOT-LOG";
        var results = new List<AdminResult<LicenseStatus>>();
        foreach (var ignored in codes)
        {
            results.Add(await api.ApplyKeyAsync(key));
        }
        Assert.Equal("This is not a valid license key. Copy the whole key and try again.", results[0].Message);
        Assert.Contains("another computer", results[1].Message);
        Assert.Contains("14 days", results[2].Message);
        Assert.Contains("already been used", results[3].Message);
        Assert.Contains("clock", results[4].Message);
        Assert.Contains("not set up", results[5].Message);
        Assert.Contains("Machine ID", results[6].Message);
        Assert.Equal(codes.Length, sends);
        Assert.All(logger.Lines, line => Assert.DoesNotContain(key, line));
        Assert.All(results, result => Assert.DoesNotContain(key, result.ToString()));
    }

    private static async Task<ProductionConsole> SelectedConsole(ConsoleBackend backend, FakeStation station, LicenseMonitor monitor)
    {
        var factory = backend.AddFactory("F-LICENSE");
        var product = backend.AddProduct(factory, "P-LICENSE");
        var batch = backend.AddBatch(factory, "B-LICENSE");
        var console = new ProductionConsole(station.Api, station.Camera, station.Processor, station.SaveGuard, license: monitor);
        Assert.True((await console.LoadFactoriesAsync(CancellationToken.None)).Ok);
        Assert.True((await console.SelectProductAsync(product, CancellationToken.None)).Ok);
        Assert.True(console.SelectBatch(batch).Ok);
        Assert.True(console.LockBatch().Ok);
        return console;
    }

    [Theory]
    [InlineData("expired", false)]
    [InlineData("active", true)]
    public async Task Start_checks_confirmed_license_before_backend_verification(string state, bool expected)
    {
        using var http = new HttpClient(new Stub((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, StatusJson(state)))))
            { BaseAddress = new Uri("http://127.0.0.1/") };
        using var monitor = new LicenseMonitor(Client(http), SignedIn(), TimeProvider.System);
        var backend = new ConsoleBackend();
        var station = FakeStation.Over(backend);
        var console = await SelectedConsole(backend, station, monitor);
        var start = await console.StartAsync(CancellationToken.None);
        Assert.Equal(expected, start.Ok);
        Assert.Equal(expected, console.IsRunning);
        if (!expected)
        {
            Assert.Contains("license has expired", start.Message);
            Assert.Empty(backend.To(HttpMethod.Put, "/products/"));
        }
    }

    [Fact]
    public async Task Expiry_while_running_never_stops_production()
    {
        var state = "active";
        using var http = new HttpClient(new Stub((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, StatusJson(state)))))
            { BaseAddress = new Uri("http://127.0.0.1/") };
        using var monitor = new LicenseMonitor(Client(http), SignedIn(), TimeProvider.System);
        var backend = new ConsoleBackend();
        var station = FakeStation.Over(backend);
        var console = await SelectedConsole(backend, station, monitor);
        Assert.True((await console.StartAsync(CancellationToken.None)).Ok);
        state = "expired";
        Assert.True(await monitor.RefreshAsync());
        Assert.True(console.IsRunning);
        Assert.True(console.Stop().Ok);
        Assert.False(console.IsRunning);
    }

    [Fact]
    public async Task Failed_refresh_blocks_only_after_enforced_status_is_known()
    {
        var online = true;
        using var http = new HttpClient(new Stub((_, _) => online
            ? Task.FromResult(Reply(HttpStatusCode.OK, StatusJson("active")))
            : throw new HttpRequestException())) { BaseAddress = new Uri("http://127.0.0.1/") };
        using var monitor = new LicenseMonitor(Client(http), SignedIn(), TimeProvider.System);
        Assert.True(await monitor.RefreshAsync());
        online = false;
        var backend = new ConsoleBackend();
        var station = FakeStation.Over(backend);
        var console = await SelectedConsole(backend, station, monitor);
        var result = await console.StartAsync(CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal("The license could not be checked. Try again.", result.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_interface_or_unenforced_expiry_does_not_block_start(bool missingInterface)
    {
        using var http = new HttpClient(new Stub((_, _) => Task.FromResult(missingInterface
            ? Reply(HttpStatusCode.NotFound, "{}")
            : Reply(HttpStatusCode.OK, StatusJson("expired", enforced: false)))))
            { BaseAddress = new Uri("http://127.0.0.1/") };
        using var monitor = new LicenseMonitor(Client(http), SignedIn(), TimeProvider.System);
        var backend = new ConsoleBackend();
        var station = FakeStation.Over(backend);
        var console = await SelectedConsole(backend, station, monitor);
        Assert.True((await console.StartAsync(CancellationToken.None)).Ok);
        Assert.True(console.IsRunning);
    }

    [Fact]
    public async Task Monitor_does_not_request_without_login_and_rejects_missing_enforcement()
    {
        var requests = 0;
        using var http = new HttpClient(new Stub((_, _) =>
        {
            requests++;
            return Task.FromResult(Reply(HttpStatusCode.OK, "{\"state\":\"active\"}"));
        })) { BaseAddress = new Uri("http://127.0.0.1/") };
        var session = new UserSession();
        using var monitor = new LicenseMonitor(Client(http), session, TimeProvider.System);
        Assert.False(await monitor.RefreshAsync());
        Assert.Equal(0, requests);
        var result = await Client(http).GetStatusAsync();
        Assert.False(result.Ok);
    }
}
