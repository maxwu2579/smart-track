using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

public class RejectWarningsAndRestartTests
{
    /// <summary>A backend holding `total` warnings, served newest first in pages, like the real one.</summary>
    private sealed class WarningsBackend(int total)
    {
        public List<Guid> Ids { get; } = [.. Enumerable.Range(0, total).Select(_ => Guid.NewGuid())];

        public HttpResponseMessage Respond(SentRequest request, int number)
        {
            if (!request.Is(HttpMethod.Get, "/warnings"))
            {
                return request.Is(HttpMethod.Get, "/history-setting")
                    ? Response(HttpStatusCode.OK, """{"enabled":true,"changed_at":null}""")
                    : Response(HttpStatusCode.OK, "[]");
            }

            var query = request.PathAndQuery.Split('?')[1].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var limit = int.Parse(query["limit"]);
            var start = query.TryGetValue("cursor", out var cursor) ? int.Parse(cursor) : 0;
            var page = Ids.Skip(start).Take(limit).ToList();
            var more = start + page.Count < Ids.Count;
            return Response(HttpStatusCode.OK, Warnings(page, Ids.Count, more, more ? (start + page.Count).ToString() : null));
        }
    }

    [Fact]
    public async Task First_page_states_total_loaded_and_that_more_exist()
    {
        var backend = new WarningsBackend(263);
        var station = FakeStation.Over(new RecordingHandler(backend.Respond));

        await station.Warnings.RefreshAsync(CancellationToken.None);

        Assert.Equal((263, 50, true), (station.Warnings.TotalCount, station.Warnings.Items.Count, station.Warnings.HasMore));
        Assert.Equal("Reject warnings: 263 total, 50 loaded. MORE WARNINGS EXIST - use Load More.", station.Warnings.Summary);
        Assert.Equal(backend.Ids.Take(50), station.Warnings.Items.Select(item => item.SourceEventId));
    }

    [Fact]
    public async Task Load_more_appends_older_pages_until_everything_is_loaded()
    {
        var backend = new WarningsBackend(120);
        var handler = new RecordingHandler(backend.Respond);
        var warnings = FakeStation.Over(handler).Warnings;

        await warnings.RefreshAsync(CancellationToken.None);
        await warnings.LoadMoreAsync(CancellationToken.None);
        var afterSecond = (warnings.Items.Count, warnings.HasMore, warnings.Summary);
        await warnings.LoadMoreAsync(CancellationToken.None);
        await warnings.LoadMoreAsync(CancellationToken.None);

        Assert.Equal((100, true, "Reject warnings: 120 total, 100 loaded. MORE WARNINGS EXIST - use Load More."), afterSecond);
        Assert.Equal(backend.Ids, warnings.Items.Select(item => item.SourceEventId));
        Assert.Equal("Reject warnings: 120 total, 120 loaded. All loaded.", warnings.Summary);
        // The last call had nothing to read and sent nothing.
        Assert.Equal(
            ["limit=50", "limit=50&cursor=50", "limit=50&cursor=100"],
            handler.Requests.Select(request => request.PathAndQuery.Split('?')[1]));
    }

    [Fact]
    public async Task Refresh_starts_again_from_the_first_page_and_shows_new_warnings_first()
    {
        var backend = new WarningsBackend(70);
        var warnings = FakeStation.Over(new RecordingHandler(backend.Respond)).Warnings;
        await warnings.RefreshAsync(CancellationToken.None);
        await warnings.LoadMoreAsync(CancellationToken.None);
        var arrived = Guid.NewGuid();
        backend.Ids.Insert(0, arrived);

        await warnings.RefreshAsync(CancellationToken.None);

        Assert.Equal((71, 50, true), (warnings.TotalCount, warnings.Items.Count, warnings.HasMore));
        Assert.Equal(arrived, warnings.Items[0].SourceEventId);
    }

    [Fact]
    public async Task Zero_warnings_and_exactly_one_page_are_said_plainly()
    {
        var none = FakeStation.Over(new RecordingHandler(new WarningsBackend(0).Respond)).Warnings;
        var full = FakeStation.Over(new RecordingHandler(new WarningsBackend(50).Respond)).Warnings;

        await none.RefreshAsync(CancellationToken.None);
        await full.RefreshAsync(CancellationToken.None);

        Assert.Equal("Reject warnings: 0 total, 0 loaded. All loaded.", none.Summary);
        Assert.Equal("Reject warnings: 50 total, 50 loaded. All loaded.", full.Summary);
    }

    [Fact]
    public async Task Rows_already_loaded_are_not_listed_twice_when_pages_overlap()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        var handler = new RecordingHandler((request, _) => request.PathAndQuery.Contains("cursor")
            ? Response(HttpStatusCode.OK, Warnings([ids[1], ids[2]], 3, false, null))
            : Response(HttpStatusCode.OK, Warnings([ids[0], ids[1]], 3, true, "next")));
        var warnings = FakeStation.Over(handler).Warnings;

        await warnings.RefreshAsync(CancellationToken.None);
        await warnings.LoadMoreAsync(CancellationToken.None);

