using System.Net;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// When a RED result is dispatched: for the event being submitted now, newly
/// recorded or confirmed by the replay of its own lost answer, while its Reject
/// Request is PENDING. One FakePLC call per event at most, whatever is repeated.
/// </summary>
public class ReplayDispatchTests
{
    private const string Low = "\"LOW_SCORE\"";

    private static readonly FakeTestContext Context = new(Product, null);

    private static ScanObservation Observe(FakeStation station, string barcode = "SYN-RED") =>
        station.Camera.EmitScan(Context, barcode, 90m, 12);

    private static int Starts(RecordingHandler handler) => handler.To(HttpMethod.Post, "/dispatch-start").Count;

    /// <summary>
    /// A backend that wrongly answers every scan with a PENDING replay and
    /// authorises every start, behind a connection that loses the first answer.
    /// Only the once-only guard stands between it and a second call.
    /// </summary>
    private static RecordingHandler LossyAndPermissive() => new((request, number) =>
    {
        if (number == 1)
        {
            throw new HttpRequestException("synthetic: response lost");
        }

        return request.Is(HttpMethod.Post, "/scan-events")
            ? Response(HttpStatusCode.OK, Scan(request, "RED", Low, replayed: true, rejectState: "PENDING"))
            : RedBackend()(request, number);
    });

