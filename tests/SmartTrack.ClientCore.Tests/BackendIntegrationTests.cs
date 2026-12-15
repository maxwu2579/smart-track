using System.Net;
using System.Net.Sockets;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;
using Xunit.Abstractions;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// ClientCore against the real backend in another process and real PostgreSQL:
/// FakeCamera -> ScanProcessor -> HTTP -> FastAPI -> PostgreSQL -> FakePLC.
/// Nothing between the client and the database is replaced by a stub.
/// </summary>
[Collection(BackendCollection.Name)]
public class BackendIntegrationTests(BackendProcess backend, ITestOutputHelper output) : IAsyncLifetime
{
    private const string Fake = "api/v1/internal/fake";

    public async Task InitializeAsync()
    {
        if (BackendProcess.Configured)
        {
            await backend.ResetAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private FakeStation Station(HttpMessageHandler? handler = null, int retries = 2) =>
        FakeStation.Over(handler ?? new SocketsHttpHandler(), retries, baseAddress: backend.BaseAddress);

    /// <summary>A Factory with a Product (minimum Score 50, Expected Count 12) and a Batch, made through the backend.</summary>
    private async Task<(FakeTestContext Context, Guid FactoryId)> ArrangeAsync(string code = "1")
    {
        var factory = (await backend.PostAsync("api/v1/factories", new { code = $"F{code}", name = "Synthetic factory" }))
            .GetProperty("id").GetGuid();
        var product = (await backend.PostAsync(
            $"api/v1/factories/{factory}/products", new { code = $"P{code}", name = "Synthetic product" }))
            .GetProperty("id").GetGuid();
        await backend.PostAsync(
            $"api/v1/products/{product}/barcode-profile-versions",
            new { min_camera_score = 50, expected_camera_count = 12, barcode_format = new { } });
        var batch = (await backend.PostAsync($"api/v1/factories/{factory}/batches", new { code = $"B{code}" }))
            .GetProperty("id").GetGuid();
        return (new FakeTestContext(product, batch), factory);
    }

    private async Task<string> StateAsync(Guid eventId) =>
        (await backend.GetAsync($"{Fake}/reject-requests/{eventId}")).GetProperty("state").GetString()!;

    private static async Task<(ScanOutcome Outcome, ScanRow Row)> ScanAsync(
        FakeStation station, FakeTestContext context, string barcode, decimal score = 90m, int count = 12)
    {
        var outcome = await station.Processor.ProcessAsync(
            station.Camera.EmitScan(context, barcode, score, count), CancellationToken.None);
        return (outcome, ScanRow.From(outcome));
    }

    [PostgresFact]
    public async Task The_backend_is_another_process_reached_over_loopback_http_with_postgresql_behind_it()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();

        var (outcome, _) = await ScanAsync(station, context, "SYN-EVIDENCE");
        var counts = await backend.CountsAsync();

        Assert.NotEqual(Environment.ProcessId, backend.ProcessId);
        Assert.True(backend.BaseAddress.IsLoopback);
        Assert.Equal(ScanStatus.Pass, outcome.Status);
        Assert.Equal(1, counts["event_receipts"]);
        Assert.Equal(1, counts["global_barcodes"]);
        output.WriteLine(
            $"client pid {Environment.ProcessId}, backend pid {backend.ProcessId}, {backend.BaseAddress}, "
            + $"rows: {string.Join(", ", counts.Select(pair => $"{pair.Key}={pair.Value}"))}");
    }

    [PostgresFact]
    public async Task Pass_red_no_read_and_duplicate_are_decided_by_the_backend_and_stored()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();

        var pass = await ScanAsync(station, context, "SYN-A");
        var atLimits = await ScanAsync(station, context, "SYN-LIMIT", 50m, 12);
        var duplicate = await ScanAsync(station, context, "SYN-A");
        var noRead = await ScanAsync(station, context, "");
        var lowScore = await ScanAsync(station, context, "SYN-B", 49.99m);
        var shortCount = await ScanAsync(station, context, "SYN-C", 90m, 11);
        var everything = await ScanAsync(station, context, "SYN-A", 10m, 1);

        Assert.Equal((ScanRowStatus.Pass, ""), (pass.Row.Status, pass.Row.Reasons));
        Assert.Equal(ScanRowStatus.Pass, atLimits.Row.Status);
        Assert.Equal((ScanRowStatus.Red, "DUPLICATE"), (duplicate.Row.Status, duplicate.Row.Reasons));
        Assert.Equal((ScanRowStatus.NoRead, "NO_READ"), (noRead.Row.Status, noRead.Row.StatusText));
        Assert.Equal(DispatchStatus.Dispatched, noRead.Outcome.Dispatch.Status); // a NO_READ is rejected
        Assert.Equal((ScanRowStatus.Red, "LOW_SCORE"), (lowScore.Row.Status, lowScore.Row.Reasons));
        Assert.Equal((ScanRowStatus.Red, "COUNT_TOO_SHORT"), (shortCount.Row.Status, shortCount.Row.Reasons));
        Assert.Equal("DUPLICATE, LOW_SCORE, COUNT_TOO_SHORT", everything.Row.Reasons);
        // What the scan was compared against comes back from the backend's profile version.
        Assert.Equal((50m, 12), (pass.Outcome.Response!.MinCameraScore, pass.Outcome.Response.ExpectedCameraCount));
        Assert.Equal(context.BatchId, pass.Outcome.Response.BatchId);
        Assert.True(pass.Outcome.Response.HistoryRecorded);

        // Four RED results and the NO_READ: five Reject Requests, five FakePLC calls, each recorded as DISPATCHED.
        var red = new[] { duplicate, noRead, lowScore, shortCount, everything };
        Assert.Equal(5, station.Plc.InvocationCount);
        Assert.Equal(red.Select(r => r.Outcome.Observation.SourceEventId), station.Plc.Calls.Select(call => call.SourceEventId));
        foreach (var scan in red)
        {
            Assert.Equal(DispatchStatus.Dispatched, scan.Outcome.Dispatch.Status);
            Assert.True(scan.Outcome.Dispatch.BackendRecorded);
            Assert.Equal("DISPATCHED", await StateAsync(scan.Outcome.Observation.SourceEventId));
        }

        var counts = await backend.CountsAsync();
        Assert.Equal(7, counts["event_receipts"]);
        Assert.Equal(7, counts["scan_decisions"]);
        Assert.Equal(7, counts["scan_history"]);
        Assert.Equal(5, counts["reject_requests"]); // with the NO_READ's
        Assert.Equal(4, counts["global_barcodes"]);
        await station.Warnings.RefreshAsync(CancellationToken.None);
        Assert.Equal("Reject warnings: 0 total, 0 loaded. All loaded.", station.Warnings.Summary);
    }

