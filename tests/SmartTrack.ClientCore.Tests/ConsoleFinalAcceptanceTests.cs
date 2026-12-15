using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using Xunit.Abstractions;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Final Fake acceptance of Phase 1.1F against the real backend in another
/// process and real PostgreSQL: the whole operator workflow through the client,
/// and a profile save that is still under way when production starts.
///
/// The race tests establish what happens; they pin the properties that must hold
/// in every order (the backend decides, and what it applied is what ends up on
/// display) and write the intermediate display to the test output.
/// </summary>
[Collection(BackendCollection.Name)]
public class ConsoleFinalAcceptanceTests(BackendProcess backend, ITestOutputHelper output) : IAsyncLifetime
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

    private FakeStation Station(HttpMessageHandler? handler = null, string? stateDirectory = null) =>
        FakeStation.Over(handler ?? new SocketsHttpHandler(), baseAddress: backend.BaseAddress, stateDirectory: stateDirectory);

    private static Guid ProductId(FakeStation station, string code) =>
        station.Console.Products.Single(product => product.Code == code).Id;

    private static Guid BatchId(FakeStation station, string code) =>
        station.Console.Batches.Single(batch => batch.Code == code).Id;

    private static async Task<ConsoleScanResult> ScanAsync(FakeStation station, string barcode, decimal score, int count)
    {
        var scan = station.Console.Emit(barcode, score, count);
        Assert.NotNull(scan);
        return await station.Console.ProcessAsync(scan, None);
    }

    /// <summary>Product A with limits 50/12, selected with Batch X, and the Batch locked. Not started.</summary>
    private static async Task<Guid> ReadyAsync(FakeStation station)
    {
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None)).Ok);
        Assert.True((await station.Editor.CreateProductAsync("A", "Synthetic product A", None)).Ok);
        var product = ProductId(station, "A");
        Assert.True((await station.Editor.SaveLimitsAsync(product, "50", "12", None)).Ok);
        Assert.True((await station.Editor.CreateBatchAsync("X", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(BatchId(station, "X")).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        return product;
    }

    private static bool IsProfileSave(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post
        && request.RequestUri!.AbsolutePath.EndsWith("/barcode-profile-versions", StringComparison.Ordinal);

    [PostgresFact]
    public async Task Seventeen_step_operator_workflow_through_the_client()
    {
        var station = Station();

        // 1-2. Open on an empty database: an empty Factory state, nothing created.
        var empty = await station.Console.LoadFactoriesAsync(None);
        // 3-6. Factory, Products with their Barcode Profiles, Batches.
        await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None);
        await station.Editor.CreateProductAsync("A", "Synthetic product A", None);
        await station.Editor.CreateProductAsync("B", "Synthetic product B", None);
        await station.Editor.SaveLimitsAsync(ProductId(station, "A"), "50", "12", None);
        await station.Editor.SaveLimitsAsync(ProductId(station, "B"), "80", "8", None);
        await station.Editor.CreateBatchAsync("X", None);
        await station.Editor.CreateBatchAsync("Y", None);
        var (productA, productB, batchX, batchY) =
            (ProductId(station, "A"), ProductId(station, "B"), BatchId(station, "X"), BatchId(station, "Y"));
        // 7. Select. Start is refused before the manual lock, and does not lock.
        await station.Console.SelectProductAsync(productA, None);
        station.Console.SelectBatch(batchX);
        var beforeLock = await station.Console.StartAsync(None);
        var lockedByStart = station.Console.IsBatchLocked;
        // 8-10. Lock, Start, scan.
        station.Console.LockBatch();
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var pass = await ScanAsync(station, "SYN-W-1", 50m, 12);
        var low = await ScanAsync(station, "SYN-W-2", 49.99m, 12);
        var shortCount = await ScanAsync(station, "SYN-W-3", 90m, 11);
        var noRead = await ScanAsync(station, "", 0m, 0);
        var unlockWhileRunning = station.Console.UnlockBatch(confirmed: true);
        // 11-13. Stop, change the Product, start again under the same locked Batch.
        station.Console.Stop();
        var lockedAfterStop = station.Console.IsBatchLocked;
        await station.Console.SelectProductAsync(productB, None);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var underB = await ScanAsync(station, "SYN-W-4", 80m, 8);
        var duplicate = await ScanAsync(station, "SYN-W-1", 90m, 8);
        var everything = await ScanAsync(station, "SYN-W-1", 1m, 1);
        // 14-16. Stop, unlock with confirmation, another Batch, lock, start.
        station.Console.Stop();
        var declined = station.Console.UnlockBatch(confirmed: false);
        var lockedAfterDecline = station.Console.IsBatchLocked;
        var changeWhileLocked = station.Console.SelectBatch(batchY);
        var accepted = station.Console.UnlockBatch(confirmed: true);
        Assert.True(station.Console.SelectBatch(batchY).Ok);
        var notRelocked = await station.Console.StartAsync(None);
        station.Console.LockBatch();
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var underY = await ScanAsync(station, "SYN-W-5", 80m, 8);
        // History OFF: unchanged behaviour under the Console.
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });
        var historyOff = await ScanAsync(station, "SYN-W-5", 80m, 8);
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = true });
        var replay = await station.Processor.ProcessAsync(pass.Scan.Observation, None);
        var stored = new List<(Guid Product, Guid? Batch)>();
        foreach (var result in new[] { pass, low, shortCount, noRead, underB, duplicate, everything, underY, historyOff })
        {
            var record = await backend.GetAsync($"{Fake}/scan-events/{result.Scan.Observation.SourceEventId}");
            stored.Add((record.GetProperty("product_id").GetGuid(), record.GetProperty("batch_id").GetGuid()));
        }

        var membersX = await station.Api.GetBatchProductsAsync(batchX, None);
        var membersY = await station.Api.GetBatchProductsAsync(batchY, None);
        var counts = await backend.CountsAsync();
        var plcCalls = station.Plc.InvocationCount;
        // 17. Restart: a new client. Nothing resumes, nothing is dispatched.
        var restarted = Station();
        await restarted.Console.LoadFactoriesAsync(None);
        await restarted.Warnings.RefreshAsync(None);

        Assert.Contains("No Factory exists", empty.Message);
        Assert.False(beforeLock.Ok);
        Assert.False(lockedByStart);
        Assert.Equal(
            (ScanStatus.Pass, ScanStatus.Red, ScanStatus.Red, ScanStatus.NoRead),
            (pass.Outcome.Status, low.Outcome.Status, shortCount.Outcome.Status, noRead.Outcome.Status));
        Assert.Equal([RedReason.LowScore], low.Outcome.Response!.Reasons);
        Assert.Equal([RedReason.CountTooShort], shortCount.Outcome.Response!.Reasons);
        Assert.False(unlockWhileRunning.Ok);
        Assert.True(lockedAfterStop);
        Assert.Equal(ScanStatus.Pass, underB.Outcome.Status);
        Assert.Equal([RedReason.Duplicate], duplicate.Outcome.Response!.Reasons);
        Assert.Equal(
            [RedReason.Duplicate, RedReason.LowScore, RedReason.CountTooShort], everything.Outcome.Response!.Reasons);
        Assert.False(declined.Ok);
        Assert.True(lockedAfterDecline);
        Assert.False(changeWhileLocked.Ok);
        Assert.True(accepted.Ok);
        // After an unlock the Batch must be locked by hand again before Start.
        Assert.Contains("Lock Batch first", notRelocked.Message);
        Assert.Equal(ScanStatus.Pass, underY.Outcome.Status);
        Assert.Equal([RedReason.Duplicate], historyOff.Outcome.Response!.Reasons);
        Assert.False(historyOff.Outcome.Response.HistoryRecorded);
        // Each event is stored with the Product and the Batch of its own session.
        Assert.Equal(
            [
                (productA, batchX), (productA, batchX), (productA, batchX), (productA, batchX),
                (productB, batchX), (productB, batchX), (productB, batchX), (productB, batchY), (productB, batchY),
            ],
            stored);
        Assert.Equal(["A", "B"], membersX.Value!.Items.Select(product => product.Code));
        Assert.Equal(["B"], membersY.Value!.Items.Select(product => product.Code));
        // The earlier event keeps its decision and its profile version.
        Assert.Equal((ScanStatus.Pass, true), (replay.Status, replay.Response!.Replayed));
        Assert.Equal(pass.Outcome.Response!.ProfileVersionId, replay.Response.ProfileVersionId);
        // Five RED events and a NO_READ: six Reject Requests, six FakePLC calls, one each.
        Assert.Equal(6, plcCalls);
        Assert.Equal(6, station.Plc.Calls.Select(call => call.SourceEventId).Distinct().Count());
        Assert.Equal((9, 9, 8, 6, 5), (counts["event_receipts"], counts["scan_decisions"], counts["scan_history"], counts["reject_requests"], counts["global_barcodes"]));
        Assert.Equal(3, counts["batch_products"]);
        // The restarted client has no context, no lock, no session and made no call.
        Assert.False(restarted.Console.IsRunning || restarted.Console.IsBatchLocked);
        Assert.Null(restarted.Console.Product);
        Assert.Null(restarted.Console.Batch);
        Assert.Equal((0, 0), (restarted.Console.Session, restarted.Plc.InvocationCount));
        Assert.Equal(0, restarted.Warnings.TotalCount);
    }

    [PostgresFact]
    public async Task Start_waits_for_a_profile_save_that_has_not_reached_the_backend()
    {
        var holding = new HoldingHandler(IsProfileSave, holdBefore: true, holdAfter: false);
        var station = Station(holding);
        var product = await ReadyAsync(station);
        holding.Arm();

        // Save 70 is under way; its request has not reached the backend.
        var saving = station.Editor.SaveLimitsAsync(product, "70", "12", None);
        await holding.ReachedBefore.Task;
        var blocked = await station.Console.StartAsync(None);
        var blocker = station.Console.StartBlocker;
        holding.ReleaseBefore();
        var saved = await saving;
        var started = await station.Console.StartAsync(None);
        var displayed = station.Console.Profile!;
        var scan = await ScanAsync(station, "SYN-RACE-1", 60m, 12);
        output.WriteLine($"blocked: {blocked.Message}; save: {saved.Message}; displayed v{displayed.VersionNumber}; scan {scan.Outcome.Status}");

        // Production does not start on limits that are about to change.
        Assert.False(blocked.Ok);
        Assert.Contains("Profile save in progress", blocked.Message);
        Assert.Equal("Profile save in progress. Wait for confirmation before starting.", blocker);
        Assert.True(saved.Ok);
        Assert.True(started.Ok, started.Message);
        // After the save the display is the backend's version 2, and the scan is decided under it.
        Assert.Equal((2, 70m), (displayed.VersionNumber, displayed.MinCameraScore));
        Assert.Equal((ScanStatus.Red, 70m), (scan.Outcome.Status, scan.Outcome.Response!.MinCameraScore));
        Assert.Equal([RedReason.LowScore], scan.Outcome.Response.Reasons);
        Assert.Null(scan.LimitsNotice);
    }

    [PostgresFact]
    public async Task Start_waits_for_a_profile_save_that_is_stored_but_not_yet_answered()
    {
        var holding = new HoldingHandler(IsProfileSave, holdBefore: false, holdAfter: true);
        var station = Station(holding);
        var product = await ReadyAsync(station);
        holding.Arm();

        // The backend has version 2 (70); this client has not been told yet.
        var saving = station.Editor.SaveLimitsAsync(product, "70", "12", None);
        await holding.ReachedAfter.Task;
        var displayedWhileWaiting = station.Console.Profile!;
        var blocked = await station.Console.StartAsync(None);
        holding.ReleaseAfter();
        var saved = await saving;
        var started = await station.Console.StartAsync(None);
        var scan = await ScanAsync(station, "SYN-RACE-2", 60m, 12);

        Assert.Equal(1, displayedWhileWaiting.VersionNumber);
        Assert.False(blocked.Ok);
        Assert.False(station.Console.IsRunning && !started.Ok);
        Assert.True(saved.Ok);
        Assert.Contains("version 2", saved.Message);
        Assert.True(started.Ok, started.Message);
        Assert.Equal((2, 70m), (station.Console.Profile!.VersionNumber, station.Console.Profile.MinCameraScore));
        Assert.Equal((ScanStatus.Red, 70m), (scan.Outcome.Status, scan.Outcome.Response!.MinCameraScore));
        Assert.Null(scan.LimitsNotice);
    }

    [PostgresFact]
    public async Task Lost_answer_to_a_stored_profile_save_stays_unknown_and_blocks_start_across_a_restart()
    {
        var losing = new LosingHandler(IsProfileSave, losses: 1);
        var station = Station(losing);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None);
        await station.Editor.CreateProductAsync("A", "Synthetic product A", None);
        await station.Editor.CreateProductAsync("B", "Synthetic product B", None);
        var (productA, productB) = (ProductId(station, "A"), ProductId(station, "B"));
        // The save of A's limits is stored by the real backend; its answer is lost.
        var saved = await station.Editor.SaveLimitsAsync(productA, "50", "12", None);
        Assert.True((await station.Editor.SaveLimitsAsync(productB, "80", "8", None)).Ok);
        await station.Editor.CreateBatchAsync("X", None);
        await station.Console.SelectProductAsync(productA, None);
        station.Console.SelectBatch(BatchId(station, "X"));
        station.Console.LockBatch();

        var blocked = await station.Console.StartAsync(None);
        var again = await station.Editor.SaveLimitsAsync(productA, "50", "12", None);
        var check = await station.Editor.ReadBackendProfileAsync(productA, None);
        var afterCheck = await station.Console.StartAsync(None);
        // The application is started again: the first client ends, then new objects over the same state folder.
        station.Exit();
        var restarted = Station(stateDirectory: station.StateDirectory);
        var cold = (restarted.Console.IsRunning, restarted.Console.IsBatchLocked);
        await restarted.Console.LoadFactoriesAsync(None);
        await restarted.Console.SelectProductAsync(productA, None);
        restarted.Console.SelectBatch(BatchId(restarted, "X"));
        restarted.Console.LockBatch();
        var blockedAfterRestart = await restarted.Console.StartAsync(None);
        var saveAfterRestart = await restarted.Editor.SaveLimitsAsync(productA, "60", "12", None);
        await restarted.Console.SelectProductAsync(productB, None);
        var otherProduct = await restarted.Console.StartAsync(None);
        var scan = await ScanAsync(restarted, "SYN-GUARD-1", 80m, 8);
        var versions = (await backend.CountsAsync())["barcode_profile_versions"];
        output.WriteLine($"save: {saved.Message}\ncheck: {check.Message}\nafter restart: {blockedAfterRestart.Message}");

        Assert.Equal(1, losing.Lost);
        Assert.False(saved.Ok);
        Assert.Contains("NOT KNOWN whether the limits", saved.Message);
        Assert.False(blocked.Ok);
        // Not sent again by the client, and a second save by the operator is refused.
        Assert.False(again.Ok);
        // The backend does hold version 1 with exactly these limits. The client still
        // does not claim the save: it cannot tell it from another client's identical one.
        Assert.False(check.Ok);
        Assert.Contains("INFORMATION ONLY", check.Message);
        Assert.Contains("version 1 (Minimum Score 50, Expected Count 12)", check.Message);
        Assert.Contains("The outcome stays UNKNOWN", check.Message);
        Assert.False(afterCheck.Ok);
        // After the restart: no session, no lock, and the Product is still blocked.
        Assert.Equal((false, false), cold);
        Assert.True(restarted.SaveGuard.For(productA) is { State: ProfileSaveState.Unknown });
        Assert.False(blockedAfterRestart.Ok);
        Assert.Contains("is unknown and cannot be established from this client", blockedAfterRestart.Message);
        Assert.False(saveAfterRestart.Ok);
        // Another Product of the same Factory is not affected.
        Assert.True(otherProduct.Ok, otherProduct.Message);
        Assert.Equal(ScanStatus.Pass, scan.Outcome.Status);
        // One version for A (the lost one) and one for B: nothing was sent twice.
        Assert.Equal(2, versions);
    }

    [PostgresFact]
    public async Task Undelivered_profile_save_is_not_resolved_by_another_clients_identical_save()
    {
        var failing = new UndeliveredHandler(IsProfileSave);
        var station = Station(failing);
        var product = await ReadyAsync(station);
        failing.Arm();

        // This client's save of 70/12 never reaches the backend.
        var saved = await station.Editor.SaveLimitsAsync(product, "70", "12", None);
        var before = await station.Editor.ReadBackendProfileAsync(product, None);
        // Another client saves exactly 70/12: the real backend now has version 2 with those limits.
        var other = Station();
        await other.Console.LoadFactoriesAsync(None);
        Assert.True((await other.Editor.SaveLimitsAsync(product, "70", "12", None)).Ok);
        var after = await station.Editor.ReadBackendProfileAsync(product, None);
        var started = await station.Console.StartAsync(None);
        station.Exit();
        var restarted = Station(stateDirectory: station.StateDirectory);
        await restarted.Console.LoadFactoriesAsync(None);
        await restarted.Console.SelectProductAsync(product, None);
        restarted.Console.SelectBatch(BatchId(restarted, "X"));
        restarted.Console.LockBatch();
        var startedAfterRestart = await restarted.Console.StartAsync(None);
        // The other client, which has no unsettled save, is not blocked.
        await other.Console.SelectProductAsync(product, None);
        other.Console.SelectBatch(BatchId(other, "X"));
        other.Console.LockBatch();
        var otherClient = await other.Console.StartAsync(None);

        Assert.False(saved.Ok);
        Assert.False(before.Ok);
        Assert.Contains("version 1 (Minimum Score 50, Expected Count 12)", before.Message);
        // Matching limits in a newer version are not proof that this client's save was stored.
        Assert.False(after.Ok);
        Assert.Contains("version 2 (Minimum Score 70, Expected Count 12)", after.Message);
        Assert.Contains("does not show whether that save was stored", after.Message);
        Assert.True(station.SaveGuard.For(product) is { State: ProfileSaveState.Unknown });
        Assert.False(started.Ok);
        Assert.False(startedAfterRestart.Ok);
        Assert.True(otherClient.Ok, otherClient.Message);
        Assert.Equal(2, (await backend.CountsAsync())["barcode_profile_versions"]);
    }

    [PostgresFact]
    public async Task Late_answer_to_starts_own_profile_read_does_not_replace_the_newer_version()
    {
        // Start's read of the limits is answered with version 1, and that answer is
        // delayed until after this window already displayed version 2.
        var holding = new HoldingHandler(
            request => request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath.EndsWith("/barcode-profile", StringComparison.Ordinal),
            holdBefore: false, holdAfter: true);
        var station = Station(holding);
        var product = await ReadyAsync(station);
        holding.Arm();

        var starting = station.Console.StartAsync(None);
        await holding.ReachedAfter.Task;
        var other = Station();
        await other.Console.LoadFactoriesAsync(None);
        Assert.True((await other.Editor.SaveLimitsAsync(product, "70", "12", None)).Ok);
        await station.Console.RefreshProfileAsync(None);
        var displayedBeforeTheLateAnswer = station.Console.Profile!;
        holding.ReleaseAfter();
        var started = await starting;
        var displayedAfterStart = station.Console.Profile!;
        var scan = await ScanAsync(station, "SYN-RACE-5", 60m, 12);

        Assert.True(started.Ok);
        Assert.Equal(2, displayedBeforeTheLateAnswer.VersionNumber);
        // The late version 1 answer did not move the display back.
        Assert.Equal((2, 70m), (displayedAfterStart.VersionNumber, displayedAfterStart.MinCameraScore));
        Assert.Equal((ScanStatus.Red, 70m), (scan.Outcome.Status, scan.Outcome.Response!.MinCameraScore));
        // Display and applied limits agreed, so there was nothing to report.
        Assert.Null(scan.LimitsNotice);
    }

    [PostgresFact]
    public async Task Lost_answers_to_configuration_writes_are_not_repeated_and_create_nothing_twice()
    {
        var losing = new LosingHandler(
            request => request.Method == HttpMethod.Post && !request.RequestUri!.AbsolutePath.Contains("/internal/", StringComparison.Ordinal),
            losses: 4);
        var station = Station(losing);
        await station.Console.LoadFactoriesAsync(None);

        // Each write reaches the backend and commits; its answer is lost.
        var factory = await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None);
        await station.Console.LoadFactoriesAsync(None);
        var product = await station.Editor.CreateProductAsync("A", "Synthetic product A", None);
        await station.Console.ReloadListsAsync(None);
        var limits = await station.Editor.SaveLimitsAsync(ProductId(station, "A"), "50", "12", None);
        var unsettled = station.SaveGuard.For(ProductId(station, "A"));
        var batch = await station.Editor.CreateBatchAsync("X", None);
        await station.Console.ReloadListsAsync(None);
        var versions = await station.Api.GetProfileVersionsAsync(ProductId(station, "A"), None);
        var counts = await backend.CountsAsync();
        // The operator tries the Factory again after reloading: now a clear refusal, still one Factory.
        var again = await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None);

        Assert.Equal(4, losing.Lost);
        Assert.All(new[] { factory, product, limits, batch }, result =>
        {
            Assert.False(result.Ok);
            Assert.Contains("NOT KNOWN whether", result.Message);
            Assert.Contains("it was not sent a second time", result.Message);
        });
        Assert.True(unsettled is { State: ProfileSaveState.Unknown });
        // Sent once each: one record each, and exactly one profile version.
        Assert.Equal((1, 1, 1, 1), (counts["factories"], counts["products"], counts["batches"], counts["barcode_profile_versions"]));
        Assert.Equal([1], versions.Value!.Items.Select(version => version.VersionNumber));
        // Reloading shows what exists; the single Factory is selected by the reload.
        Assert.Equal("F1", station.Console.Factory!.Code);
        Assert.Equal(["A"], station.Console.Products.Select(p => p.Code));
        Assert.Equal(["X"], station.Console.Batches.Select(b => b.Code));
        Assert.False(again.Ok);
        Assert.Contains("already exists", again.Message);
        Assert.Equal(1, (await backend.CountsAsync())["factories"]);
    }

    /// <summary>The first matching request after <see cref="Arm"/> never reaches the backend.</summary>
    private sealed class UndeliveredHandler(Func<HttpRequestMessage, bool> matches) : DelegatingHandler(new SocketsHttpHandler())
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            matches(request) && Interlocked.Exchange(ref _armed, 0) == 1
                ? throw new HttpRequestException("synthetic: request not delivered")
                : base.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Holds the first matching request before it is sent, after the backend
    /// answered it, or both. Everything else passes straight through.
    /// </summary>
    private sealed class HoldingHandler(Func<HttpRequestMessage, bool> matches, bool holdBefore, bool holdAfter)
        : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly TaskCompletionSource _before = new();
        private readonly TaskCompletionSource _after = new();
        private int _armed;

        public TaskCompletionSource ReachedBefore { get; } = new();

        public TaskCompletionSource ReachedAfter { get; } = new();

        /// <summary>The next matching request is the one that is held.</summary>
        public void Arm() => Volatile.Write(ref _armed, 1);

        public void ReleaseBefore() => _before.TrySetResult();

        public void ReleaseAfter() => _after.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!matches(request) || Interlocked.Exchange(ref _armed, 0) == 0)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            if (holdBefore)
            {
                ReachedBefore.TrySetResult();
                await _before.Task;
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (holdAfter)
            {
                // The backend has done its work; the client has not seen the answer yet.
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                ReachedAfter.TrySetResult();
                await _after.Task;
            }

            return response;
        }
    }
}