    [Fact]
    public async Task New_red_makes_one_authorised_call()
    {
        var backend = new StatefulBackend();
        var handler = backend.Handler();
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(Observe(station), CancellationToken.None);

        Assert.False(outcome.Response!.Replayed);
        Assert.Equal((DispatchStatus.Dispatched, true), (outcome.Dispatch.Status, outcome.Dispatch.BackendRecorded));
        Assert.Equal((1, 1), (Starts(handler), station.Plc.InvocationCount));
        Assert.Equal("DISPATCHED", backend.StateOf(outcome.Observation.SourceEventId));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Lost_scan_answer_then_the_replay_of_the_same_event_makes_one_call(int lost)
    {
        var backend = new StatefulBackend();
        var handler = backend.Handler(lostScanAnswers: lost);
        var station = FakeStation.Over(handler);
        var observation = Observe(station);

        var outcome = await station.Processor.ProcessAsync(observation, CancellationToken.None);

        var scans = handler.To(HttpMethod.Post, "/scan-events");
        Assert.Equal(lost + 1, scans.Count);
        // The same event with the same bytes every time: never a fresh observation.
        Assert.Single(scans.Select(request => request.Body).Distinct());
        Assert.Equal(observation.SourceEventId, EventIdOf(scans[0]));
        Assert.Equal((ScanStatus.Red, lost + 1), (outcome.Status, outcome.Attempts));
        Assert.True(outcome.Response!.Replayed);
        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Equal((1, 1), (Starts(handler), station.Plc.InvocationCount));
        Assert.Equal(observation.SourceEventId, Assert.Single(station.Plc.Calls).SourceEventId);
        Assert.Equal(backend.AttemptOf(observation.SourceEventId), outcome.Dispatch.AttemptId);
        Assert.Equal("DISPATCHED", backend.StateOf(observation.SourceEventId));
        var row = ScanRow.From(outcome);
        Assert.Contains("Replay", row.Detail);
        Assert.Contains("not a confirmed physical rejection", row.Dispatch);
    }

    [Fact]
    public async Task Scan_whose_outcome_stays_unknown_is_unconfirmed_and_calls_nothing()
    {
        var backend = new StatefulBackend();
        var handler = backend.Handler(lostScanAnswers: int.MaxValue);
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(Observe(station), CancellationToken.None);

        // The backend holds a PENDING request, but the client never learned the result.
        Assert.Equal("PENDING", backend.StateOf(outcome.Observation.SourceEventId));
        Assert.Equal((ScanStatus.Unconfirmed, 3), (outcome.Status, outcome.Attempts));
        Assert.Equal((0, 0), (Starts(handler), station.Plc.InvocationCount));
    }

    [Fact]
    public async Task Unknown_commit_outcome_dispatches_only_once_the_result_is_confirmed()
    {
        // 500 commit_outcome_unknown after a commit that did happen; the repetition confirms it.
        var backend = new StatefulBackend();
        var plc = new FakePlc();
        var callsWhenTheReplayWasAsked = -1;
        var handler = new RecordingHandler((request, number) =>
        {
            var response = backend.Respond(request);
            if (number == 1)
            {
                return Error(500, "commit_outcome_unknown");
            }

            if (number == 2)
            {
                callsWhenTheReplayWasAsked = plc.InvocationCount;
            }

            return response;
        });
        var station = FakeStation.Over(handler, plc: plc);

        var outcome = await station.Processor.ProcessAsync(Observe(station), CancellationToken.None);

        Assert.Equal(0, callsWhenTheReplayWasAsked);
        Assert.Equal((ScanStatus.Red, 2, true), (outcome.Status, outcome.Attempts, outcome.Response!.Replayed));
        Assert.Equal((1, 1), (Starts(handler), plc.InvocationCount));
    }

    [Fact]
    public async Task Repeated_replays_of_a_dispatched_event_make_no_further_call()
    {
        var backend = new StatefulBackend();
        var station = FakeStation.Over(backend.Handler(lostScanAnswers: 1));
        var observation = Observe(station);
        await station.Processor.ProcessAsync(observation, CancellationToken.None);

        // The same event again: answered at once, and once more after another lost answer.
        var directHandler = backend.Handler();
        var lossyHandler = backend.Handler(lostScanAnswers: 1);
        var direct = FakeStation.Over(directHandler, plc: station.Plc, guard: station.Guard);
        var lossy = FakeStation.Over(lossyHandler, plc: station.Plc, guard: station.Guard);
        var first = await direct.Processor.ProcessAsync(observation, CancellationToken.None);
        var second = await lossy.Processor.ProcessAsync(observation, CancellationToken.None);

        Assert.Equal(DispatchStatus.NotDispatchedReplay, first.Dispatch.Status);
        Assert.Equal((DispatchStatus.NotDispatchedNotPending, 2), (second.Dispatch.Status, second.Attempts));
        Assert.Equal(RejectState.Dispatched, second.Dispatch.BackendState);
        Assert.Equal((0, 0), (Starts(directHandler), Starts(lossyHandler)));
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task Replay_that_still_says_pending_after_the_call_cannot_cause_a_second_call()
    {
        var station = FakeStation.Over(LossyAndPermissive());
        var observation = Observe(station);

        var first = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        var again = FakeStation.Over(LossyAndPermissive(), plc: station.Plc, guard: station.Guard);
        var second = await again.Processor.ProcessAsync(observation, CancellationToken.None);

        Assert.Equal(DispatchStatus.Dispatched, first.Dispatch.Status);
        Assert.Equal((DispatchStatus.AlreadyHandled, false), (second.Dispatch.Status, second.Dispatch.DriverInvoked));
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_handling_of_the_same_replay_makes_one_call_at_most(bool backendAuthorisesEveryStart)
    {
        // Eight flows of one client process (one guard, one FakePLC) lose the
        // answer for the same event at the same time and all receive its replay.
        var backend = new StatefulBackend();
        var plc = new FakePlc { Delay = TimeSpan.FromMilliseconds(20) };
        var guard = new DispatchAttemptGuard();
        var stations = Enumerable.Range(0, 8)
            .Select(_ => FakeStation.Over(
                backendAuthorisesEveryStart ? LossyAndPermissive() : backend.Handler(lostScanAnswers: 1),
                plc: plc, guard: guard))
            .ToList();
        var observation = Observe(stations[0]);
        using var go = new ManualResetEventSlim();

        var tasks = stations.Select(station => Task.Run(async () =>
        {
            go.Wait();
            return await station.Processor.ProcessAsync(observation, CancellationToken.None);
        })).ToList();
        go.Set();
        var outcomes = await Task.WhenAll(tasks);

        Assert.All(outcomes, outcome => Assert.Equal((ScanStatus.Red, 2), (outcome.Status, outcome.Attempts)));
        Assert.Equal(1, plc.InvocationCount);
        var called = Assert.Single(outcomes, outcome => outcome.Dispatch.DriverInvoked);
        Assert.Equal(DispatchStatus.Dispatched, called.Dispatch.Status);
    }

    [Theory]
    [InlineData("DISPATCHING", 0)]
    [InlineData("DISPATCHED", 0)]
    [InlineData("DISPATCH_FAILED", 0)]
    [InlineData("UNCERTAIN", 0)]
    [InlineData("DISPATCHING", 1)]
    [InlineData("DISPATCHED", 1)]
    [InlineData("DISPATCH_FAILED", 1)]
    [InlineData("UNCERTAIN", 1)]
    public async Task Replay_of_an_event_that_already_has_a_dispatch_attempt_makes_no_call(string state, int lost)
    {
        var backend = new StatefulBackend();
        var earlier = FakeStation.Over(backend.Handler());
        var observation = Observe(earlier);
        await earlier.Processor.ProcessAsync(observation, CancellationToken.None);
        backend.Force(observation.SourceEventId, state);
        var attempt = backend.AttemptOf(observation.SourceEventId);
        var handler = backend.Handler(lostScanAnswers: lost);
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(observation, CancellationToken.None);

        Assert.Equal(ScanStatus.Red, outcome.Status);
        Assert.Equal(
            lost == 0 ? DispatchStatus.NotDispatchedReplay : DispatchStatus.NotDispatchedNotPending,
            outcome.Dispatch.Status);
        Assert.Equal((0, 0), (Starts(handler), station.Plc.InvocationCount));
        Assert.Equal((state, attempt), (backend.StateOf(observation.SourceEventId), backend.AttemptOf(observation.SourceEventId)));
        Assert.StartsWith(state, ScanRow.From(outcome).Dispatch);
    }

    [Fact]
    public async Task Restart_with_historical_pending_requests_makes_no_call()
    {
        var backend = new StatefulBackend();
        // The earlier run of the client: three RED scans whose dispatch never started.
        var before = FakeStation.Over(new RecordingHandler((request, _) => request.Is(HttpMethod.Post, "/dispatch-start")
            ? Error(503, "unavailable")
            : backend.Respond(request)));
        var old = new List<ScanObservation>();
        for (var i = 0; i < 3; i++)
        {
            old.Add(Observe(before, $"SYN-OLD-{i}"));
            await before.Processor.ProcessAsync(old[i], CancellationToken.None);
        }

        // The restarted client: new objects, an empty guard.
        var handler = backend.Handler();
        var restarted = FakeStation.Over(handler);
        await restarted.Warnings.RefreshAsync(CancellationToken.None);
        await restarted.Warnings.LoadMoreAsync(CancellationToken.None);
        await restarted.Warnings.RefreshAsync(CancellationToken.None);
        var replays = new List<ScanOutcome>();
        foreach (var observation in old)
        {
            replays.Add(await restarted.Processor.ProcessAsync(observation, CancellationToken.None));
        }

        Assert.Equal(3, restarted.Warnings.TotalCount);
        Assert.All(replays, replay => Assert.Equal(
            (ScanStatus.Red, DispatchStatus.NotDispatchedReplay, RejectState.Pending),
            (replay.Status, replay.Dispatch.Status, replay.Dispatch.BackendState!.Value)));
        Assert.All(old, observation => Assert.Equal("PENDING", backend.StateOf(observation.SourceEventId)));
        Assert.Equal((0, 0, 0), (Starts(handler), restarted.Plc.InvocationCount, before.Plc.InvocationCount));
        Assert.DoesNotContain(
            handler.Requests,
            request => request.Method != HttpMethod.Get && !request.Is(HttpMethod.Post, "/scan-events"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Pass_makes_no_call_also_when_confirmed_by_replay(int lost)
    {
        var backend = new StatefulBackend();
        var handler = backend.Handler(lostScanAnswers: lost);
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(Observe(station, "PASS-1"), CancellationToken.None);

        Assert.Equal((ScanStatus.Pass, lost == 1), (outcome.Status, outcome.Response!.Replayed));
        Assert.Equal(DispatchStatus.NotRequired, outcome.Dispatch.Status);
        Assert.Equal((0, 0), (Starts(handler), station.Plc.InvocationCount));
        Assert.Equal("", ScanRow.From(outcome).Dispatch);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task No_read_is_rejected_once_also_when_confirmed_by_replay(int lost)
    {
        var backend = new StatefulBackend();
        var handler = backend.Handler(lostScanAnswers: lost);
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(Observe(station, ""), CancellationToken.None);

        Assert.Equal((ScanStatus.NoRead, lost == 1), (outcome.Status, outcome.Response!.Replayed));
        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Equal((1, 1), (Starts(handler), station.Plc.InvocationCount));
    }

    [Theory]
    [InlineData("PASS")]
    [InlineData("NO_READ")]
    [InlineData("RED-OTHER-EVENT")]
    public async Task Contradictory_replay_after_a_lost_answer_is_unconfirmed_and_makes_no_call(string kind)
    {
        var handler = new RecordingHandler((request, number) =>
        {
            if (number == 1)
            {
                throw new HttpRequestException("synthetic: response lost");
            }

            if (!request.Is(HttpMethod.Post, "/scan-events"))
            {
                return RedBackend()(request, number);
            }

            // A PENDING Reject Request on a result that has none, or one that belongs to another event.
            var id = EventIdOf(request);
            var body = kind == "RED-OTHER-EVENT"
                ? Scan(request, "RED", Low, replayed: true).Replace(
                    "\"reject_request\":null",
                    $"\"reject_request\":{Reject(Guid.NewGuid(), "PENDING", barcode: "SYN-RED")}",
                    StringComparison.Ordinal)
                : Scan(request, kind, replayed: true).Replace(
                    "\"reject_request\":null",
                    $"\"reject_request\":{Reject(id, "PENDING", barcode: "SYN-RED")}",
                    StringComparison.Ordinal);
            return Response(HttpStatusCode.OK, body);
        });
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(Observe(station), CancellationToken.None);

        Assert.Equal((ScanStatus.Unconfirmed, true, 2), (outcome.Status, outcome.ProtocolFault, outcome.Attempts));
        Assert.Null(outcome.Response);
        Assert.Equal((0, 0), (Starts(handler), station.Plc.InvocationCount));
        Assert.Equal(ScanRowStatus.Unconfirmed, ScanRow.From(outcome).Status);
    }

    [Fact]
    public async Task New_scan_of_the_same_barcode_is_a_new_event_and_follows_the_normal_red_flow()
    {
        var backend = new StatefulBackend();
        var handler = backend.Handler();
        var station = FakeStation.Over(handler);

        var first = await station.Processor.ProcessAsync(Observe(station, "PASS-SAME"), CancellationToken.None);
        var second = await station.Processor.ProcessAsync(Observe(station, "PASS-SAME"), CancellationToken.None);

        Assert.NotEqual(first.Observation.SourceEventId, second.Observation.SourceEventId);
        Assert.Equal(ScanStatus.Pass, first.Status);
        // DUPLICATE is the backend's decision (here the stub's script), shown as received.
        Assert.Equal((ScanStatus.Red, false), (second.Status, second.Response!.Replayed));
        Assert.Equal("DUPLICATE", ScanRow.From(second).Reasons);
        Assert.Equal(DispatchStatus.Dispatched, second.Dispatch.Status);
        Assert.Equal((1, 1), (Starts(handler), station.Plc.InvocationCount));
        Assert.Equal(second.Observation.SourceEventId, Assert.Single(station.Plc.Calls).SourceEventId);
    }
}