    [PostgresFact]
    public async Task FakePlc_failure_and_timeout_are_recorded_shown_as_warnings_and_never_resent()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();

        station.Plc.Behaviour = FakePlcBehaviour.Failure;
        var failed = await ScanAsync(station, context, "SYN-F", 10m);
        station.Plc.Behaviour = FakePlcBehaviour.Timeout;
        station.Plc.Delay = TimeSpan.FromMilliseconds(30);
        var uncertain = await ScanAsync(station, context, "SYN-U", 10m);
        station.Plc.Behaviour = FakePlcBehaviour.Success;
        station.Plc.Delay = TimeSpan.Zero;
        // Everything that could come afterwards: replays of both events, and the warning view.
        var failedAgain = await station.Processor.ProcessAsync(failed.Outcome.Observation, CancellationToken.None);
        var uncertainAgain = await station.Processor.ProcessAsync(uncertain.Outcome.Observation, CancellationToken.None);
        await station.Warnings.RefreshAsync(CancellationToken.None);
        await station.Warnings.LoadMoreAsync(CancellationToken.None);

        Assert.Equal(DispatchStatus.DispatchFailed, failed.Outcome.Dispatch.Status);
        Assert.Equal(DispatchStatus.Uncertain, uncertain.Outcome.Dispatch.Status);
        Assert.Equal("DISPATCH_FAILED", await StateAsync(failed.Outcome.Observation.SourceEventId));
        Assert.Equal("UNCERTAIN", await StateAsync(uncertain.Outcome.Observation.SourceEventId));
        Assert.Equal(DispatchStatus.NotDispatchedReplay, failedAgain.Dispatch.Status);
        Assert.Equal(DispatchStatus.NotDispatchedReplay, uncertainAgain.Dispatch.Status);
        Assert.Equal(2, station.Plc.InvocationCount);
        Assert.Equal(2, station.Warnings.TotalCount);
        // Newest first.
        Assert.Equal(
            [(RejectWarning.OutcomeUncertain, "SYN-U"), (RejectWarning.DispatchFailed, "SYN-F")],
            station.Warnings.Items.Select(item => (item.Warning!.Value, item.Barcode)));
    }

    [PostgresFact]
    public async Task History_off_keeps_decisions_and_reject_requests_with_the_barcode_and_writes_no_history()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();
        var before = await station.Api.GetHistorySettingAsync(CancellationToken.None);
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });

        var off = await station.Api.GetHistorySettingAsync(CancellationToken.None);
        var pass = await ScanAsync(station, context, "SYN-OFF-PASS");
        var red = await ScanAsync(station, context, "SYN-OFF-RED", 10m);
        var whileOff = await backend.CountsAsync();
        var request = await backend.GetAsync($"{Fake}/reject-requests/{red.Outcome.Observation.SourceEventId}");
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = true });
        var on = await ScanAsync(station, context, "SYN-ON-PASS");
        var afterOn = await backend.CountsAsync();

        Assert.True(before.Value!.Enabled);
        Assert.Equal("History: OFF", HistoryNotice.StateText(off.Value));
        Assert.False(pass.Outcome.Response!.HistoryRecorded);
        Assert.Contains("No Scan History record (History OFF).", pass.Row.Detail);
        Assert.Equal(ScanRowStatus.Red, red.Row.Status);
        Assert.Equal(DispatchStatus.Dispatched, red.Outcome.Dispatch.Status);
        Assert.Equal(0, whileOff["scan_history"]);
        Assert.Equal(2, whileOff["event_receipts"]);
        Assert.Equal(2, whileOff["scan_decisions"]);
        Assert.Equal(2, whileOff["global_barcodes"]);
        Assert.Equal(1, whileOff["reject_requests"]);
        // The Reject Request keeps the original Barcode text and the reasons.
        Assert.Equal("SYN-OFF-RED", request.GetProperty("barcode").GetString());
        Assert.Equal("LOW_SCORE", request.GetProperty("reasons")[0].GetString());
        Assert.True(on.Outcome.Response!.HistoryRecorded);
        Assert.Equal(1, afterOn["scan_history"]);
    }

    [PostgresFact]
    public async Task Red_whose_answer_was_lost_after_the_commit_is_confirmed_by_replay_and_dispatched_once()
    {
        var (context, _) = await ArrangeAsync();
        // One lost answer for each of the three scans.
        static LosingHandler Losing() =>
            new(request => request.RequestUri!.AbsolutePath.EndsWith("/scan-events"), losses: 1);
        var (losing, losingPass, losingNoRead) = (Losing(), Losing(), Losing());
        var station = Station(losing);
        var passStation = Station(losingPass);
        var noReadStation = Station(losingNoRead);

        var red = await ScanAsync(station, context, "SYN-LOST-RED", 10m);
        var eventId = red.Outcome.Observation.SourceEventId;
        var request = await backend.GetAsync($"{Fake}/reject-requests/{eventId}");
        var pass = await ScanAsync(passStation, context, "SYN-LOST-PASS");
        var noRead = await ScanAsync(noReadStation, context, "");
        // The same event once more, from the same client process (same guard and FakePLC):
        // answered at once, and after one more lost answer.
        var again = await FakeStation.Over(new SocketsHttpHandler(), baseAddress: backend.BaseAddress, plc: station.Plc, guard: station.Guard)
            .Processor.ProcessAsync(red.Outcome.Observation, CancellationToken.None);
        var lostAgain = await FakeStation.Over(Losing(), baseAddress: backend.BaseAddress, plc: station.Plc, guard: station.Guard)
            .Processor.ProcessAsync(red.Outcome.Observation, CancellationToken.None);
        // A new physical scan of the same Barcode: a new event, decided by the backend.
        var sameBarcode = await ScanAsync(station, context, "SYN-LOST-RED");
        await station.Warnings.RefreshAsync(CancellationToken.None);
        var counts = await backend.CountsAsync();

        Assert.Equal((1, 1, 1), (losing.Lost, losingPass.Lost, losingNoRead.Lost));
        // RED was committed by the request whose answer was lost, confirmed by the replay
        // of the same event, and dispatched then: one authorised attempt, one FakePLC call.
        Assert.Equal((ScanStatus.Red, 2), (red.Outcome.Status, red.Outcome.Attempts));
        Assert.True(red.Outcome.Response!.Replayed);
        Assert.Equal(RejectState.Pending, red.Outcome.Response.RejectRequest!.State);
        Assert.Equal(
            (DispatchStatus.Dispatched, true, true),
            (red.Outcome.Dispatch.Status, red.Outcome.Dispatch.DriverInvoked, red.Outcome.Dispatch.BackendRecorded));
        Assert.Equal("DISPATCHED", request.GetProperty("state").GetString());
        Assert.Equal(red.Outcome.Dispatch.AttemptId, request.GetProperty("dispatch_attempt_id").GetGuid());
        Assert.Contains("Replay", red.Row.Detail);
        // Replays of the dispatched event: nothing more.
        Assert.Equal(DispatchStatus.NotDispatchedReplay, again.Dispatch.Status);
        Assert.Equal((DispatchStatus.NotDispatchedNotPending, 2), (lostAgain.Dispatch.Status, lostAgain.Attempts));
        // PASS is confirmed by its replay and dispatches nothing; NO_READ is confirmed by its replay and
        // rejected once (its own lost answer, like the RED above).
        Assert.Equal((ScanStatus.Pass, 2), (pass.Outcome.Status, pass.Outcome.Attempts));
        Assert.Contains("Replay", pass.Row.Detail);
        Assert.Equal((ScanStatus.NoRead, 2), (noRead.Outcome.Status, noRead.Outcome.Attempts));
        Assert.Equal((0, 1), (passStation.Plc.InvocationCount, noReadStation.Plc.InvocationCount));
        // The same Barcode again is another event: DUPLICATE, and its own one call.
        Assert.NotEqual(eventId, sameBarcode.Outcome.Observation.SourceEventId);
        Assert.Equal((ScanRowStatus.Red, "DUPLICATE"), (sameBarcode.Row.Status, sameBarcode.Row.Reasons));
        Assert.False(sameBarcode.Outcome.Response!.Replayed);
        Assert.Equal(DispatchStatus.Dispatched, sameBarcode.Outcome.Dispatch.Status);
        Assert.Equal(
            [eventId, sameBarcode.Outcome.Observation.SourceEventId],
            station.Plc.Calls.Select(call => call.SourceEventId));
        Assert.Equal("Reject warnings: 0 total, 0 loaded. All loaded.", station.Warnings.Summary);
        Assert.Equal(4, counts["event_receipts"]);
        Assert.Equal(4, counts["scan_decisions"]);
        Assert.Equal(3, counts["reject_requests"]); // with the NO_READ's
        Assert.Equal(2, counts["global_barcodes"]);
    }

    [PostgresFact]
    public async Task Concurrent_replays_of_one_lost_red_event_are_authorised_once_by_the_backend()
    {
        var (context, _) = await ArrangeAsync();
        // Six separate clients (each its own guard and FakePLC, as separate processes
        // would have) lose the answer for the same event and all receive its replay.
        // Only the backend's single authorisation can keep them to one call.
        var stations = Enumerable.Range(0, 6)
            .Select(_ => Station(new LosingHandler(
                request => request.RequestUri!.AbsolutePath.EndsWith("/scan-events"), losses: 1)))
            .ToList();
        var observation = stations[0].Camera.EmitScan(context, "SYN-RACE", 10m, 12);
        using var go = new ManualResetEventSlim();

        var tasks = stations.Select(station => Task.Run(async () =>
        {
            go.Wait();
            return await station.Processor.ProcessAsync(observation, CancellationToken.None);
        })).ToList();
        go.Set();
        var outcomes = await Task.WhenAll(tasks);
        var counts = await backend.CountsAsync();
        var request = await backend.GetAsync($"{Fake}/reject-requests/{observation.SourceEventId}");

        Assert.All(outcomes, outcome => Assert.Equal((ScanStatus.Red, 2), (outcome.Status, outcome.Attempts)));
        Assert.Equal(1, stations.Sum(station => station.Plc.InvocationCount));
        var called = Assert.Single(outcomes, outcome => outcome.Dispatch.DriverInvoked);
        Assert.Equal(DispatchStatus.Dispatched, called.Dispatch.Status);
        Assert.Equal("DISPATCHED", request.GetProperty("state").GetString());
        Assert.Equal(called.Dispatch.AttemptId, request.GetProperty("dispatch_attempt_id").GetGuid());
        Assert.Equal((1, 1), (counts["event_receipts"], counts["reject_requests"]));
        output.WriteLine(string.Join(", ", outcomes.Select(outcome => outcome.Dispatch.Status)));
    }

    [PostgresFact]
    public async Task Same_event_is_replayed_and_the_same_id_with_other_content_is_a_fault()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();
        var observation = station.Camera.EmitScan(context, "SYN-ID", 90m, 12);

        var first = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        var replay = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        var changed = new[]
        {
            observation with { CameraScore = 10m },
            observation with { Barcode = "SYN-ID2" },
            observation with { CameraCount = 13 },
            observation with { CapturedAt = observation.CapturedAt.AddSeconds(1) },
            observation with { BatchId = null },
        };
        var conflicts = new List<ScanOutcome>();
        foreach (var other in changed)
        {
            conflicts.Add(await station.Processor.ProcessAsync(other, CancellationToken.None));
        }

        var counts = await backend.CountsAsync();

        Assert.Equal(ScanStatus.Pass, first.Status);
        Assert.False(first.Response!.Replayed);
        Assert.Equal(ScanStatus.Pass, replay.Status);
        Assert.True(replay.Response!.Replayed);
        Assert.All(conflicts, conflict =>
        {
            Assert.Equal(ScanStatus.Fault, conflict.Status);
            Assert.Equal(1, conflict.Attempts);
            Assert.Contains("idempotency_conflict", ScanRow.From(conflict).Detail);
        });
        Assert.Equal(1, counts["event_receipts"]);
        Assert.Equal(0, counts["reject_requests"]);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [PostgresFact]
    public async Task Refused_scans_are_faults_and_write_nothing()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();

        var unknownProduct = await ScanAsync(station, new FakeTestContext(Guid.NewGuid(), null), "SYN-X");
        var unknownBatch = await ScanAsync(station, context with { BatchId = Guid.NewGuid() }, "SYN-X");
        var negativeCount = await ScanAsync(station, context, "SYN-X", 90m, -1);
        var whitespace = await ScanAsync(station, context, "   ");
        var counts = await backend.CountsAsync();

        Assert.All(
            new[] { unknownProduct, unknownBatch, negativeCount, whitespace },
            scan => Assert.Equal((ScanRowStatus.Fault, 1), (scan.Row.Status, scan.Outcome.Attempts)));
        Assert.Equal(0, counts["event_receipts"]);
        Assert.Equal(0, counts["global_barcodes"]);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [PostgresFact]
    public async Task Lost_dispatch_start_response_is_resolved_with_the_same_attempt_and_one_call()
    {
        var (context, _) = await ArrangeAsync();
        var losing = new LosingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/dispatch-start"), losses: 1);
        var station = Station(losing);

        var red = await ScanAsync(station, context, "SYN-START", 10m);

        Assert.Equal(1, losing.Lost);
        Assert.Equal(DispatchStatus.Dispatched, red.Outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal("DISPATCHED", await StateAsync(red.Outcome.Observation.SourceEventId));
    }

    [PostgresFact]
    public async Task Dispatch_start_that_is_never_confirmed_causes_no_call_and_stays_a_warning()
    {
        var (context, _) = await ArrangeAsync();
        var losing = new LosingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/dispatch-start"), losses: 3);
        var station = Station(losing);

        var red = await ScanAsync(station, context, "SYN-NOSTART", 10m);
        await station.Warnings.RefreshAsync(CancellationToken.None);

        Assert.Equal(3, losing.Lost);
        Assert.Equal(DispatchStatus.StartUnconfirmed, red.Outcome.Dispatch.Status);
        Assert.Equal(0, station.Plc.InvocationCount);
        // The backend did record the start: it reports the request as uncertain, and nobody resends it.
        Assert.Equal("DISPATCHING", await StateAsync(red.Outcome.Observation.SourceEventId));
        Assert.Equal(RejectWarning.OutcomeUncertain, Assert.Single(station.Warnings.Items).Warning);
    }

    [PostgresFact]
    public async Task Lost_dispatch_result_response_repeats_the_report_and_not_the_call()
    {
        var (context, _) = await ArrangeAsync();
        var once = new LosingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/dispatch-result"), losses: 1);
        var always = new LosingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/dispatch-result"), losses: 3);
        var (first, second) = (Station(once), Station(always));

        var recorded = await ScanAsync(first, context, "SYN-RESULT-1", 10m);
        var unconfirmed = await ScanAsync(second, context, "SYN-RESULT-2", 10m);

        Assert.Equal((DispatchStatus.Dispatched, true), (recorded.Outcome.Dispatch.Status, recorded.Outcome.Dispatch.BackendRecorded));
        Assert.Equal(1, first.Plc.InvocationCount);
        Assert.Equal((DispatchStatus.Dispatched, false), (unconfirmed.Outcome.Dispatch.Status, unconfirmed.Outcome.Dispatch.BackendRecorded));
        Assert.Equal(1, second.Plc.InvocationCount);
        Assert.Contains("Backend record NOT confirmed", unconfirmed.Row.Dispatch);
        Assert.Equal("DISPATCHED", await StateAsync(recorded.Outcome.Observation.SourceEventId));
        Assert.Equal("DISPATCHED", await StateAsync(unconfirmed.Outcome.Observation.SourceEventId));
    }

    [PostgresFact]
    public async Task Concurrent_dispatches_of_one_request_are_authorised_once_and_call_once()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();
        var observation = station.Camera.EmitScan(context, "SYN-RACE", 10m, 12);
        var committed = await station.Api.SubmitScanAsync(observation, CancellationToken.None);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 16).Select(
            _ => Task.Run(() => station.Dispatcher.DispatchAsync(observation.SourceEventId, CancellationToken.None))));

        Assert.Equal(RejectState.Pending, committed.Value!.RejectRequest!.State);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Single(outcomes, outcome => outcome.DriverInvoked);
        Assert.Equal(15, outcomes.Count(outcome => outcome.Status == DispatchStatus.NotAuthorised));
        Assert.Equal("DISPATCHED", await StateAsync(observation.SourceEventId));
    }

    [PostgresFact]
    public async Task Restart_with_old_pending_and_dispatching_requests_dispatches_nothing()
    {
        var (context, factory) = await ArrangeAsync();
        var crashed = Station();
        // A client that stopped: three RED scans committed, none dispatched; for
        // one of them the dispatch had been authorised when the client died.
        var old = new List<ScanObservation>();
        for (var i = 0; i < 3; i++)
        {
            old.Add(crashed.Camera.EmitScan(context, $"SYN-OLD-{i}", 10m, 12));
            Assert.True((await crashed.Api.SubmitScanAsync(old[i], CancellationToken.None)).IsConfirmed);
        }

        var abandonedAttempt = Guid.NewGuid();
        Assert.True((await crashed.Api.StartDispatchAsync(old[0].SourceEventId, abandonedAttempt, CancellationToken.None)).Value!.Authorised);

        // The restarted client: new objects, an empty guard. Everything the window does when it opens...
        var restarted = Station();
        var history = await restarted.Api.GetHistorySettingAsync(CancellationToken.None);
        var factories = await restarted.Api.GetFactoriesAsync(CancellationToken.None);
        var products = await restarted.Api.GetProductsAsync(factory, CancellationToken.None);
        var batches = await restarted.Api.GetBatchesAsync(factory, CancellationToken.None);
        await restarted.Warnings.RefreshAsync(CancellationToken.None);
        await restarted.Warnings.LoadMoreAsync(CancellationToken.None);
        // ...and a delayed replay of each old event.
        var replays = new List<ScanOutcome>();
        foreach (var observation in old)
        {
            replays.Add(await restarted.Processor.ProcessAsync(observation, CancellationToken.None));
        }

        Assert.True(history.Value!.Enabled);
        Assert.Equal(factory, Assert.Single(factories.Value!.Items).Id);
        Assert.Equal(context.ProductId, Assert.Single(products.Value!.Items).Id);
        Assert.Equal(context.BatchId, Assert.Single(batches.Value!.Items).Id);
        Assert.Equal(0, restarted.Plc.InvocationCount);
        Assert.Equal(0, crashed.Plc.InvocationCount);
        Assert.Equal("Reject warnings: 3 total, 3 loaded. All loaded.", restarted.Warnings.Summary);
        Assert.All(replays, replay =>
        {
            Assert.Equal(ScanStatus.Red, replay.Status);
            Assert.Equal(DispatchStatus.NotDispatchedReplay, replay.Dispatch.Status);
        });
        Assert.Equal("DISPATCHING", await StateAsync(old[0].SourceEventId));
        Assert.Equal("PENDING", await StateAsync(old[1].SourceEventId));
        Assert.Equal("PENDING", await StateAsync(old[2].SourceEventId));
        Assert.Equal(
            abandonedAttempt,
            (await backend.GetAsync($"{Fake}/reject-requests/{old[0].SourceEventId}")).GetProperty("dispatch_attempt_id").GetGuid());
    }

    [PostgresFact]
    public async Task Warnings_are_paged_from_the_real_backend_with_total_loaded_and_more()
    {
        var (context, _) = await ArrangeAsync();
        var station = Station();
        var submitted = await Task.WhenAll(Enumerable.Range(0, 120).Select(i =>
            station.Api.SubmitScanAsync(station.Camera.EmitScan(context, $"SYN-W-{i}", 10m, 12), CancellationToken.None)));
        var before = await backend.CountsAsync();

        await station.Warnings.RefreshAsync(CancellationToken.None);
        var first = station.Warnings.Summary;
        await station.Warnings.LoadMoreAsync(CancellationToken.None);
        var second = station.Warnings.Summary;
        await station.Warnings.LoadMoreAsync(CancellationToken.None);
        await station.Warnings.LoadMoreAsync(CancellationToken.None);
        var items = station.Warnings.Items;
        await station.Warnings.RefreshAsync(CancellationToken.None);

        Assert.All(submitted, result => Assert.True(result.IsConfirmed));
        Assert.Equal("Reject warnings: 120 total, 50 loaded. MORE WARNINGS EXIST - use Load More.", first);
        Assert.Equal("Reject warnings: 120 total, 100 loaded. MORE WARNINGS EXIST - use Load More.", second);
        Assert.Equal(120, items.Count);
        Assert.Equal(120, items.Select(item => item.SourceEventId).Distinct().Count());
        Assert.Equal(items.OrderByDescending(item => item.CreatedAt).Select(item => item.CreatedAt), items.Select(item => item.CreatedAt));
        Assert.All(items, item => Assert.Equal((RejectState.Pending, RejectWarning.NotDispatched), (item.State, item.Warning)));
        Assert.Equal("Reject warnings: 120 total, 50 loaded. MORE WARNINGS EXIST - use Load More.", station.Warnings.Summary);
        // Reading changed nothing and dispatched nothing.
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Equal(before, await backend.CountsAsync());
    }
}

/// <summary>A real connection attempt to a loopback port where nothing listens. Needs no database.</summary>
public class UnreachableBackendTests
{
    [Fact]
    public async Task Backend_that_is_not_running_gives_unconfirmed_never_pass_and_no_driver_call()
    {
        int port;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            port = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        var station = FakeStation.Over(new SocketsHttpHandler(), retries: 1, baseAddress: new Uri($"http://127.0.0.1:{port}/"));
        var observation = station.Camera.EmitScan(new FakeTestContext(Guid.NewGuid(), null), "SYN-DOWN", 90m, 12);

        var outcome = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        await station.Warnings.RefreshAsync(CancellationToken.None);
        var row = ScanRow.From(outcome);

        Assert.Equal((ScanStatus.Unconfirmed, 2), (outcome.Status, outcome.Attempts));
        Assert.Equal("UNCONFIRMED", row.StatusText);
        Assert.False(station.Link.IsReachable);
        Assert.Equal("Backend is not reachable.", station.Link.LastFault!.Value.Message);
        Assert.Equal("Warnings NOT loaded. Backend is not reachable.", station.Warnings.Summary);
        Assert.Equal(0, station.Plc.InvocationCount);
    }
}
