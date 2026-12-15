using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The operator Console's state and the configuration editor (Phase 1.1F, Gate B):
/// Factory selection, the manual Batch lock, Start and Stop, the context a scan
/// keeps, restart, and answers that arrive too late to matter.
/// </summary>
public class ProductionConsoleTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>One Factory with two Products (50/12 and 80/8) and two Batches.</summary>
    private sealed class World
    {
        public ConsoleBackend Backend { get; } = new();
        public Guid Factory { get; }
        public Guid Wide { get; }
        public Guid Strict { get; }
        public Guid Batch1 { get; }
        public Guid Batch2 { get; }

        public World()
        {
            Factory = Backend.AddFactory("F1");
            Wide = Backend.AddProduct(Factory, "P-50-12");
            Strict = Backend.AddProduct(Factory, "P-80-8", "80", 8);
            Batch1 = Backend.AddBatch(Factory, "B1");
            Batch2 = Backend.AddBatch(Factory, "B2");
        }

        public FakeStation Station() => FakeStation.Over(Backend);

        /// <summary>Loaded and selected: Product P-50-12 and Batch B1. Not locked, not started.</summary>
        public async Task<FakeStation> SelectedAsync()
        {
            var station = Station();
            Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
            Assert.True((await station.Console.SelectProductAsync(Wide, None)).Ok);
            Assert.True(station.Console.SelectBatch(Batch1).Ok);
            return station;
        }

        public async Task<FakeStation> RunningAsync()
        {
            var station = await SelectedAsync();
            Assert.True(station.Console.LockBatch().Ok);
            Assert.True((await station.Console.StartAsync(None)).Ok);
            return station;
        }
    }

    private static async Task<ConsoleScanResult> ScanAsync(FakeStation station, string barcode)
    {
        var scan = station.Console.Emit(barcode, 90m, 12);
        Assert.NotNull(scan);
        return await station.Console.ProcessAsync(scan, None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carton_digits_do_not_leak_after_changing_batch_or_factory(bool changeFactory)
    {
        var world = new World();
        var otherFactory = world.Backend.AddFactory("OTHER");
        var otherProduct = world.Backend.AddProduct(otherFactory, "113322");
        var otherBatch = world.Backend.AddBatch(otherFactory, "OTHER-BATCH");
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        await station.Console.SelectFactoryAsync(world.Factory, None);
        await station.Console.SelectProductAsync(world.Wide, None);
        Assert.True(station.Console.SelectBatch(world.Batch1).Ok);
        Assert.True(station.Console.SetCarton(world.Batch1, "0123456").Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        Assert.Equal("0123456", station.Console.Emit("CARTON-OLD", 90m, 12)!.Observation.CartonExtra);
        station.Console.Stop();
        Assert.True(station.Console.UnlockBatch(confirmed: true).Ok);

        if (changeFactory)
        {
            Assert.True((await station.Console.SelectFactoryAsync(otherFactory, None)).Ok);
            Assert.True((await station.Console.SelectProductAsync(otherProduct, None)).Ok);
            Assert.True(station.Console.SelectBatch(otherBatch).Ok);
        }
        else
        {
            Assert.True(station.Console.SelectBatch(world.Batch2).Ok);
        }
        Assert.Null(station.Console.CartonExtra);
        Assert.False(station.Console.SetCarton(world.Batch1, "7654321").Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        Assert.Null(station.Console.Emit("CARTON-NEW", 90m, 12)!.Observation.CartonExtra);
    }

    [Fact]
    public async Task Clearing_batch_during_carton_selection_clears_digits_and_prevents_start()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        Assert.True(station.Console.SetCarton(world.Batch1, "0123456").Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True(station.Console.UnlockBatch(confirmed: true).Ok);
        Assert.True(station.Console.SelectBatch(null).Ok);
        Assert.Null(station.Console.CartonExtra);
        Assert.False((await station.Console.StartAsync(None)).Ok);
        Assert.False(station.Console.IsRunning);
    }

    // --- Factory (G2, U8) ---------------------------------------------------------

    [Fact]
    public async Task Empty_factory_list_is_an_empty_state_and_create_factory_creates_and_selects_one()
    {
        var backend = new ConsoleBackend();
        var station = FakeStation.Over(backend);

        var loaded = await station.Console.LoadFactoriesAsync(None);
        var nothingCreatedYet = backend.Writes.Count;
        var created = await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None);

        Assert.True(loaded.Ok);
        Assert.Contains("No Factory exists", loaded.Message);
        // Reading the list created nothing: no default Factory.
        Assert.Equal(0, nothingCreatedYet);
        Assert.True(created.Ok, created.Message);
        Assert.Equal("F1", station.Console.Factory?.Code);
        Assert.Equal("F1", Assert.Single(station.Console.Factories).Code);
        Assert.Single(backend.To(HttpMethod.Post, "/factories"));
    }

    [Fact]
    public async Task Refused_or_unconfirmed_factory_creation_is_reported_and_selects_nothing()
    {
        var backend = new ConsoleBackend();
        backend.AddFactory("F1");
        backend.AddFactory("F2");
        var station = FakeStation.Over(backend);
        await station.Console.LoadFactoriesAsync(None);

        var duplicate = await station.Editor.CreateFactoryAsync("F1", "Again", None);
        var invalid = await station.Editor.CreateFactoryAsync("", "No code", None);
        backend.Before = request => request.Is(HttpMethod.Post, "/factories")
            ? throw new HttpRequestException("synthetic: response lost")
            : Task.CompletedTask;
        var unknown = await station.Editor.CreateFactoryAsync("F3", "Lost", None);

        Assert.False(duplicate.Ok);
        Assert.Contains("was not created", duplicate.Message);
        Assert.Contains("already exists", duplicate.Message);
        Assert.False(invalid.Ok);
        Assert.Contains("body.code: must not be empty", invalid.Message);
        Assert.False(unknown.Ok);
        Assert.Contains("NOT KNOWN", unknown.Message);
        // A creation is sent once; an unknown outcome is not sent again.
        Assert.Single(backend.Requests, request => request.Method == HttpMethod.Post && request.Body.Contains("F3"));
        Assert.Null(station.Console.Factory);
    }

    [Fact]
    public async Task A_single_factory_is_preselected_and_several_require_a_choice()
    {
        var world = new World();
        var single = world.Station();
        await single.Console.LoadFactoriesAsync(None);

        world.Backend.AddFactory("F2");
        var several = world.Station();
        var loaded = await several.Console.LoadFactoriesAsync(None);
        var afterLoad = several.Console.Factory;
        var chosen = await several.Console.SelectFactoryAsync(world.Factory, None);
        var created = await several.Editor.CreateFactoryAsync("F3", "Synthetic factory 3", None);

        Assert.Equal(world.Factory, single.Console.Factory?.Id);
        Assert.Equal(["P-50-12", "P-80-8"], single.Console.Products.Select(product => product.Code));
        Assert.Equal(["B1", "B2"], single.Console.Batches.Select(batch => batch.Code));
        // Nothing is selected for the operator when there is a choice to make.
        Assert.Null(afterLoad);
        Assert.Contains("Select one", loaded.Message);
        Assert.Null(several.Console.Product);
        Assert.True(chosen.Ok);
        // The explicit action "create" selects what it created.
        Assert.True(created.Ok);
        Assert.Equal("F3", several.Console.Factory?.Code);
        Assert.Empty(several.Console.Products);
    }

    [Fact]
    public async Task Factory_cannot_change_while_the_batch_is_locked()
    {
        var world = new World();
        var other = world.Backend.AddFactory("F2");
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        await station.Console.SelectFactoryAsync(world.Factory, None);
        await station.Console.SelectProductAsync(world.Wide, None);
        station.Console.SelectBatch(world.Batch1);
        station.Console.LockBatch();
        var before = world.Backend.Requests.Count;

        var select = await station.Console.SelectFactoryAsync(other, None);
        var reload = await station.Console.LoadFactoriesAsync(None);
        var create = await station.Editor.CreateFactoryAsync("F9", "Synthetic", None);

        Assert.False(station.Console.CanChangeFactory);
        Assert.All(new[] { select, reload, create }, result => Assert.False(result.Ok));
        Assert.Contains("Unlock Batch", select.Message);
        Assert.Equal((world.Factory, world.Batch1), (station.Console.Factory!.Id, station.Console.Batch!.Id));
        Assert.Equal(before, world.Backend.Requests.Count);
    }

    // --- Lock and Start (U1, U2) ----------------------------------------------------

    [Fact]
    public async Task Start_is_refused_without_product_without_batch_and_without_a_manual_lock()
    {
        var world = new World();
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        var before = world.Backend.Requests.Count;

        var noProduct = await station.Console.StartAsync(None);
        var blockerNoProduct = station.Console.StartBlocker;
        await station.Console.SelectProductAsync(world.Wide, None);
        var afterProduct = world.Backend.Requests.Count;
        var noBatch = await station.Console.StartAsync(None);
        var blockerNoBatch = station.Console.StartBlocker;
        station.Console.SelectBatch(world.Batch1);
        var notLocked = await station.Console.StartAsync(None);
        var blockerNotLocked = station.Console.StartBlocker;

        Assert.Contains("select a Product", noProduct.Message);
        Assert.Contains("select a Batch", noBatch.Message);
        Assert.Contains("Lock Batch first", notLocked.Message);
        Assert.Equal(
            ("Select a Product.", "Select a Batch.", "Lock Batch first. Start never locks the Batch."),
            (blockerNoProduct, blockerNoBatch, blockerNotLocked));
        // Start never locks, never runs and asks the backend nothing when a precondition is missing.
        Assert.False(station.Console.IsBatchLocked);
        Assert.False(station.Console.IsRunning);
        Assert.Null(station.Console.Emit("SYN-1", 90m, 12));
        Assert.Equal(before + 1, afterProduct);
        Assert.Equal(afterProduct, world.Backend.Requests.Count);
    }

    [Fact]
    public async Task Lock_and_unlock_are_local_and_send_nothing_to_the_backend()
    {
        var world = new World();
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        var before = world.Backend.Requests.Count;

        var withoutBatch = station.Console.LockBatch();
        station.Console.SelectBatch(world.Batch1);
        var locked = station.Console.LockBatch();
        var again = station.Console.LockBatch();
        var change = station.Console.SelectBatch(world.Batch2);
        var deselect = station.Console.SelectBatch(null);
        var unconfirmed = station.Console.UnlockBatch(confirmed: false);
        var stillLocked = station.Console.IsBatchLocked;
        var unlocked = station.Console.UnlockBatch(confirmed: true);
        var changed = station.Console.SelectBatch(world.Batch2);

        Assert.False(withoutBatch.Ok);
        Assert.True(locked.Ok);
        Assert.False(again.Ok);
        // A locked Batch cannot be changed through the Console.
        Assert.False(change.Ok);
        Assert.False(deselect.Ok);
        Assert.False(unconfirmed.Ok);
        Assert.True(stillLocked);
        Assert.True(unlocked.Ok);
        Assert.True(changed.Ok);
        Assert.Equal(world.Batch2, station.Console.Batch!.Id);
        Assert.Equal(before, world.Backend.Requests.Count);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task Start_verifies_the_context_creates_the_association_and_scans_run_under_the_locked_batch()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        station.Console.LockBatch();
        var before = world.Backend.Requests.Count;

        var started = await station.Console.StartAsync(None);
        var verification = world.Backend.Requests.Skip(before).ToList();
        var pass = await ScanAsync(station, "PASS-1");
        var red = await ScanAsync(station, "SYN-RED-1");
        var noRead = await ScanAsync(station, "");

        Assert.True(started.Ok, started.Message);
        Assert.True(station.Console.IsRunning && station.Console.IsBatchLocked);
        Assert.Equal(1, station.Console.Session);
        // Read, read, read, then the association: nothing else, and no lock request exists.
        Assert.Equal(
            ["GET", "GET", "GET", "PUT"], verification.Select(request => request.Method.Method));
        Assert.EndsWith($"/batches/{world.Batch1}/products/{world.Wide}", verification[3].Path);
        Assert.True(world.Backend.IsAssociated(world.Batch1, world.Wide));
        // Locked does not mean refused: scans are accepted and carry the Batch.
        Assert.Equal(
            (ScanStatus.Pass, ScanStatus.Red, ScanStatus.NoRead),
            (pass.Outcome.Status, red.Outcome.Status, noRead.Outcome.Status));
        var scans = world.Backend.To(HttpMethod.Post, "/scan-events");
        Assert.All(scans, request => Assert.Equal(
            (world.Wide, world.Batch1),
            (request.Json.GetProperty("product_id").GetGuid(), request.Json.GetProperty("batch_id").GetGuid())));
        Assert.Equal(DispatchStatus.Dispatched, red.Outcome.Dispatch.Status);
        Assert.Equal(DispatchStatus.Dispatched, noRead.Outcome.Dispatch.Status); // a NO_READ is rejected too
        Assert.Equal(2, station.Plc.InvocationCount);
        Assert.Equal(new ConsoleCounters(1, 1, 1, 0, 0), station.Console.Counters);
        Assert.All(new[] { pass, red, noRead }, result => Assert.False(result.FromEarlierSession));
    }

    [Fact]
    public async Task While_running_nothing_of_the_context_can_change_and_unlock_is_refused()
    {
        var world = new World();
        var station = await world.RunningAsync();

        var product = await station.Console.SelectProductAsync(world.Strict, None);
        var batch = station.Console.SelectBatch(world.Batch2);
        var factory = await station.Console.SelectFactoryAsync(world.Factory, None);
        var unlock = station.Console.UnlockBatch(confirmed: true);
        var startAgain = await station.Console.StartAsync(None);

        Assert.All(new[] { product, batch, factory, unlock, startAgain }, result => Assert.False(result.Ok));
        Assert.Contains("Stop Production first", unlock.Message);
        Assert.Equal(
            (world.Wide, world.Batch1, true, true),
            (station.Console.Product!.Id, station.Console.Batch!.Id, station.Console.IsBatchLocked, station.Console.IsRunning));
        Assert.False(station.Console.CanChangeProduct || station.Console.CanChangeBatch || station.Console.CanUnlockBatch);
    }

    [Fact]
    public async Task Stop_keeps_the_lock_and_unlock_needs_a_confirmation_before_the_batch_can_change()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var before = world.Backend.Requests.Count;

        var stopped = station.Console.Stop();
        var stoppedTwice = station.Console.Stop();
        var lockedAfterStop = station.Console.IsBatchLocked;
        var changeWhileLocked = station.Console.SelectBatch(world.Batch2);
        var unconfirmed = station.Console.UnlockBatch(confirmed: false);
        var unlocked = station.Console.UnlockBatch(confirmed: true);
        var changed = station.Console.SelectBatch(world.Batch2);

        Assert.True(stopped.Ok);
        Assert.Contains("No equipment was stopped", stopped.Message);
        Assert.False(stoppedTwice.Ok);
        Assert.True(lockedAfterStop);
        Assert.False(changeWhileLocked.Ok);
        Assert.False(unconfirmed.Ok);
        Assert.True(unlocked.Ok && changed.Ok);
        Assert.Equal(world.Batch2, station.Console.Batch!.Id);
        // Stop, Unlock and the selection sent nothing: no stop command exists.
        Assert.Equal(before, world.Backend.Requests.Count);
        Assert.Null(station.Console.Emit("SYN-AFTER-STOP", 90m, 12));
    }

    [Fact]
    public async Task Stop_then_another_product_then_start_continues_under_the_same_locked_batch()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var first = await ScanAsync(station, "PASS-A");

        station.Console.Stop();
        var selected = await station.Console.SelectProductAsync(world.Strict, None);
        var restarted = await station.Console.StartAsync(None);
        var second = await ScanAsync(station, "PASS-B");

        Assert.True(selected.Ok && restarted.Ok);
        Assert.True(station.Console.IsBatchLocked);
        Assert.Equal((world.Batch1, 2), (station.Console.Batch!.Id, station.Console.Session));
        Assert.Equal((80m, 8), (station.Console.Profile!.MinCameraScore, station.Console.Profile.ExpectedCameraCount));
        var scans = world.Backend.To(HttpMethod.Post, "/scan-events");
        Assert.Equal(
            [(world.Wide, world.Batch1), (world.Strict, world.Batch1)],
            scans.Select(request => (request.Json.GetProperty("product_id").GetGuid(), request.Json.GetProperty("batch_id").GetGuid())));
        Assert.True(world.Backend.IsAssociated(world.Batch1, world.Wide) && world.Backend.IsAssociated(world.Batch1, world.Strict));
        Assert.Equal((world.Wide, world.Strict), (first.Scan.Product.Id, second.Scan.Product.Id));
        // A new session counts from zero.
        Assert.Equal(new ConsoleCounters(1, 0, 0, 0, 0), station.Console.Counters);
    }

    [Fact]
    public async Task Product_without_a_profile_cannot_start()
    {
        var world = new World();
        var bare = world.Backend.AddProduct(world.Factory, "P-BARE", minimumScore: null);
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);

        var selected = await station.Console.SelectProductAsync(bare, None);
        station.Console.SelectBatch(world.Batch1);
        station.Console.LockBatch();
        var blocker = station.Console.StartBlocker;
        var started = await station.Console.StartAsync(None);

        Assert.False(selected.Ok);
        Assert.Equal(ProfileState.NotConfigured, station.Console.ProfileState);
        Assert.Null(station.Console.Profile);
        Assert.Equal("The Product has no Barcode Profile.", blocker);
        Assert.False(started.Ok);
        Assert.Contains("has no Barcode Profile", started.Message);
        Assert.False(station.Console.IsRunning);
        // No association was made for a Product that cannot be used.
        Assert.Empty(world.Backend.Writes);
    }

    [Fact]
    public async Task Association_is_created_once_confirmed_afterwards_and_a_failed_one_prevents_the_start()
    {
        var world = new World();
        var station = await world.RunningAsync();
        station.Console.Stop();
        var again = await station.Console.StartAsync(None);
        var puts = world.Backend.To(HttpMethod.Put, $"/products/{world.Wide}").Count;
        station.Console.Stop();

        world.Backend.Before = request => request.Method == HttpMethod.Put
            ? throw new HttpRequestException("synthetic: response lost")
            : Task.CompletedTask;
        var unconfirmed = await station.Console.StartAsync(None);

        Assert.True(again.Ok);
        Assert.Equal(2, puts);
        Assert.False(unconfirmed.Ok);
        Assert.Contains("could not be associated", unconfirmed.Message);
        Assert.False(station.Console.IsRunning);
        Assert.False(station.Console.IsStarting);
        Assert.Null(station.Console.Emit("SYN-1", 90m, 12));
        // The association is safe to repeat, so an unknown outcome was repeated (3 attempts) and still not trusted.
        Assert.Equal(2 + 3, world.Backend.To(HttpMethod.Put, $"/products/{world.Wide}").Count);
    }

    [Fact]
    public async Task Product_or_batch_of_another_factory_is_refused()
    {
        var world = new World();
        var other = world.Backend.AddFactory("F2");
        var foreignProduct = world.Backend.AddProduct(other, "Q1");
        var foreignBatch = world.Backend.AddBatch(other, "B9");
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        await station.Console.SelectFactoryAsync(world.Factory, None);

        var product = await station.Console.SelectProductAsync(foreignProduct, None);
        var batch = station.Console.SelectBatch(foreignBatch);
        await station.Console.SelectProductAsync(world.Wide, None);
        station.Console.SelectBatch(world.Batch1);
        station.Console.LockBatch();
        // The client's lists are out of date: the Batch now belongs to the other Factory.
        world.Backend.MoveBatch(world.Batch1, other);
        var started = await station.Console.StartAsync(None);
        var associated = await station.Editor.AssociateAsync(foreignBatch, world.Wide, None);

        Assert.False(product.Ok);
        Assert.False(batch.Ok);
        Assert.False(started.Ok);
        Assert.Contains("the Batch does not belong to the selected Factory", started.Message);
        Assert.False(station.Console.IsRunning);
        Assert.False(associated.Ok);
        Assert.Contains("product_factory_mismatch", associated.Message);
        Assert.False(world.Backend.IsAssociated(world.Batch1, world.Wide));
    }

    // --- Product Profiles (U5, U7) ---------------------------------------------------

    [Fact]
    public async Task Saving_limits_adds_a_version_and_leaves_history_unchanged()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var before = (await station.Api.GetProfileVersionsAsync(world.Wide, None)).Value!.Items;

        var saved = await station.Editor.SaveLimitsAsync(world.Wide, " 62.5 ", "10", None);
        var after = (await station.Api.GetProfileVersionsAsync(world.Wide, None)).Value!.Items;
        var requests = world.Backend.Requests.Count;
        var notANumber = await station.Editor.SaveLimitsAsync(world.Wide, "sixty", "10", None);
        var notWhole = await station.Editor.SaveLimitsAsync(world.Wide, "60", "10.5", None);
        var afterLocalRefusals = world.Backend.Requests.Count;
        var writes = world.Backend.Writes.Count;
        var refusedByBackend = await station.Editor.SaveLimitsAsync(world.Wide, "60", "0", None);

        Assert.True(saved.Ok, saved.Message);
        Assert.Contains("version 2", saved.Message);
        Assert.Equal([1, 2], after.Select(version => version.VersionNumber));
        Assert.Equal(
            (before[0].Id, before[0].VersionNumber, before[0].MinCameraScore, before[0].ExpectedCameraCount),
            (after[0].Id, after[0].VersionNumber, after[0].MinCameraScore, after[0].ExpectedCameraCount));
        Assert.Equal((62.5m, 10), (after[1].MinCameraScore, after[1].ExpectedCameraCount));
        // What was typed is what was sent, with the empty format the backend requires.
        var body = world.Backend.To(HttpMethod.Post, "/barcode-profile-versions")[0].Json;
        // A JSON string with the scale as typed (M3-2), so the backend stores 62.5 exactly.
        Assert.Equal("\"62.5\"", body.GetProperty("min_camera_score").GetRawText());
        Assert.Equal("{}", body.GetProperty("barcode_format").GetRawText());
        // The Console shows the new limits of its selected Product.
        Assert.Equal(2, station.Console.Profile!.VersionNumber);
        // Not a number: nothing to send. Anything else is the backend's decision, shown as received.
        Assert.False(notANumber.Ok || notWhole.Ok);
        Assert.Equal(requests, afterLocalRefusals);
        Assert.Equal(writes + 1, world.Backend.Writes.Count);
        // A definite refusal leaves nothing pending: Start is not blocked by it.
        Assert.Null(station.SaveGuard.For(world.Wide));
        Assert.False(refusedByBackend.Ok);
        Assert.Contains("body.expected_camera_count: must be between 1 and 2147483647", refusedByBackend.Message);
        Assert.Equal(2, world.Backend.VersionCount(world.Wide));
    }

    [Fact]
    public async Task Profile_editing_is_read_only_while_running_and_available_again_after_stop()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var before = world.Backend.Writes.Count;

        var limits = await station.Editor.SaveLimitsAsync(world.Wide, "60", "10", None);
        var product = await station.Editor.CreateProductAsync("P-NEW", "Synthetic", None);
        var factory = await station.Editor.CreateFactoryAsync("F2", "Synthetic", None);
        var batch = await station.Editor.CreateBatchAsync("B3", None);
        var writesWhileRunning = world.Backend.Writes.Count - before;
        station.Console.Stop();
        var afterStop = await station.Editor.SaveLimitsAsync(world.Wide, "60", "10", None);

        Assert.False(station.Console.IsRunning);
        Assert.All(new[] { limits, product, factory }, result => Assert.False(result.Ok));
        Assert.Contains("read-only while production is running", limits.Message);
        // A new Batch changes no context: it is allowed, and the running selection stays.
        Assert.True(batch.Ok);
        Assert.Equal(1, writesWhileRunning);
        Assert.Equal(world.Batch1, station.Console.Batch!.Id);
        Assert.Contains(station.Console.Batches, item => item.Code == "B3");
        Assert.True(afterStop.Ok);
    }

    [Fact]
    public async Task Limits_changed_by_someone_else_are_reported_and_the_display_is_refreshed()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var same = await ScanAsync(station, "PASS-1");

        var newer = world.Backend.AddVersion(world.Wide, "95", 12);
        var changed = await ScanAsync(station, "PASS-2");
        var next = await ScanAsync(station, "PASS-3");

        Assert.Null(same.LimitsNotice);
        Assert.NotNull(changed.LimitsNotice);
        Assert.Contains("the backend applied Minimum Score 95", changed.LimitsNotice);
        Assert.Contains("the Console displayed 50 and 12", changed.LimitsNotice);
        Assert.Equal(changed.LimitsNotice, station.Console.LimitsNotice);
        // The result is the backend's; the client evaluated nothing.
        Assert.Equal(ScanStatus.Pass, changed.Outcome.Status);
        Assert.Equal(newer, changed.Outcome.Response!.ProfileVersionId);
        Assert.Equal((newer, 95m), (station.Console.Profile!.Id, station.Console.Profile.MinCameraScore));
        Assert.Null(next.LimitsNotice);
        Assert.True(station.Console.IsRunning);
    }

    // --- Scans in flight (U3) -----------------------------------------------------------

    [Fact]
    public async Task Scan_in_flight_keeps_its_context_through_stop_and_a_new_session()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var held = new TaskCompletionSource();
        world.Backend.Before = request => request.Is(HttpMethod.Post, "/scan-events") ? held.Task : Task.CompletedTask;

        var scan = station.Console.Emit("PASS-INFLIGHT", 90m, 12)!;
        var processing = station.Console.ProcessAsync(scan, None);
        station.Console.Stop();
        await station.Console.SelectProductAsync(world.Strict, None);
        world.Backend.Before = null;
        await station.Console.StartAsync(None);
        var later = await ScanAsync(station, "PASS-LATER");
        held.SetResult();
        var result = await processing;

        var sent = world.Backend.To(HttpMethod.Post, "/scan-events").Single(request => request.Body.Contains("PASS-INFLIGHT"));
        // Submitted once, under the Product and Batch of the moment it was emitted.
        Assert.Equal(scan.Observation.SourceEventId, sent.Json.GetProperty("source_event_id").GetGuid());
        Assert.Equal(
            (world.Wide, world.Batch1),
            (sent.Json.GetProperty("product_id").GetGuid(), sent.Json.GetProperty("batch_id").GetGuid()));
        Assert.Equal((ScanStatus.Pass, world.Wide), (result.Outcome.Status, result.Outcome.Response!.ProductId));
        Assert.Equal((1, "P-50-12", "B1"), (result.Scan.Session, result.Scan.Product.Code, result.Scan.Batch.Code));
        // It belongs to the earlier session and is told apart from the current one.
        Assert.True(result.FromEarlierSession);
        Assert.False(later.FromEarlierSession);
        Assert.Equal((2, new ConsoleCounters(1, 0, 0, 0, 0)), (station.Console.Session, station.Console.Counters));
        Assert.Equal(world.Strict, station.Console.Product!.Id);
    }

    [Fact]
    public async Task Red_scan_submitted_before_stop_still_completes_its_one_authorised_dispatch()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var held = new TaskCompletionSource();
        world.Backend.Before = request => request.Is(HttpMethod.Post, "/scan-events") ? held.Task : Task.CompletedTask;

        var scan = station.Console.Emit("SYN-RED-INFLIGHT", 10m, 12)!;
        var processing = station.Console.ProcessAsync(scan, None);
        var stopped = station.Console.Stop();
        var callsAtStop = station.Plc.InvocationCount;
        held.SetResult();
        var result = await processing;

        Assert.True(stopped.Ok);
        Assert.Equal(0, callsAtStop);
        Assert.Equal((ScanStatus.Red, DispatchStatus.Dispatched), (result.Outcome.Status, result.Outcome.Dispatch.Status));
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal(scan.Observation.SourceEventId, Assert.Single(station.Plc.Calls).SourceEventId);
        Assert.Single(world.Backend.To(HttpMethod.Post, "/scan-events"));
        Assert.Single(world.Backend.To(HttpMethod.Post, "/dispatch-start"));
        Assert.Equal("DISPATCHED", world.Backend.Scans.StateOf(scan.Observation.SourceEventId));
        // Stopped, same session: counted where it was scanned, and nothing new can be emitted.
        Assert.False(result.FromEarlierSession);
        Assert.Equal(1, station.Console.Counters.Red);
        Assert.Null(station.Console.Emit("SYN-NEW", 90m, 12));
    }

    [Fact]
    public async Task Unknown_scan_outcome_after_stop_is_unconfirmed_and_never_pass()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var scan = station.Console.Emit("PASS-LOST", 90m, 12)!;
        world.Backend.Offline = true;

        station.Console.Stop();
        var result = await station.Console.ProcessAsync(scan, None);

        Assert.Equal(ScanStatus.Unconfirmed, result.Outcome.Status);
        Assert.Equal(new ConsoleCounters(0, 0, 0, 0, 1), station.Console.Counters);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    // --- Restart (U4) -----------------------------------------------------------------

    [Fact]
    public async Task Restart_restores_nothing_and_dispatches_nothing()
    {
        var world = new World();
        // The earlier run: a RED request whose dispatch never started, then the window is gone.
        var earlier = await world.RunningAsync();
        world.Backend.Before = request => request.Is(HttpMethod.Post, "/dispatch-start")
            ? throw new HttpRequestException("synthetic: lost")
            : Task.CompletedTask;
        var pending = await ScanAsync(earlier, "SYN-RED-OLD");
        world.Backend.Before = null;
        var before = world.Backend.Requests.Count;

        var restarted = world.Station();
        var untouched = (restarted.Console.IsRunning, restarted.Console.IsBatchLocked, restarted.Console.Session);
        await restarted.Console.LoadFactoriesAsync(None);
        await restarted.Warnings.RefreshAsync(None);
        await restarted.Warnings.LoadMoreAsync(None);

        Assert.Equal("PENDING", world.Backend.Scans.StateOf(pending.Scan.Observation.SourceEventId));
        Assert.Equal((false, false, 0), untouched);
        // The single Factory is preselected; nothing else is: no Product, no Batch, no lock, not running.
        Assert.Equal(world.Factory, restarted.Console.Factory?.Id);
        Assert.Null(restarted.Console.Product);
        Assert.Null(restarted.Console.Batch);
        Assert.False(restarted.Console.IsBatchLocked || restarted.Console.IsRunning);
        Assert.Null(restarted.Console.Emit("SYN-1", 90m, 12));
        Assert.Equal(1, restarted.Warnings.TotalCount);
        Assert.All(world.Backend.Requests.Skip(before), request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal(0, restarted.Plc.InvocationCount);
        Assert.Equal("PENDING", world.Backend.Scans.StateOf(pending.Scan.Observation.SourceEventId));
    }

    // --- Failures and late answers ------------------------------------------------------

    [Fact]
    public async Task Unreachable_backend_fails_loading_and_start_safely()
    {
        var world = new World();
        world.Backend.Offline = true;
        var cold = world.Station();
        var loaded = await cold.Console.LoadFactoriesAsync(None);

        world.Backend.Offline = false;
        var station = await world.SelectedAsync();
        station.Console.LockBatch();
        world.Backend.Offline = true;
        var started = await station.Console.StartAsync(None);
        var product = await station.Console.SelectProductAsync(world.Strict, None);

        Assert.False(loaded.Ok);
        Assert.False(cold.Console.FactoriesLoaded);
        Assert.Null(cold.Console.Factory);
        Assert.False(started.Ok);
        Assert.Contains("could not be read", started.Message);
        Assert.False(station.Console.IsRunning || station.Console.IsStarting);
        Assert.Null(station.Console.Emit("SYN-1", 90m, 12));
        // The limits of the newly selected Product are unknown, and nothing stands in for them.
        Assert.False(product.Ok);
        Assert.Equal((ProfileState.Unknown, null), (station.Console.ProfileState, station.Console.Profile));
        Assert.Empty(world.Backend.Writes);
    }

    [Fact]
    public async Task Late_answer_for_an_earlier_selection_is_discarded()
    {
        var world = new World();
        var other = world.Backend.AddFactory("F2");
        world.Backend.AddProduct(other, "Q1");
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        var held = new TaskCompletionSource();
        world.Backend.Before = request => request.Path.Contains($"{world.Factory}/products") ? held.Task : Task.CompletedTask;

        // The operator selects F1, does not wait, and selects F2.
        var slow = station.Console.SelectFactoryAsync(world.Factory, None);
        var fast = await station.Console.SelectFactoryAsync(other, None);
        held.SetResult();
        var late = await slow;

        Assert.True(fast.Ok);
        Assert.False(late.Ok);
        Assert.Contains("discarded", late.Message);
        Assert.Equal(other, station.Console.Factory!.Id);
        Assert.Equal(["Q1"], station.Console.Products.Select(product => product.Code));
    }

    [Fact]
    public async Task Late_profile_answer_does_not_replace_the_limits_of_the_product_selected_since()
    {
        var world = new World();
        var station = world.Station();
        await station.Console.LoadFactoriesAsync(None);
        var held = new TaskCompletionSource();
        world.Backend.Before = request => request.Path.Contains($"{world.Wide}/barcode-profile") ? held.Task : Task.CompletedTask;

        var slow = station.Console.SelectProductAsync(world.Wide, None);
        var fast = await station.Console.SelectProductAsync(world.Strict, None);
        held.SetResult();
        var late = await slow;

        Assert.True(fast.Ok);
        Assert.False(late.Ok);
        Assert.Equal(world.Strict, station.Console.Product!.Id);
        Assert.Equal((world.Strict, 80m, 8), (station.Console.Profile!.ProductId, station.Console.Profile.MinCameraScore, station.Console.Profile.ExpectedCameraCount));
    }

    [Fact]
    public async Task Overlapping_starts_run_one_start_and_the_context_is_frozen_meanwhile()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        station.Console.LockBatch();
        var held = new TaskCompletionSource();
        world.Backend.Before = request => request.Method == HttpMethod.Put ? held.Task : Task.CompletedTask;

        var first = station.Console.StartAsync(None);
        var second = await station.Console.StartAsync(None);
        var product = await station.Console.SelectProductAsync(world.Strict, None);
        var unlock = station.Console.UnlockBatch(confirmed: true);
        var emitted = station.Console.Emit("SYN-EARLY", 90m, 12);
        held.SetResult();
        var started = await first;

        Assert.False(second.Ok);
        Assert.Contains("already in progress", second.Message);
        Assert.False(product.Ok);
        Assert.False(unlock.Ok);
        // Not running until the backend confirmed everything: nothing can be scanned yet.
        Assert.Null(emitted);
        Assert.True(started.Ok);
        Assert.Equal((1, world.Wide, true), (station.Console.Session, station.Console.Product!.Id, station.Console.IsBatchLocked));
        Assert.Single(world.Backend.To(HttpMethod.Put, $"/products/{world.Wide}"));
    }

    // --- Batches -------------------------------------------------------------------------

    [Fact]
    public async Task Batches_are_created_listed_and_associated_without_touching_the_console_lock()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        station.Console.LockBatch();

        var created = await station.Editor.CreateBatchAsync("B3", None);
        var duplicate = await station.Editor.CreateBatchAsync("B3", None);
        var batch3 = station.Console.Batches.Single(batch => batch.Code == "B3").Id;
        var first = await station.Editor.AssociateAsync(batch3, world.Wide, None);
        var again = await station.Editor.AssociateAsync(batch3, world.Wide, None);
        await station.Editor.AssociateAsync(batch3, world.Strict, None);
        var members = await station.Api.GetBatchProductsAsync(batch3, None);

        Assert.True(created.Ok);
        Assert.False(duplicate.Ok);
        Assert.Contains("already exists", duplicate.Message);
        Assert.Equal(["B1", "B2", "B3"], station.Console.Batches.Select(batch => batch.Code));
        Assert.Equal(("Product associated with the Batch.", "The association already existed."), (first.Message, again.Message));
        // A Batch holds several Products.
        Assert.Equal(["P-50-12", "P-80-8"], members.Value!.Items.Select(product => product.Code));
        // The Console's selection and its lock are untouched, and the Batch has no status to show.
        Assert.Equal((world.Batch1, true), (station.Console.Batch!.Id, station.Console.IsBatchLocked));
        Assert.DoesNotContain("status", world.Backend.Requests.Select(request => request.Body).Append("").Aggregate(string.Concat), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Input_fault_is_counted_only_while_running_and_is_never_submitted()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        station.Console.RecordInputFault();
        station.Console.LockBatch();
        await station.Console.StartAsync(None);
        var before = world.Backend.Requests.Count;

        station.Console.RecordInputFault();

        Assert.Equal(new ConsoleCounters(0, 0, 0, 1, 0), station.Console.Counters);
        Assert.Equal(before, world.Backend.Requests.Count);
    }
}
