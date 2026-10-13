using System.Net;
using System.Text.Json;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

public class RejectDispatcherTests
{
    private static DispatchStartResponse Authorised(Guid eventId, Guid attempt) =>
        JsonSerializer.Deserialize<DispatchStartResponse>(
            Start(eventId, attempt),
            new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
            })!;

    /// <summary>A driver that yields before answering, to widen any race.</summary>
    private sealed class SlowDriver : IRejectDriver
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(5, cancellationToken);
            return DriverResult.Acknowledged;
        }
    }

    [Fact]
    public async Task Authorised_attempt_calls_the_driver_once_and_reports_what_the_adapter_said()
    {
        var handler = new RecordingHandler(RedBackend());
        var station = FakeStation.Over(handler);
        var eventId = Guid.NewGuid();

        var outcome = await station.Dispatcher.DispatchAsync(eventId, CancellationToken.None);

        Assert.Equal((DispatchStatus.Dispatched, true, true), (outcome.Status, outcome.DriverInvoked, outcome.BackendRecorded));
        Assert.Equal(RejectState.Dispatched, outcome.BackendState);
        var call = Assert.Single(station.Plc.Calls);
        Assert.Equal((eventId, outcome.AttemptId), (call.SourceEventId, call.AttemptId));
        // Authorisation first, then the call, then the report.
        Assert.Equal(["/dispatch-start", "/dispatch-result"], handler.Requests.Select(r => r.Path[r.Path.LastIndexOf('/')..]));
        Assert.Equal(outcome.AttemptId, AttemptOf(handler.Requests[0]));
        Assert.Equal(outcome.AttemptId, AttemptOf(handler.Requests[1]));
        Assert.True(station.Guard.IsConsumed(eventId, outcome.AttemptId!.Value));
    }

    [Fact]
    public async Task The_same_authorised_response_handled_twice_calls_the_driver_exactly_once()
    {
        var station = FakeStation.Over(new RecordingHandler(RedBackend()));
        var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());
        var response = Authorised(eventId, attempt);

        var first = await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, response, CancellationToken.None);
        var second = await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, response, CancellationToken.None);
        var third = await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, Authorised(eventId, attempt), CancellationToken.None);

        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal(DispatchStatus.Dispatched, first.Status);
        Assert.Equal((DispatchStatus.AlreadyHandled, false), (second.Status, second.DriverInvoked));
        Assert.Equal((DispatchStatus.AlreadyHandled, false), (third.Status, third.DriverInvoked));
    }

    [Fact]
    public async Task The_same_authorised_response_handled_concurrently_calls_the_driver_exactly_once()
    {
        // Many rounds, many handlers released together: one driver call per round, never two.
        const int rounds = 200;
        const int handlers = 32;
        var driver = new SlowDriver();
        var station = FakeStation.Over(new RecordingHandler(RedBackend()), driver: driver);

        for (var round = 0; round < rounds; round++)
        {
            var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());
            var response = Authorised(eventId, attempt);
            using var release = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, handlers).Select(_ => Task.Run(async () =>
            {
                release.Wait();
                return await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, response, CancellationToken.None);
            })).ToArray();
            release.Set();
            var outcomes = await Task.WhenAll(tasks);

            Assert.Equal(round + 1, driver.Calls);
            Assert.Single(outcomes, outcome => outcome.DriverInvoked);
            Assert.Equal(handlers - 1, outcomes.Count(outcome => outcome.Status == DispatchStatus.AlreadyHandled));
        }
    }

    [Fact]
    public async Task Concurrent_full_dispatches_of_one_event_call_the_driver_at_most_once()
    {
        // Each caller has its own attempt ID and the backend stub authorises them
        // all (the real backend would authorise one): the guard still allows one call.
        var driver = new SlowDriver();
        var station = FakeStation.Over(new RecordingHandler(RedBackend()), driver: driver);
        var eventId = Guid.NewGuid();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 24).Select(
            _ => Task.Run(() => station.Dispatcher.DispatchAsync(eventId, CancellationToken.None))));

        Assert.Equal(1, driver.Calls);
        Assert.Single(outcomes, outcome => outcome.DriverInvoked);
    }

    [Fact]
    public void Guard_gives_one_permission_per_event_and_attempt_and_never_a_second()
    {
        var guard = new DispatchAttemptGuard();
        var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());

        var wins = 0;
        Parallel.For(0, 10_000, _ =>
        {
            if (guard.TryConsume(eventId, attempt))
            {
                Interlocked.Increment(ref wins);
            }
        });

        Assert.Equal(1, wins);
        Assert.False(guard.TryConsume(eventId, attempt));
        // Another attempt for the same event is refused too; another event is independent.
        Assert.False(guard.TryConsume(eventId, Guid.NewGuid()));
        Assert.True(guard.TryConsume(Guid.NewGuid(), attempt));
        Assert.True(guard.IsConsumed(eventId, attempt));
        Assert.False(guard.IsConsumed(eventId, Guid.NewGuid()));
    }

    [Fact]
    public async Task Unknown_start_outcome_causes_no_driver_call_and_repeats_only_the_same_attempt()
    {
        var handler = new RecordingHandler((request, number) => (number % 3) switch
        {
            0 => Error(500, "commit_outcome_unknown"),
            1 => throw new HttpRequestException("synthetic: response lost"),
            _ => throw new TaskCanceledException("synthetic timeout"),
        });
        var station = FakeStation.Over(handler, retries: 2);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal((DispatchStatus.StartUnconfirmed, false), (outcome.Status, outcome.DriverInvoked));
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.True(request.Is(HttpMethod.Post, "/dispatch-start")));
        Assert.Single(handler.Requests.Select(AttemptOf).Distinct());
        // No result is reported for a call that was never made.
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-result"));
    }

    [Fact]
    public async Task Lost_start_response_is_resolved_by_repeating_the_same_attempt_and_calls_once()
    {
        var backend = RedBackend();
        var handler = new RecordingHandler((request, number) =>
            number == 1 ? throw new HttpRequestException("synthetic: response lost") : backend(request, number));
        var station = FakeStation.Over(handler);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(DispatchStatus.Dispatched, outcome.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        var starts = handler.To(HttpMethod.Post, "/dispatch-start");
        Assert.Equal(2, starts.Count);
        Assert.Equal(AttemptOf(starts[0]), AttemptOf(starts[1]));
    }

    [Theory]
    [InlineData(404, "not_found")]
    [InlineData(422, "validation_error")]
    [InlineData(409, "conflict")]
    public async Task Refused_start_causes_no_driver_call_and_no_retry(int status, string code)
    {
        var handler = new RecordingHandler((_, _) => Error(status, code));
        var station = FakeStation.Over(handler, retries: 5);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(DispatchStatus.StartRefused, outcome.Status);
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Single(handler.Requests);
    }

    [Theory]
    // authorised, state, attempt recorded by the backend is ours
    [InlineData(false, "DISPATCHING", false)]
    [InlineData(false, "DISPATCHED", false)]
    [InlineData(false, "UNCERTAIN", true)]
    [InlineData(false, "PENDING", true)]
    // Contradictory answers are not an authorisation either.
    [InlineData(true, "DISPATCHING", false)]
    [InlineData(true, "DISPATCHED", true)]
    [InlineData(true, "PENDING", true)]
    public async Task Anything_but_a_clear_authorisation_for_this_attempt_causes_no_driver_call(
        bool authorised, string state, bool ownAttempt)
    {
        var handler = new RecordingHandler((request, _) => Response(
            HttpStatusCode.OK,
            Start(EventIdInPath(request), AttemptOf(request), authorised, state, ownAttempt ? null : Guid.NewGuid())));
        var station = FakeStation.Over(handler);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal((DispatchStatus.NotAuthorised, false), (outcome.Status, outcome.DriverInvoked));
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Authorisation_for_another_event_causes_no_driver_call()
    {
        var station = FakeStation.Over(new RecordingHandler(RedBackend()));
        var attempt = Guid.NewGuid();

        var outcome = await station.Dispatcher.HandleAuthorisationAsync(
            Guid.NewGuid(), attempt, Authorised(Guid.NewGuid(), attempt), CancellationToken.None);

        Assert.Equal(DispatchStatus.NotAuthorised, outcome.Status);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task Adapter_failure_is_reported_as_dispatch_failed_and_is_not_resent()
    {
        var handler = new RecordingHandler(RedBackend());
        var station = FakeStation.Over(handler);
        station.Plc.Behaviour = FakePlcBehaviour.Failure;

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal((DispatchStatus.DispatchFailed, RejectState.DispatchFailed), (outcome.Status, outcome.BackendState));
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal("DISPATCH_FAILED", Assert.Single(handler.To(HttpMethod.Post, "/dispatch-result")).Json.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Adapter_timeout_is_reported_as_uncertain_and_the_driver_is_not_called_again()
    {
        var handler = new RecordingHandler(RedBackend());
        var station = FakeStation.Over(handler);
        station.Plc.Behaviour = FakePlcBehaviour.Timeout;
        station.Plc.Delay = TimeSpan.FromMilliseconds(20);
        var eventId = Guid.NewGuid();

        var outcome = await station.Dispatcher.DispatchAsync(eventId, CancellationToken.None);
        // Later handling of the same answer, and a new dispatch of the same event, change nothing.
        var again = await station.Dispatcher.HandleAuthorisationAsync(
            eventId, outcome.AttemptId!.Value, Authorised(eventId, outcome.AttemptId.Value), CancellationToken.None);
        var anew = await station.Dispatcher.DispatchAsync(eventId, CancellationToken.None);

        Assert.Equal((DispatchStatus.Uncertain, true, true), (outcome.Status, outcome.DriverInvoked, outcome.BackendRecorded));
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.False(again.DriverInvoked);
        Assert.False(anew.DriverInvoked);
        Assert.Equal("UNCERTAIN", handler.To(HttpMethod.Post, "/dispatch-result")[0].Json.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Driver_that_says_uncertain_or_throws_anything_is_uncertain()
    {
        foreach (var driver in new IRejectDriver[]
                 {
                     new ScriptedDriver(() => Task.FromResult(DriverResult.Uncertain)),
                     new ScriptedDriver(() => throw new InvalidOperationException("synthetic")),
                     new ScriptedDriver(() => Task.FromResult((DriverResult)99)),
                 })
        {
            var handler = new RecordingHandler(RedBackend());

            var outcome = await FakeStation.Over(handler, driver: driver).Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

            Assert.Equal(DispatchStatus.Uncertain, outcome.Status);
            Assert.Equal(1, ((ScriptedDriver)driver).Calls);
            Assert.Equal("UNCERTAIN", Assert.Single(handler.To(HttpMethod.Post, "/dispatch-result")).Json.GetProperty("outcome").GetString());
        }
    }

    [Fact]
    public async Task Lost_result_response_repeats_the_report_and_never_the_driver_call()
    {
        var backend = RedBackend();
        var handler = new RecordingHandler((request, number) =>
            request.Is(HttpMethod.Post, "/dispatch-result") && number < 4
                ? throw new HttpRequestException("synthetic: response lost")
                : backend(request, number));
        var station = FakeStation.Over(handler, retries: 2);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal((DispatchStatus.Dispatched, true, true), (outcome.Status, outcome.DriverInvoked, outcome.BackendRecorded));
        Assert.Equal(1, station.Plc.InvocationCount);
        var reports = handler.To(HttpMethod.Post, "/dispatch-result");
        Assert.Equal(3, reports.Count);
        Assert.Single(reports.Select(report => report.Body).Distinct());
    }

    [Fact]
    public async Task Result_that_is_never_confirmed_leaves_one_call_and_says_the_record_is_unconfirmed()
    {
        var backend = RedBackend();
        var handler = new RecordingHandler((request, number) =>
            request.Is(HttpMethod.Post, "/dispatch-result") ? Error(503, "service_unavailable") : backend(request, number));
        var station = FakeStation.Over(handler, retries: 2);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal((DispatchStatus.Dispatched, true, false), (outcome.Status, outcome.DriverInvoked, outcome.BackendRecorded));
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal(3, handler.To(HttpMethod.Post, "/dispatch-result").Count);
        Assert.Contains("Backend record NOT confirmed", Presentation.ScanRow.DispatchText(outcome));
    }

    [Fact]
    public async Task Refused_result_does_not_lead_to_another_driver_call()
    {
        var backend = RedBackend();
        var handler = new RecordingHandler((request, number) =>
            request.Is(HttpMethod.Post, "/dispatch-result") ? Error(409, "dispatch_result_conflict") : backend(request, number));
        var station = FakeStation.Over(handler, retries: 5);

        var outcome = await station.Dispatcher.DispatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.False(outcome.BackendRecorded);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Single(handler.To(HttpMethod.Post, "/dispatch-result"));
    }

    [Fact]
    public async Task Closing_during_the_driver_call_leaves_one_call_and_an_uncertain_outcome()
    {
        var station = FakeStation.Over(new RecordingHandler(RedBackend()));
        station.Plc.Delay = TimeSpan.FromSeconds(30);
        using var closing = new CancellationTokenSource();
        var eventId = Guid.NewGuid();

        var running = station.Dispatcher.DispatchAsync(eventId, closing.Token);
        while (station.Plc.InvocationCount == 0)
        {
            await Task.Delay(5);
        }

        closing.Cancel();
        var outcome = await running;

        Assert.Equal((DispatchStatus.Uncertain, true, false), (outcome.Status, outcome.DriverInvoked, outcome.BackendRecorded));
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task FakePlc_outcomes_and_delay_are_configurable_and_every_call_is_counted()
    {
        var plc = new FakePlc();
        var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());

        var success = await plc.SendRejectAsync(eventId, attempt, CancellationToken.None);
        plc.Behaviour = FakePlcBehaviour.Failure;
        plc.Delay = TimeSpan.FromMilliseconds(60);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var failure = await plc.SendRejectAsync(eventId, attempt, CancellationToken.None);
        started.Stop();
        plc.Behaviour = FakePlcBehaviour.Timeout;
        plc.Delay = TimeSpan.Zero;
        await Assert.ThrowsAsync<TimeoutException>(() => plc.SendRejectAsync(eventId, attempt, CancellationToken.None));

        Assert.Equal((DriverResult.Acknowledged, DriverResult.Failed), (success, failure));
        Assert.True(started.ElapsedMilliseconds >= 40);
        Assert.Equal(3, plc.InvocationCount);
        Assert.Equal(
            [FakePlcBehaviour.Success, FakePlcBehaviour.Failure, FakePlcBehaviour.Timeout],
            plc.Calls.Select(call => call.Behaviour));
        Assert.Throws<ArgumentOutOfRangeException>(() => plc.Delay = TimeSpan.FromSeconds(-1));
    }

    private sealed class ScriptedDriver(Func<Task<DriverResult>> respond) : IRejectDriver
    {
        public int Calls { get; private set; }

        public Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken)
        {
            Calls++;
            return respond();
        }
    }
}
