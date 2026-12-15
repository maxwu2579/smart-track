using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The operator Console and the configuration editor against the real backend in
/// another process and real PostgreSQL (Phase 1.1F, Gate B). Everything is done
/// through the client, as the window does it. FakeCamera and FakePLC only.
/// </summary>
[Collection(BackendCollection.Name)]
public class ConsoleIntegrationTests(BackendProcess backend) : IAsyncLifetime
{
    private const string Fake = "api/v1/internal/fake";
    private static readonly CancellationToken None = CancellationToken.None;

    public async Task InitializeAsync()
    {
        if (BackendProcess.Configured)
        {
            await backend.ResetAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private FakeStation Station(HttpMessageHandler? handler = null) =>
        FakeStation.Over(handler ?? new SocketsHttpHandler(), baseAddress: backend.BaseAddress);

    private static async Task<ConsoleScanResult> ScanAsync(FakeStation station, string barcode, decimal score, int count)
    {
        var scan = station.Console.Emit(barcode, score, count);
        Assert.NotNull(scan);
        return await station.Console.ProcessAsync(scan, None);
    }

    private static Guid ProductId(FakeStation station, string code) =>
        station.Console.Products.Single(product => product.Code == code).Id;

    private static Guid BatchId(FakeStation station, string code) =>
        station.Console.Batches.Single(batch => batch.Code == code).Id;

    /// <summary>Through the client only: a Factory, Products P-50-12 and P-80-8 with limits, Batches B1 and B2.</summary>
    private static async Task ConfigureAsync(FakeStation station)
    {
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None)).Ok);
        Assert.True((await station.Editor.CreateProductAsync("P-50-12", "Synthetic wide", None)).Ok);
        Assert.True((await station.Editor.CreateProductAsync("P-80-8", "Synthetic strict", None)).Ok);
        Assert.True((await station.Editor.SaveLimitsAsync(ProductId(station, "P-50-12"), "50", "12", None)).Ok);
        Assert.True((await station.Editor.SaveLimitsAsync(ProductId(station, "P-80-8"), "80", "8", None)).Ok);
        Assert.True((await station.Editor.CreateBatchAsync("B1", None)).Ok);
        Assert.True((await station.Editor.CreateBatchAsync("B2", None)).Ok);
    }

    private static async Task StartAsync(FakeStation station, string product, string batch)
    {
        Assert.True((await station.Console.SelectProductAsync(ProductId(station, product), None)).Ok);
        if (!station.Console.IsBatchLocked)
        {
            Assert.True(station.Console.SelectBatch(BatchId(station, batch)).Ok);
            Assert.True(station.Console.LockBatch().Ok);
        }

        var started = await station.Console.StartAsync(None);
        Assert.True(started.Ok, started.Message);
    }

    [PostgresFact]
    public async Task Operator_workflow_from_an_empty_database_to_scans_under_a_locked_batch()
    {
        var station = Station();

        // An empty database: nothing is created by reading it.
        var empty = await station.Console.LoadFactoriesAsync(None);
        var afterReading = await backend.CountsAsync();
        await ConfigureAsync(station);
        var duplicateFactory = await station.Editor.CreateFactoryAsync("F1", "Again", None);
        var invalidFactory = await station.Editor.CreateFactoryAsync(" ", "Blank code", None);
        var duplicateBatch = await station.Editor.CreateBatchAsync("B1", None);
        var refusedLimit = await station.Editor.SaveLimitsAsync(ProductId(station, "P-50-12"), "50", "0", None);
        var notLocked = await station.Console.StartAsync(None);

        await StartAsync(station, "P-50-12", "B1");
        var pass = await ScanAsync(station, "SYN-CON-1", 50m, 12);
        var low = await ScanAsync(station, "SYN-CON-2", 49.99m, 12);
        var wouldPassStrictCount = await ScanAsync(station, "SYN-CON-3", 80m, 8);
        var noRead = await ScanAsync(station, "", 0m, 0);
        // Stop, another Product, Start: the same locked Batch.
        station.Console.Stop();
        await StartAsync(station, "P-80-8", "B1");
        var strictPass = await ScanAsync(station, "SYN-CON-4", 80m, 8);
        var strictLow = await ScanAsync(station, "SYN-CON-5", 79.99m, 8);
        var duplicate = await ScanAsync(station, "SYN-CON-1", 90m, 12);

        var batchJson = (await backend.GetAsync($"api/v1/factories/{station.Console.Factory!.Id}/batches"))[0];
        var members = await station.Api.GetBatchProductsAsync(BatchId(station, "B1"), None);
        var versions = await station.Api.GetProfileVersionsAsync(ProductId(station, "P-50-12"), None);
        var counts = await backend.CountsAsync();
        await station.Warnings.RefreshAsync(None);

        Assert.Contains("No Factory exists", empty.Message);
        Assert.Equal(0, afterReading["factories"]);
        Assert.Equal("F1", station.Console.Factory.Code);
        Assert.False(duplicateFactory.Ok);
        Assert.Contains("already exists", duplicateFactory.Message);
        Assert.False(invalidFactory.Ok);
        Assert.Contains("body.code", invalidFactory.Message);
        Assert.False(duplicateBatch.Ok);
        Assert.False(refusedLimit.Ok);
        Assert.Contains("expected_camera_count", refusedLimit.Message);
        Assert.Contains("select a Product", notLocked.Message);

        // Decided by the backend with the limits of the Product selected on the Console.
        Assert.Equal(
            (ScanStatus.Pass, ScanStatus.Red, ScanStatus.Red, ScanStatus.NoRead),
            (pass.Outcome.Status, low.Outcome.Status, wouldPassStrictCount.Outcome.Status, noRead.Outcome.Status));
        Assert.Equal([RedReason.LowScore], low.Outcome.Response!.Reasons);
        Assert.Equal([RedReason.CountTooShort], wouldPassStrictCount.Outcome.Response!.Reasons);
        Assert.Equal((ScanStatus.Pass, ScanStatus.Red), (strictPass.Outcome.Status, strictLow.Outcome.Status));
        Assert.Equal((80m, 8), (strictPass.Outcome.Response!.MinCameraScore, strictPass.Outcome.Response.ExpectedCameraCount));
        // Global uniqueness is unchanged: first seen under the other Product.
        Assert.Equal([RedReason.Duplicate], duplicate.Outcome.Response!.Reasons);
        // Every scan was stored under the locked Batch and the Product of its session.
        var batch1 = BatchId(station, "B1");
        Assert.All(
            new[] { pass, low, wouldPassStrictCount, noRead, strictPass, strictLow, duplicate },
            result => Assert.Equal(batch1, result.Outcome.Response!.BatchId));
        Assert.Equal(ProductId(station, "P-50-12"), pass.Outcome.Response!.ProductId);
        Assert.Equal(ProductId(station, "P-80-8"), duplicate.Outcome.Response.ProductId);
        // Four RED events and a NO_READ: five Reject Requests, five FakePLC calls, all recorded.
        Assert.Equal(5, station.Plc.InvocationCount);
        Assert.All(
            new[] { low, wouldPassStrictCount, strictLow, duplicate },
            result => Assert.Equal(DispatchStatus.Dispatched, result.Outcome.Dispatch.Status));
        Assert.Equal((2, new ConsoleCounters(1, 2, 0, 0, 0)), (station.Console.Session, station.Console.Counters));
        Assert.Null(pass.LimitsNotice);

        // Two Products share the Batch; the Batch has no lock and no status anywhere.
        Assert.Equal(["P-50-12", "P-80-8"], members.Value!.Items.Select(product => product.Code));
        Assert.Equal(
            ["code", "created_at", "factory_id", "id"],
            batchJson.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal([1], versions.Value!.Items.Select(version => version.VersionNumber));
        Assert.Equal((1, 2, 2, 2), (counts["factories"], counts["products"], counts["batches"], counts["batch_products"]));
        Assert.Equal((7, 7, 7, 5), (counts["event_receipts"], counts["scan_decisions"], counts["scan_history"], counts["reject_requests"]));
        Assert.Equal(0, station.Warnings.TotalCount);
    }

    [PostgresFact]
    public async Task Red_scan_in_flight_at_stop_is_dispatched_once_and_keeps_its_context()
    {
        var gate = new GatingHandler();
        var station = Station(gate);
        await ConfigureAsync(station);
        await StartAsync(station, "P-50-12", "B1");
        gate.Hold = new TaskCompletionSource();

        var scan = station.Console.Emit("SYN-INFLIGHT", 10m, 12)!;
        var processing = station.Console.ProcessAsync(scan, None);
        await gate.Reached.Task;
        station.Console.Stop();
        await station.Console.SelectProductAsync(ProductId(station, "P-80-8"), None);
        var callsBeforeTheAnswer = station.Plc.InvocationCount;
        gate.Hold.SetResult();
        var result = await processing;
        var request = await backend.GetAsync($"{Fake}/reject-requests/{scan.Observation.SourceEventId}");
        var counts = await backend.CountsAsync();

        Assert.Equal(0, callsBeforeTheAnswer);
        // Its own Product, although another one is selected now; one event, one request, one call.
        Assert.Equal(ProductId(station, "P-50-12"), result.Outcome.Response!.ProductId);
        Assert.Equal(50m, result.Outcome.Response.MinCameraScore);
        Assert.Equal([RedReason.LowScore], result.Outcome.Response.Reasons);
        Assert.Equal(DispatchStatus.Dispatched, result.Outcome.Dispatch.Status);
        Assert.Equal(scan.Observation.SourceEventId, Assert.Single(station.Plc.Calls).SourceEventId);
        Assert.Equal("DISPATCHED", request.GetProperty("state").GetString());
        Assert.Equal((1, 1), (counts["event_receipts"], counts["reject_requests"]));
        Assert.False(station.Console.IsRunning);
        Assert.True(station.Console.IsBatchLocked);
    }

    [PostgresFact]
    public async Task Lost_answer_replay_and_once_only_dispatch_are_unchanged_under_the_console()
    {
        var losing = new LosingHandler(
            request => request.RequestUri!.AbsolutePath.EndsWith("/scan-events", StringComparison.Ordinal), losses: 1);
        var station = Station(losing);
        await ConfigureAsync(station);
        await StartAsync(station, "P-50-12", "B1");

        var red = await ScanAsync(station, "SYN-LOST", 10m, 12);
        var replayed = await station.Processor.ProcessAsync(red.Scan.Observation, None);
        var request = await backend.GetAsync($"{Fake}/reject-requests/{red.Scan.Observation.SourceEventId}");

        Assert.Equal(1, losing.Lost);
        Assert.Equal((ScanStatus.Red, 2, true), (red.Outcome.Status, red.Outcome.Attempts, red.Outcome.Response!.Replayed));
        Assert.Equal(DispatchStatus.Dispatched, red.Outcome.Dispatch.Status);
        Assert.Equal(DispatchStatus.NotDispatchedReplay, replayed.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal("DISPATCHED", request.GetProperty("state").GetString());
    }

    [PostgresFact]
    public async Task Limits_saved_elsewhere_are_applied_by_the_backend_and_reported_by_the_console()
    {
        var station = Station();
        await ConfigureAsync(station);
        await StartAsync(station, "P-50-12", "B1");
        var before = await ScanAsync(station, "SYN-LIM-1", 60m, 12);

        // Another client saves new limits while this Console is running.
        var other = Station();
        await other.Console.LoadFactoriesAsync(None);
        var saved = await other.Editor.SaveLimitsAsync(ProductId(station, "P-50-12"), "70", "12", None);
        var after = await ScanAsync(station, "SYN-LIM-2", 60m, 12);
        var replay = await station.Processor.ProcessAsync(before.Scan.Observation, None);

        Assert.True(saved.Ok);
        Assert.Equal(ScanStatus.Pass, before.Outcome.Status);
        // The backend applied version 2; the Console says so and shows it.
        Assert.Equal((ScanStatus.Red, 70m), (after.Outcome.Status, after.Outcome.Response!.MinCameraScore));
        Assert.Contains("the backend applied Minimum Score 70", after.LimitsNotice);
        Assert.Equal((2, 70m), (station.Console.Profile!.VersionNumber, station.Console.Profile.MinCameraScore));
        // The earlier event keeps the version it was decided with.
        Assert.Equal((ScanStatus.Pass, 50m), (replay.Status, replay.Response!.MinCameraScore));
    }

    [PostgresFact]
    public async Task Restart_restores_nothing_and_a_product_without_limits_cannot_start()
    {
        var first = Station(new FailingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/dispatch-start", StringComparison.Ordinal)));
        await ConfigureAsync(first);
        await first.Editor.CreateProductAsync("P-BARE", "No limits", None);
        await StartAsync(first, "P-50-12", "B1");
        var pending = await ScanAsync(first, "SYN-OLD-RED", 10m, 12);

        var restarted = Station();
        var atStart = (restarted.Console.IsRunning, restarted.Console.IsBatchLocked, restarted.Console.Product, restarted.Console.Batch);
        await restarted.Console.LoadFactoriesAsync(None);
        await restarted.Warnings.RefreshAsync(None);
        var emitted = restarted.Console.Emit("SYN-1", 90m, 12);
        var bare = await restarted.Console.SelectProductAsync(ProductId(restarted, "P-BARE"), None);
        restarted.Console.SelectBatch(BatchId(restarted, "B2"));
        restarted.Console.LockBatch();
        var started = await restarted.Console.StartAsync(None);
        var state = (await backend.GetAsync($"{Fake}/reject-requests/{pending.Scan.Observation.SourceEventId}")).GetProperty("state").GetString();

        Assert.Equal(DispatchStatus.StartUnconfirmed, pending.Outcome.Dispatch.Status);
        Assert.Equal((false, false, null, null), atStart);
        Assert.Equal("F1", restarted.Console.Factory!.Code);
        Assert.Null(emitted);
        Assert.Equal(1, restarted.Warnings.TotalCount);
        Assert.Equal((0, "PENDING"), (restarted.Plc.InvocationCount, state));
        Assert.False(bare.Ok);
        Assert.Equal(ProfileState.NotConfigured, restarted.Console.ProfileState);
        Assert.False(started.Ok);
        Assert.Contains("no Barcode Profile", started.Message);
        Assert.False(restarted.Console.IsRunning);
    }

    /// <summary>Holds the answer to a scan until released; everything else passes straight through.</summary>
    private sealed class GatingHandler : DelegatingHandler
    {
        public GatingHandler()
            : base(new SocketsHttpHandler())
        {
        }

        public TaskCompletionSource? Hold { get; set; }

        public TaskCompletionSource Reached { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (Hold is { } hold && request.RequestUri!.AbsolutePath.EndsWith("/scan-events", StringComparison.Ordinal))
            {
                // The backend has committed; the client has not seen the answer yet.
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                Reached.TrySetResult();
                await hold.Task;
            }

            return response;
        }
    }

    /// <summary>Never lets the matching requests reach the backend.</summary>
    private sealed class FailingHandler(Func<HttpRequestMessage, bool> matches) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            matches(request)
                ? throw new HttpRequestException("synthetic: request not delivered")
                : base.SendAsync(request, cancellationToken);
    }
}
