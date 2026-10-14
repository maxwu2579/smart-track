using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Presentation;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// One source for the backend connection status, and an honest account of how
/// old it is: a past "reachable" is not shown as the present state.
/// </summary>
public class BackendStatusTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 14, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Nothing_observed_is_unknown()
    {
        var time = new ManualTime();
        var link = new BackendLink(time);

        var status = BackendStatus.Describe(link, time.Now);

        Assert.Equal((BackendStatusKind.Unknown, "Backend: UNKNOWN - not contacted yet"), (status.Kind, status.Text));
        Assert.True(BackendStatus.IsStale(link, time.Now));
    }

    [Fact]
    public void An_answer_is_reachable_with_its_time_and_becomes_unknown_when_it_is_old()
    {
        var time = new ManualTime();
        var link = new BackendLink(time);
        link.Report(true, null);

        var fresh = BackendStatus.Describe(link, time.Now + TimeSpan.FromSeconds(30));
        var stale = BackendStatus.Describe(link, time.Now + TimeSpan.FromSeconds(95));

        Assert.Equal((BackendStatusKind.Reachable, "Backend: REACHABLE - last answer 08:00:00 UTC"), (fresh.Kind, fresh.Text));
        // An old success is not presented as the current state.
        Assert.Equal(
            (BackendStatusKind.Unknown, "Backend: UNKNOWN - last answer 08:00:00 UTC, 95 s ago (stale)"),
            (stale.Kind, stale.Text));
        Assert.False(BackendStatus.IsStale(link, time.Now + TimeSpan.FromSeconds(30)));
        Assert.True(BackendStatus.IsStale(link, time.Now + TimeSpan.FromSeconds(31)));
    }

    [Fact]
    public void A_failure_is_not_reachable_and_an_old_failure_is_unknown_too()
    {
        var time = new ManualTime();
        var link = new BackendLink(time);
        link.Report(true, null);
        time.Now += TimeSpan.FromSeconds(5);
        link.Report(false, "Backend is not reachable.");

        var now = BackendStatus.Describe(link, time.Now);
        var later = BackendStatus.Describe(link, time.Now + TimeSpan.FromMinutes(2));

        Assert.Equal((BackendStatusKind.NotReachable, "Backend: NOT REACHABLE - checked 08:00:05 UTC"), (now.Kind, now.Text));
        Assert.Equal(BackendStatusKind.Unknown, later.Kind);
        Assert.Contains("last attempt failed 08:00:05 UTC", later.Text);
    }

    [Fact]
    public async Task Health_check_and_scan_transport_report_into_the_same_link()
    {
        var time = new ManualTime();
        var link = new BackendLink(time);
        var reachable = true;
        var handler = new RecordingHandler((_, _) => reachable
            ? Response(HttpStatusCode.OK, """{"status":"ok"}""")
            : throw new HttpRequestException("synthetic: not reachable"));
        var health = new BackendHealthClient(
            new HttpClient(handler) { BaseAddress = new Uri(FakeStation.BaseUrl) },
            NullLogger<BackendHealthClient>.Instance, link);

        var healthy = await health.CheckAsync(CancellationToken.None);
        var afterHealthy = BackendStatus.Describe(link, time.Now).Kind;
        reachable = false;
        time.Now += TimeSpan.FromSeconds(3);
        var unhealthy = await health.CheckAsync(CancellationToken.None);
        var afterFailure = BackendStatus.Describe(link, time.Now);

        Assert.True(healthy.IsHealthy);
        Assert.Equal(BackendStatusKind.Reachable, afterHealthy);
        Assert.False(unhealthy.IsHealthy);
        // The health check's last success cannot linger next to a newer failure: there is one status.
        Assert.Equal(
            (BackendStatusKind.NotReachable, "Backend: NOT REACHABLE - checked 08:00:03 UTC"),
            (afterFailure.Kind, afterFailure.Text));
        Assert.Equal("Backend is not reachable.", link.LastFault!.Value.Message);
    }

    [Fact]
    public async Task A_failed_scan_request_changes_the_status_that_a_health_check_had_set()
    {
        var world = new ConsoleBackend();
        var station = FakeStation.Over(world);
        var health = new BackendHealthClient(
            new HttpClient(new RecordingHandler((_, _) => Response(HttpStatusCode.OK, """{"status":"ok"}""")))
            {
                BaseAddress = new Uri(FakeStation.BaseUrl),
            },
            NullLogger<BackendHealthClient>.Instance, station.Link);

        await health.CheckAsync(CancellationToken.None);
        var before = BackendStatus.Describe(station.Link, DateTimeOffset.UtcNow).Kind;
        world.Offline = true;
        await station.Api.GetFactoriesAsync(CancellationToken.None);
        var after = BackendStatus.Describe(station.Link, DateTimeOffset.UtcNow).Kind;

        Assert.Equal((BackendStatusKind.Reachable, BackendStatusKind.NotReachable), (before, after));
    }
}
