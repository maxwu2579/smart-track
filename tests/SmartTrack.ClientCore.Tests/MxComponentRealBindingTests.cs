using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The MX Component binding round (stage A, Fake testing only): the STA worker and real COM
/// mechanics with a Windows system class (not MX Component), the honest "not installed" path,
/// the write gates (off by default), the uncertain-write interlock, the Reject time window, the
/// simulated M420 relay (held ON, delayed reset, never reset), lost replies and late answers,
/// crash and restart, report failures, and no write of 0 anywhere. No MX Component, no PLC.
/// </summary>
public class MxComponentRealBindingTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>A test clock: the wall clock and the monotonic clock advance together unless told otherwise.</summary>
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private long _ticks = 1_000_000_000;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by)
        {
            _now += by;
            _ticks += by.Ticks;
        }

        /// <summary>A system clock change: the wall clock jumps, the monotonic clock does not.</summary>
        public void JumpWallClock(TimeSpan by) => _now += by;
    }

    /// <summary>Every write condition met. The window is a test value, not a factory value.</summary>
    private static PlcOptions Enabled(int timeoutSeconds = 1, int windowMilliseconds = 60000) => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = 1, RejectDevice = "M420",
        RejectSignalBehaviour = PlcOptions.SignalOnOnly, FieldInterfaceConfirmed = true,
        RejectTimeWindowMilliseconds = windowMilliseconds, OperationTimeoutSeconds = timeoutSeconds,
    };

    private static SimulatedPlcRelay Relay(SimulatedPlcReset reset = SimulatedPlcReset.AfterDelay, TimeSpan? delay = null, TimeProvider? time = null) =>
        new("M420", reset, delay ?? TimeSpan.Zero, time);

    private static MxComponentRejectDriver Driver(IMxComponentSessionFactory factory, PlcOptions? options = null, RejectInterlock? interlock = null) =>
        new(Options.Create(options ?? Enabled()), factory, NullLogger<MxComponentRejectDriver>.Instance, interlock);

    private static Task<DriverResult> Send(MxComponentRejectDriver driver) => driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None);

    private static async Task Eventually(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "condition not reached in time");
            await Task.Delay(20);
        }
    }

    private static async Task<FakeStation> RunningStationAsync(ConsoleBackend backend, IRejectDriver driver, string? stateDirectory = null)
    {
        var plant = backend.AddFactory("F" + Guid.NewGuid().ToString("N")[..6]);
        var product = backend.AddProduct(plant, "P-50-12");
        var batch = backend.AddBatch(plant, "B1");
        var station = FakeStation.Over(backend, driver: driver, stateDirectory: stateDirectory);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        if (station.Console.Factory?.Id != plant)
        {
            Assert.True((await station.Console.SelectFactoryAsync(plant, None)).Ok);
        }

        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        return station;
    }

    // --- write gates: off by default --------------------------------------------------------------

    [Fact]
    public async Task Real_writes_are_off_by_default_and_every_missing_condition_blocks_without_opening_anything()
    {
        Assert.NotNull(new PlcOptions().WriteBlockReason);
        Assert.Null(Enabled().WriteBlockReason);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartTrack:Environment"] = "Development", ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
            ["SmartTrack:StateDirectory"] = FakeStation.NewStateDirectory(),
        }).Build();
        using (var provider = new ServiceCollection().AddLogging().AddSmartTrackClientCore(configuration).BuildServiceProvider())
        {
            Assert.IsType<FakePlc>(provider.GetRequiredService<IRejectDriver>());
        }

        var missing = new (string What, Action<PlcOptions> Unset)[]
        {
            ("approval", o => o.RealDeviceWriteApproved = false),
            ("signal behaviour", o => o.RejectSignalBehaviour = PlcOptions.SignalUnconfirmed),
            ("field interface", o => o.FieldInterfaceConfirmed = false),
            ("time window", o => o.RejectTimeWindowMilliseconds = 0),
            ("device", o => o.RejectDevice = ""),
            ("station", o => o.LogicalStationNumber = -1),
        };
        foreach (var (what, unset) in missing)
        {
            var options = Enabled();
            unset(options);
            var factory = new SimulatedMxComponentFactory(Relay());
            using var driver = Driver(factory, options);

            Assert.NotNull(options.WriteBlockReason);
            await driver.PrepareAsync(None);
            Assert.Equal(DriverResult.Failed, await Send(driver));
            Assert.True(factory.Sessions.Count == 0, what);   // nothing created, opened or written
            Assert.Empty(factory.Relay.Writes);
        }
    }

    // --- STA worker and real COM mechanics -------------------------------------------------------

    [Fact]
    public async Task The_sta_worker_runs_every_item_on_one_sta_thread_one_at_a_time_and_a_hung_item_blocks_the_next()
    {
        using var worker = new StaComWorker("test STA");
        var threads = new ConcurrentBag<(int Thread, ApartmentState Apartment)>();
        var running = 0;
        var maxRunning = 0;

        var items = Enumerable.Range(0, 40).Select(i => Task.Run(() => worker.InvokeAsync(() =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            threads.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));
            Thread.Sleep(1);
            Interlocked.Decrement(ref running);
            return i;
        }))).ToArray();
        await Task.WhenAll(items);

        Assert.Equal(1, maxRunning);
        Assert.Single(threads.Select(t => t.Thread).Distinct());
        Assert.Equal(worker.ManagedThreadId, threads.First().Thread);
        if (OperatingSystem.IsWindows())
        {
            Assert.All(threads, t => Assert.Equal(ApartmentState.STA, t.Apartment));
        }

        // A caller that stops waiting does not cancel the item: the next item waits until it returns.
        using var release = new ManualResetEventSlim(false);
        var hung = worker.InvokeAsync(() => release.Wait(TimeSpan.FromSeconds(30)));
        var next = worker.InvokeAsync(() => 1);
        Assert.False(await Task.WhenAny(next, Task.Delay(300)) == next);
        release.Set();
        Assert.True(await hung);
        Assert.Equal(1, await next);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Real_com_mechanics_with_a_windows_system_class_create_call_and_release_on_the_sta_thread()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Generic COM mechanics only (a Windows system class), NOT MX Component.
        using var worker = new StaComWorker("test STA");
        var dictionary = StaComObject.Create(worker, "Scripting.Dictionary");

        Assert.Equal(worker.ManagedThreadId, dictionary.OwnerThreadId);
        dictionary.Call("Add", "M420", 1);
        Assert.Equal(1, Convert.ToInt32(dictionary.Get("Count"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.ThrowsAny<Exception>(() => dictionary.Call("NoSuchMember"));
        dictionary.Dispose();
        dictionary.Dispose();   // idempotent
        Assert.Throws<ObjectDisposedException>(() => dictionary.Get("Count"));
        Assert.ThrowsAny<Exception>(() => StaComObject.Create(worker, "SmartTrack.NoSuchClass.ForTests"));
    }

    [Fact]
    public void Without_mx_component_installed_the_real_factory_says_unavailable_and_creates_nothing()
    {
        using var factory = new ComMxComponentSessionFactory(new WindowsComRegistrationSource());
        var status = factory.Probe();
        if (status.Registered)
        {
            return;   // a PC with MX Component: stage B, not this test
        }

        Assert.False(factory.IsAvailable(out var reason));
        Assert.StartsWith("MX Component unavailable", reason);
        Assert.Null(factory.TryCreate(1, out var why));
        Assert.StartsWith("MX Component unavailable", why);
    }

    // --- open failures, lost replies, late answers ----------------------------------------------------

    [Fact]
    public async Task An_open_that_fails_or_throws_writes_nothing_and_does_not_latch()
    {
        foreach (var configure in new Action<SimulatedMxComponentSession>[] { s => s.OpenResult = 0x01808201, s => s.OpenThrows = true })
        {
            var factory = new SimulatedMxComponentFactory(Relay(), (session, _) => configure(session));
            using var driver = Driver(factory);

            Assert.Equal(DriverResult.Failed, await Send(driver));
            Assert.Empty(factory.Relay.Writes);
            Assert.False(driver.Interlock.IsLatched);
            Assert.Equal(["Open", "Close", "Dispose"], factory.Sessions[0].Calls);
        }
    }

    [Fact]
    public async Task A_write_applied_but_with_its_reply_lost_is_uncertain_latches_and_is_never_resent()
    {
        var factory = new SimulatedMxComponentFactory(Relay(SimulatedPlcReset.Never), (session, index) =>
            session.Write = index == 0 ? SimulatedWrite.AppliedReplyLost : SimulatedWrite.Normal);
        using var driver = Driver(factory);

        Assert.Equal(DriverResult.Uncertain, await Send(driver));

        Assert.True(factory.Relay.IsOn);   // the PLC did receive it: UNCERTAIN, not FAILED
        Assert.True(driver.Interlock.IsLatched);
        Assert.Equal(DriverResult.Failed, await Send(driver));
        Assert.Equal(DriverResult.Failed, await Send(driver));
        Assert.Single(factory.Relay.Writes);
        Assert.Single(factory.Sessions);   // not even reopened while latched
    }

    [Fact]
    public async Task A_late_answer_after_the_timeout_stays_uncertain_and_no_second_write_starts()
    {
        var factory = new SimulatedMxComponentFactory(Relay(SimulatedPlcReset.Never), (session, _) => session.Write = SimulatedWrite.AppliedLateAnswer);
        using var driver = Driver(factory, Enabled(timeoutSeconds: 1));

        Assert.Equal(DriverResult.Uncertain, await Send(driver));
        var session = factory.Sessions[0];
        Assert.Equal(DriverResult.Failed, await Send(driver));   // still running and latched: nothing new

        session.Release.Set();   // the late answer
        await Eventually(() => session.Disposed);

        Assert.Equal(DriverResult.Failed, await Send(driver));
        Assert.Single(factory.Relay.Writes);
        Assert.Equal(["Open", "SetDevice M420=1", "Close", "Dispose"], session.Calls);
    }

    // --- interlock persistence and manual recovery --------------------------------------------------

    [Fact]
    public async Task The_interlock_survives_a_restart_an_unreadable_record_counts_as_latched_and_resume_replays_nothing()
    {
        var file = Path.Combine(FakeStation.NewStateDirectory(), RejectInterlock.FileName);
        var relay = Relay();
        var failing = new SimulatedMxComponentFactory(relay, (session, _) => session.Write = SimulatedWrite.ErrorCode);
        using (var first = Driver(failing, interlock: new RejectInterlock(file)))
        {
            Assert.Equal(DriverResult.Uncertain, await Send(first));
        }

        Assert.True(File.Exists(file));

        // "Restart": a new interlock and driver over the same record.
        var factory = new SimulatedMxComponentFactory(relay);
        var interlock = new RejectInterlock(file);
        using var restarted = Driver(factory, interlock: interlock);
        Assert.True(interlock.IsLatched);
        Assert.Contains("BLOCKED", interlock.State.Reason);
        await restarted.PrepareAsync(None);
        Assert.Equal(DriverResult.Failed, await Send(restarted));
        Assert.Empty(factory.Sessions);

        Assert.Null(restarted.ResumeAfterUncertain());
        Assert.False(File.Exists(file));
        Assert.Empty(factory.Sessions);   // resuming opened and wrote nothing
        Assert.Empty(relay.Writes);

        Assert.Equal(DriverResult.Acknowledged, await Send(restarted));
        Assert.Single(relay.Writes);

        await File.WriteAllTextAsync(file, "{ not json");
        Assert.True(new RejectInterlock(file).IsLatched);
    }

    // --- the simulated PLC side: held ON, delayed reset, never reset ---------------------------------

    [Fact]
    public async Task The_simulated_relay_shows_that_an_acknowledged_write_is_not_a_physical_reject()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);

        // Never reset: the second Reject finds M420 still ON. Both are DISPATCHED, but only one edge exists.
        var held = new SimulatedMxComponentFactory(Relay(SimulatedPlcReset.Never, time: time));
        using (var driver = Driver(held))
        {
            Assert.Equal(DriverResult.Acknowledged, await Send(driver));
            Assert.Equal(DriverResult.Acknowledged, await Send(driver));
        }

        Assert.Equal(1, held.Relay.RisingEdges);
        Assert.Equal(1, held.Relay.WritesWhileOn);
        Assert.True(held.Relay.IsOn);

        // Delayed reset: a second Reject inside the reset delay is lost; one after it is a new edge.
        var delayed = new SimulatedMxComponentFactory(Relay(SimulatedPlcReset.AfterDelay, TimeSpan.FromMilliseconds(500), time));
        using (var driver = Driver(delayed))
        {
            Assert.Equal(DriverResult.Acknowledged, await Send(driver));
            time.Advance(TimeSpan.FromMilliseconds(200));
            Assert.Equal(DriverResult.Acknowledged, await Send(driver));
            time.Advance(TimeSpan.FromMilliseconds(400));
            Assert.False(delayed.Relay.IsOn);
            Assert.Equal(DriverResult.Acknowledged, await Send(driver));
        }

        Assert.Equal(2, delayed.Relay.RisingEdges);
        Assert.Equal(1, delayed.Relay.WritesWhileOn);
        Assert.Equal(1, delayed.Relay.ResetsByPlc);
        Assert.All(delayed.Relay.Writes, w => Assert.Equal(("M420", 1), w));
    }

    // --- through the dispatcher and the scan flow ---------------------------------------------------

    [Fact]
    public async Task Pass_never_reaches_the_device_and_each_red_and_no_read_event_is_written_once()
    {
        var factory = new SimulatedMxComponentFactory(Relay());
        using var driver = Driver(factory);
        var backend = new ConsoleBackend();
        var station = await RunningStationAsync(backend, driver);

        var statuses = new List<(ScanStatus, DispatchStatus)>();
        foreach (var line in new[] { "OCR=PASS-1;Score=90;Count=12", "OCR=;Score=0;Count=0", "OCR=SYN-RED;Score=10;Count=12", "OCR=PASS-1;Score=95;Count=12" })
        {
            var result = await station.Console.ProcessAsync(station.Console.EmitFrame(line)!.Scan!, None);
            statuses.Add((result.Outcome.Status, result.Outcome.Dispatch.Status));
        }

        Assert.Equal(
            [(ScanStatus.Pass, DispatchStatus.NotRequired), (ScanStatus.NoRead, DispatchStatus.Dispatched),
             (ScanStatus.Red, DispatchStatus.Dispatched), (ScanStatus.Red, DispatchStatus.Dispatched)],
            statuses);
        Assert.Equal(3, factory.Relay.Writes.Count);
        Assert.Single(factory.Sessions);   // the station stays open between Rejects
    }

    [Fact]
    public async Task The_same_authorisation_repeated_or_concurrent_writes_once()
    {
        var factory = new SimulatedMxComponentFactory(Relay());
        using var driver = Driver(factory);
        var station = FakeStation.Over(new RecordingHandler(RedBackend()), driver: driver);
        var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());
        var response = System.Text.Json.JsonSerializer.Deserialize<Api.DispatchStartResponse>(
            Start(eventId, attempt),
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.SnakeCaseUpper) },
            })!;
        using var go = new ManualResetEventSlim(false);

        var concurrent = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            go.Wait();
            return await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, response, None);
        })).ToArray();
        go.Set();
        var outcomes = await Task.WhenAll(concurrent);
        var repeated = await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, response, None);

        Assert.Single(factory.Relay.Writes);
        Assert.Single(outcomes, o => o.DriverInvoked);
        Assert.Equal(DispatchStatus.AlreadyHandled, repeated.Status);
    }

    [Fact]
    public async Task A_lost_authorisation_answer_and_a_restart_write_nothing()
    {
        var state = FakeStation.NewStateDirectory();
        var relay = Relay();
        var backend = new ConsoleBackend();
        // The backend records the authorisation (DISPATCHING), then the answer is lost: as if the client crashed there.
        backend.After = request =>
            request.Path.EndsWith("/dispatch-start", StringComparison.Ordinal)
                ? throw new HttpRequestException("synthetic: answer lost")
                : Task.CompletedTask;
        using var firstDriver = Driver(new SimulatedMxComponentFactory(relay));
        var first = await RunningStationAsync(backend, firstDriver, state);
        var scan = first.Console.EmitFrame("OCR=SYN-CRASH;Score=10;Count=12")!.Scan!;

        var result = await first.Console.ProcessAsync(scan, None);
        Assert.Equal(DispatchStatus.StartUnconfirmed, result.Outcome.Dispatch.Status);
        first.Exit();

        // Restart: a new client over the same state folder and backend. Nothing is dispatched at start-up,
        // from the warning list, or by submitting the same event again.
        backend.After = null;
        var factory = new SimulatedMxComponentFactory(relay);
        using var secondDriver = Driver(factory);
        var second = FakeStation.Over(backend, driver: secondDriver, stateDirectory: state);
        await second.Warnings.RefreshAsync(None);
        var replay = await second.Processor.ProcessAsync(scan.Observation, None);

        // The backend answers the replay with the request already DISPATCHING: never dispatched again.
        Assert.Contains(replay.Dispatch.Status, new[] { DispatchStatus.NotDispatchedReplay, DispatchStatus.NotDispatchedNotPending });
        Assert.False(replay.Dispatch.DriverInvoked);
        Assert.Empty(relay.Writes);
        Assert.Empty(factory.Sessions);
    }

    [Fact]
    public async Task A_failed_report_after_the_write_is_retried_as_a_report_and_never_as_a_second_write()
    {
        var factory = new SimulatedMxComponentFactory(Relay());
        using var driver = Driver(factory);
        var calls = new List<string>();
        var handler = new RecordingHandler((request, _) =>
        {
            lock (calls) { calls.Add(request.Path); }
            return request.Is(HttpMethod.Post, "/dispatch-result")
                ? throw new HttpRequestException("synthetic: report lost")
                : RedBackend()(request, 0);
        });
        var station = FakeStation.Over(handler, driver: driver);

        var outcome = await station.Dispatcher.DispatchAsync(
            Guid.NewGuid(), new ScanCapture(DateTimeOffset.UtcNow, TimeProvider.System.GetTimestamp()), None);

        Assert.Equal(DispatchStatus.Dispatched, outcome.Status);
        Assert.False(outcome.BackendRecorded);
        Assert.True(calls.Count(p => p.EndsWith("/dispatch-result", StringComparison.Ordinal)) > 1);   // the report was repeated
        Assert.Single(factory.Relay.Writes);   // the write was not
    }

    // --- the Reject time window ------------------------------------------------------------------------

    [Fact]
    public async Task A_scan_older_than_the_time_window_is_never_written_before_or_after_authorisation()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var factory = new SimulatedMxComponentFactory(Relay());
        using var driver = Driver(factory, Enabled(windowMilliseconds: 500));
        var handler = new RecordingHandler(RedBackend());
        var api = FakeStation.Over(handler).Api;
        var dispatcher = new RejectDispatcher(api, driver, new DispatchAttemptGuard(), NullLogger<RejectDispatcher>.Instance, time);

        // Already too old: no authorisation is asked for and the driver is not called.
        var late = await dispatcher.DispatchAsync(
            Guid.NewGuid(), new ScanCapture(time.GetUtcNow(), time.GetTimestamp() - TimeSpan.FromMilliseconds(501).Ticks), None);
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, late.Status);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/dispatch-start", StringComparison.Ordinal));

        // Within the window: written once.
        var fresh = await dispatcher.DispatchAsync(
            Guid.NewGuid(), new ScanCapture(time.GetUtcNow(), time.GetTimestamp() - TimeSpan.FromMilliseconds(100).Ticks), None);
        Assert.Equal(DispatchStatus.Dispatched, fresh.Status);
        Assert.Single(factory.Relay.Writes);

        // The window passes while waiting for the authorisation: authorised, but nothing is written.
        var slowHandler = new RecordingHandler((request, attempt) =>
        {
            if (request.Is(HttpMethod.Post, "/dispatch-start"))
            {
                time.Advance(TimeSpan.FromSeconds(1));
            }

            return RedBackend()(request, attempt);
        });
        var slow = new RejectDispatcher(FakeStation.Over(slowHandler).Api, driver, new DispatchAttemptGuard(), NullLogger<RejectDispatcher>.Instance, time);
        var stalled = await slow.DispatchAsync(Guid.NewGuid(), new ScanCapture(time.GetUtcNow(), time.GetTimestamp()), None);
        Assert.Equal(DispatchStatus.DispatchFailed, stalled.Status);
        Assert.False(stalled.DriverInvoked);
        Assert.Single(factory.Relay.Writes);
        var report = slowHandler.Requests.Single(r => r.Path.EndsWith("/dispatch-result", StringComparison.Ordinal));
        Assert.Equal("DISPATCH_FAILED", report.Json.GetProperty("outcome").GetString());
    }

    // --- the whole lifecycle: ON only, M420 only ------------------------------------------------------

    [Fact]
    public async Task Prepare_opens_without_writing_and_no_lifecycle_path_ever_writes_zero_or_another_device()
    {
        var factory = new SimulatedMxComponentFactory(Relay());
        var driver = Driver(factory);

        await driver.PrepareAsync(None);
        Assert.Equal(["Open"], factory.Sessions[0].Calls);   // opened, nothing written
        Assert.Empty(factory.Relay.Writes);

        Assert.Equal(DriverResult.Acknowledged, await Send(driver));   // same session, no second Open
        Assert.Single(factory.Sessions);

        // An uncertain write resets the session (Close only) and latches; resume; a new session writes again.
        factory.Sessions[0].Write = SimulatedWrite.ErrorCode;
        Assert.Equal(DriverResult.Uncertain, await Send(driver));
        await Eventually(() => driver.ResumeAfterUncertain() is null);   // refused until the off-path clean-up has ended
        await driver.PrepareAsync(None);
        Assert.Equal(DriverResult.Acknowledged, await Send(driver));
        driver.Dispose();
        driver.Dispose();
        Assert.Equal(DriverResult.Failed, await Send(driver));

        Assert.All(factory.Relay.Writes, w => Assert.Equal(("M420", 1), w));
        var all = factory.Sessions.SelectMany(s => s.Calls).ToList();
        Assert.DoesNotContain(all, c => c.EndsWith("=0", StringComparison.Ordinal));
        Assert.All(all.Where(c => c.StartsWith("SetDevice", StringComparison.Ordinal)), c => Assert.Equal("SetDevice M420=1", c));
        Assert.All(factory.Sessions, s => Assert.True(s.Disposed));
    }
}