        Assert.Equal(ids, warnings.Items.Select(item => item.SourceEventId));
    }

    [Fact]
    public async Task Failed_read_is_visible_and_does_not_pass_older_data_off_as_current()
    {
        var backend = new WarningsBackend(60);
        var fail = false;
        var handler = new RecordingHandler((request, number) =>
            fail ? throw new HttpRequestException("synthetic") : backend.Respond(request, number));
        var station = FakeStation.Over(handler);
        var before = FakeStation.Over(new RecordingHandler((_, _) => throw new HttpRequestException("synthetic"))).Warnings;

        await before.RefreshAsync(CancellationToken.None);
        await station.Warnings.RefreshAsync(CancellationToken.None);
        fail = true;
        await station.Warnings.RefreshAsync(CancellationToken.None);
        var afterFailedRefresh = station.Warnings.Summary;
        await station.Warnings.LoadMoreAsync(CancellationToken.None);

        Assert.Equal("Warnings NOT loaded. Backend is not reachable.", before.Summary);
        Assert.Null(before.TotalCount);
        Assert.Equal(
            "Reject warnings: 60 total, 50 loaded. MORE WARNINGS EXIST - use Load More."
            + " LAST READ FAILED (showing older data): Backend is not reachable.",
            afterFailedRefresh);
        Assert.Equal(50, station.Warnings.Items.Count);
        Assert.Contains("LAST READ FAILED", station.Warnings.Summary);
    }

    [Fact]
    public async Task Refused_cursor_tells_the_user_to_refresh()
    {
        var handler = new RecordingHandler((request, _) => request.PathAndQuery.Contains("cursor")
            ? Error(422, "validation_error", "Request validation failed.")
            : Response(HttpStatusCode.OK, Warnings([Guid.NewGuid()], 5, true, "stale")));
        var warnings = FakeStation.Over(handler).Warnings;

        await warnings.RefreshAsync(CancellationToken.None);
        await warnings.LoadMoreAsync(CancellationToken.None);

        Assert.Contains("The list position was refused; use Refresh.", warnings.LastError);
        Assert.Single(warnings.Items);
    }

    [Fact]
    public async Task Listing_refreshing_and_paging_warnings_never_dispatches_anything()
    {
        var backend = new WarningsBackend(230);
        var handler = new RecordingHandler(backend.Respond);
        var station = FakeStation.Over(handler);

        await station.Warnings.RefreshAsync(CancellationToken.None);
        while (station.Warnings.HasMore)
        {
            await station.Warnings.LoadMoreAsync(CancellationToken.None);
        }

        await station.Warnings.RefreshAsync(CancellationToken.None);

        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.All(handler.Requests, request => Assert.EndsWith("/reject-requests/warnings", request.Path));
    }

    [Fact]
    public async Task Starting_the_application_services_with_old_requests_present_dispatches_nothing()
    {
        // A "restart": a new container, so a new, empty guard and a new FakePLC,
        // against a backend that holds old PENDING and DISPATCHING requests.
        var backend = new WarningsBackend(140);
        var handler = new RecordingHandler(backend.Respond);
        for (var restart = 0; restart < 3; restart++)
        {
            await using var provider = BuildProvider(handler);
            var api = provider.GetRequiredService<FakeScanApiClient>();
            var warnings = provider.GetRequiredService<RejectWarningsList>();

            // Everything the window does when it opens.
            await api.GetHistorySettingAsync(CancellationToken.None);
            await api.GetFactoriesAsync(CancellationToken.None);
            await warnings.RefreshAsync(CancellationToken.None);
            await warnings.LoadMoreAsync(CancellationToken.None);
            await warnings.LoadMoreAsync(CancellationToken.None);

            Assert.Equal(140, warnings.Items.Count);
            Assert.Equal(0, provider.GetRequiredService<FakePlc>().InvocationCount);
            Assert.All(warnings.Items, item => Assert.False(
                provider.GetRequiredService<DispatchAttemptGuard>().IsConsumed(item.SourceEventId, Guid.Empty)));
        }

        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public void One_guard_and_one_fake_plc_exist_per_process_and_the_driver_is_the_fake()
    {
        using var provider = BuildProvider(new RecordingHandler((_, _) => Response(HttpStatusCode.OK, "[]")));

        Assert.Same(provider.GetRequiredService<DispatchAttemptGuard>(), provider.GetRequiredService<DispatchAttemptGuard>());
        Assert.Same(provider.GetRequiredService<FakePlc>(), provider.GetRequiredService<IRejectDriver>());
        Assert.NotNull(provider.GetRequiredService<ScanProcessor>());
        Assert.NotNull(provider.GetRequiredService<FakeCamera>());
        Assert.NotNull(provider.GetRequiredService<BackendLink>());
    }

    [Fact]
    public void Only_the_dispatcher_can_reach_the_driver_and_only_the_scan_flow_can_reach_the_dispatcher()
    {
        // Structural: a class that is not given the driver cannot call it. The
        // warnings list, the API client and the camera are not given it.
        var types = typeof(RejectDispatcher).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.Name.Contains('<')).ToList();

        static IEnumerable<Type> Dependencies(Type type) =>
            type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
                .Concat(type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public).Select(f => f.FieldType));

        var driverUsers = types.Where(t => Dependencies(t).Any(d => d == typeof(IRejectDriver) || d == typeof(FakePlc)));
        var dispatcherUsers = types.Where(t => Dependencies(t).Contains(typeof(RejectDispatcher)));
        var guardUsers = types.Where(t => Dependencies(t).Contains(typeof(DispatchAttemptGuard)));

        Assert.Equal([typeof(RejectDispatcher)], driverUsers);
        Assert.Equal([typeof(ScanProcessor)], dispatcherUsers);
        Assert.Equal([typeof(RejectDispatcher)], guardUsers);
        Assert.Equal(
            [typeof(FakeScanApiClient)],
            typeof(RejectWarningsList).GetConstructors().Single().GetParameters().Select(p => p.ParameterType));
    }

    private static ServiceProvider BuildProvider(HttpMessageHandler handler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmartTrack:Environment"] = "Test",
                ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
                ["SmartTrack:FakeScanEnabled"] = "true",
                ["SmartTrack:HttpRetryDelayMilliseconds"] = "0",
            })
            .Build();
        var services = new ServiceCollection().AddLogging().AddSmartTrackClientCore(configuration);
        services.AddHttpClient<FakeScanApiClient>().ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }
}
