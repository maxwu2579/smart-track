using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The manual PLC test of Settings › PLC (one SetDevice(M bit, 1) through the production MX Component driver), with the
/// simulated MX Component session and relay only: input rules, the confirmed snapshot being what is written, the gates,
/// the shared device gate and Console reservation, outcomes for error codes, exceptions, time-outs and cancellation, no
/// write of 0, no retry, no backend traffic, the local test log, and a caller that is never blocked. No PLC, no MX Component.
/// </summary>
public class PlcManualTestTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>Every test condition met; deliberately without a Reject time window (not a test condition).</summary>
    private static PlcOptions Enabled(int timeoutSeconds = 5) => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = 1, RejectDevice = "M420",
        RejectSignalBehaviour = PlcOptions.SignalOnOnly, FieldInterfaceConfirmed = true, RejectTimeWindowMilliseconds = 0,
        OperationTimeoutSeconds = timeoutSeconds,
    };

    /// <summary>The objects as the client wires them, over a backend that answers nothing and records every request.</summary>
    private sealed class Rig
    {
        public Rig(PlcOptions? options = null, IMxComponentSessionFactory? factory = null, RejectInterlock? interlock = null,
            Action<SimulatedMxComponentSession, int>? configure = null)
        {
            Options = options ?? Enabled();
            Relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.Never, TimeSpan.Zero);
            Simulated = new SimulatedMxComponentFactory(Relay, configure);
            Stations = new RecordingFactory(factory ?? Simulated);
            Interlock = interlock ?? new RejectInterlock();
            Driver = new MxComponentRejectDriver(
                Microsoft.Extensions.Options.Options.Create(Options), Stations, NullLogger<MxComponentRejectDriver>.Instance, Interlock);
            Handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            Station = FakeStation.Over(Handler, driver: Driver);
            Test = new PlcManualTest(
                Microsoft.Extensions.Options.Options.Create(Options), Driver, Stations, Station.Console, Station.StateDirectory,
                TimeProvider.System, NullLogger<PlcManualTest>.Instance);
        }

        public PlcOptions Options { get; }
        public SimulatedPlcRelay Relay { get; }
        public SimulatedMxComponentFactory Simulated { get; }
        public RecordingFactory Stations { get; }
        public RejectInterlock Interlock { get; }
        public MxComponentRejectDriver Driver { get; }
        public RecordingHandler Handler { get; }
        public FakeStation Station { get; }
        public PlcManualTest Test { get; }

        public string LogPath => Test.LogPath!;
    }

    /// <summary>Records the logical station of every session asked for.</summary>
    private sealed class RecordingFactory(IMxComponentSessionFactory inner) : IMxComponentSessionFactory
    {
        private readonly List<int> _stations = [];

        public IReadOnlyList<int> Stations { get { lock (_stations) { return [.. _stations]; } } }

        public bool IsAvailable(out string unavailableReason) => inner.IsAvailable(out unavailableReason);

        public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
        {
            lock (_stations)
            {
                _stations.Add(logicalStationNumber);
            }

            return inner.TryCreate(logicalStationNumber, out unavailableReason);
        }
    }

    /// <summary>MX Component not registered for this process.</summary>
    private sealed class Unavailable : IMxComponentSessionFactory
    {
        public int Created { get; private set; }

        public bool IsAvailable(out string unavailableReason)
        {
            unavailableReason = "MX Component unavailable: not installed on this PC (no ActUtlType COM registration).";
            return false;
        }

        public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
        {
            Created++;
            IsAvailable(out unavailableReason);
            return null;
        }
    }

    /// <summary>A session whose write waits in a "queue" before asking for its permission, as on a busy STA thread.</summary>
    private sealed class QueuedSession(SimulatedPlcRelay relay) : IMxComponentSession
    {
        public ManualResetEventSlim Queued { get; } = new(false);
        public ManualResetEventSlim Proceed { get; } = new(false);
        public int VendorWrites { get; private set; }
        public bool? Allowed { get; private set; }

        public int Open() => 0;

        public int SetDevice(string device, int value)
        {
            VendorWrites++;
            relay.Write(device, value);
            return 0;
        }

        public int SetDeviceIfStillAllowed(string device, int value, Func<bool> mayStart)
        {
            Queued.Set();
            Proceed.Wait(TimeSpan.FromSeconds(30));
            Allowed = mayStart();
            return Allowed == true ? SetDevice(device, value) : throw new RejectWriteNotStartedException();
        }

        public int Close() => 0;

        public void Dispose()
        {
        }
    }

    private sealed class QueuedFactory(QueuedSession session) : IMxComponentSessionFactory
    {
        public bool IsAvailable(out string unavailableReason)
        {
            unavailableReason = "";
            return true;
        }

        public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
        {
            unavailableReason = "";
            return session;
        }
    }

    private static PlcManualTestRequest Request(string station = "1", string device = "M1")
    {
        var problems = PlcManualTestRequest.Validate(station, device, TimeProvider.System, out var request);
        Assert.Empty(problems);
        return request!;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "condition not reached in time");
            await Task.Delay(20);
        }
    }

    private static List<JsonElement> LogLines(string path) =>
        [.. File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement)];

    // --- input -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("1", "M1", 1, "M1")]
    [InlineData(" 0 ", " m420 ", 0, "M420")]
    [InlineData("1023", "M32767", 1023, "M32767")]
    public void Valid_input_gives_one_snapshot_with_value_1(string station, string device, int expectedStation, string expectedDevice)
    {
        var problems = PlcManualTestRequest.Validate(station, device, TimeProvider.System, out var request);

        Assert.Empty(problems);
        Assert.Equal(expectedStation, request!.LogicalStationNumber);
        Assert.Equal(expectedDevice, request.Device);
        Assert.Equal(1, request.Value);
        Assert.NotEqual(Guid.Empty, request.Id);
    }

    [Theory]
    [InlineData("", "M1")]
    [InlineData("1024", "M1")]
    [InlineData("-1", "M1")]
    [InlineData("1.0", "M1")]
    [InlineData("１", "M1")]
    [InlineData("1", "")]
    [InlineData("1", "Y18")]
    [InlineData("1", "D01000")]
    [InlineData("1", "X0")]
    [InlineData("1", "SM400")]
    [InlineData("1", "L1")]
    [InlineData("1", "M")]
    [InlineData("1", "M01")]
    [InlineData("1", "M-1")]
    [InlineData("1", "M 1")]
    [InlineData("1", "M1,M2")]
    [InlineData("1", "M1234567")]
    public void Invalid_input_gives_no_snapshot_and_messages_never_repeat_the_value(string station, string device)
    {
        var problems = PlcManualTestRequest.Validate(station, device, TimeProvider.System, out var request);

        Assert.Null(request);
        Assert.NotEmpty(problems);
        foreach (var problem in problems)
        {
            if (device.Trim().Length > 1)
            {
                Assert.DoesNotContain(device.Trim(), problem, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    // --- the snapshot is what is written; configuration unchanged ----------------------------------

    [Fact]
    public async Task The_confirmed_snapshot_is_the_one_write_and_nothing_in_the_configuration_changes()
    {
        var rig = new Rig();
        var stateDirectory = rig.Station.StateDirectory;
        var field = new PlcFieldConfiguration(PlcStartupKeys.None, new PlcSettingsStore(stateDirectory));
        Assert.Null(field.Save(new PlcFieldSettings(PlcOptions.MxComponentMode, 1, "M420")));
        var savedBefore = File.ReadAllBytes(Path.Combine(stateDirectory, PlcSettingsStore.FileName));

        // An unsaved station and an M bit that is not the Reject device.
        var request = Request("7", "m5");
        var result = await rig.Test.RunAsync(request, None);

        Assert.Equal(PlcTestWriteOutcome.Acknowledged, result.Outcome);
        Assert.Equal("PLC write acknowledged — confirm the action on site.", result.Headline);
        Assert.DoesNotContain("reject", result.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.Same(request, result.Request);
        Assert.Equal([7], rig.Stations.Stations);
        Assert.Equal([("M5", 1)], rig.Relay.Writes);
        Assert.Equal(0, result.OpenCode);
        Assert.Equal(0, result.WriteCode);

        // Saved settings, the options in effect and the interlock are as before.
        Assert.Equal(savedBefore, File.ReadAllBytes(Path.Combine(stateDirectory, PlcSettingsStore.FileName)));
        Assert.Equal(1, rig.Options.LogicalStationNumber);
        Assert.Equal("M420", rig.Options.RejectDevice);
        Assert.False(rig.Interlock.IsLatched);

        // The test session is closed again; no further call is ever made by it.
        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.Equal(["Open", "SetDevice M5=1", "Close", "Dispose"], rig.Simulated.Sessions.Single().Calls);
    }

    [Fact]
    public async Task A_test_creates_no_scan_attempt_or_History_and_calls_no_backend()
    {
        var rig = new Rig();

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Acknowledged, result.Outcome);
        Assert.Empty(rig.Handler.Requests);
        Assert.Equal(0, rig.Station.Console.Counters.Total);
        Assert.Equal(0, rig.Station.Console.Session);
    }

    [Fact]
    public async Task The_open_production_station_is_closed_first_and_production_reopens_its_own_afterwards()
    {
        // Production needs its time window (a test value here) to open its station and write.
        var options = Enabled();
        options.RejectTimeWindowMilliseconds = 60000;
        var rig = new Rig(options);
        await rig.Driver.PrepareAsync(None);
        var production = rig.Simulated.Sessions.Single();

        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await rig.Test.RunAsync(Request("2", "M3"), None)).Outcome);
        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.Equal(["Open", "Close", "Dispose"], production.Calls);

        // The next production Reject opens the configured station again and writes the configured device.
        Assert.Equal(DriverResult.Acknowledged, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal([1, 2, 1], rig.Stations.Stations);
        Assert.Equal([("M3", 1), ("M420", 1)], rig.Relay.Writes);
    }

    // --- gates: nothing created, connected or written ----------------------------------------------

    public static TheoryData<string, Action<PlcOptions>> MissingConditions => new()
    {
        { "Fake mode", o => o.Mode = PlcOptions.FakeMode },
        { "approval", o => o.RealDeviceWriteApproved = false },
        { "signal behaviour", o => o.RejectSignalBehaviour = PlcOptions.SignalUnconfirmed },
        { "engineer readiness", o => o.FieldInterfaceConfirmed = false },
    };

    [Theory]
    [MemberData(nameof(MissingConditions))]
    public async Task A_missing_condition_blocks_with_its_reason_and_no_session_is_created(string what, Action<PlcOptions> unset)
    {
        var options = Enabled();
        unset(options);
        var rig = new Rig(options);

        Assert.NotNull(rig.Test.BlockReason());
        var result = await rig.Test.RunAsync(Request(), None);

        Assert.True(result.Outcome == PlcTestWriteOutcome.Blocked, what);
        Assert.Equal(rig.Test.BlockReason(), result.Reason);
        Assert.Empty(rig.Stations.Stations);
        Assert.Empty(rig.Relay.Writes);
    }

    [Fact]
    public async Task The_Reject_time_window_is_not_a_test_condition_but_still_blocks_production_Rejects()
    {
        var rig = new Rig();

        Assert.NotNull(rig.Options.WriteBlockReason);
        Assert.Null(rig.Options.ManualTestBlockReason);
        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await rig.Test.RunAsync(Request(), None)).Outcome);
        Assert.Equal(DriverResult.Failed, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal([("M1", 1)], rig.Relay.Writes);
    }

    [Fact]
    public async Task MX_Component_not_registered_blocks_and_never_falls_back_to_the_FakePLC()
    {
        var unavailable = new Unavailable();
        var rig = new Rig(factory: unavailable);

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Blocked, result.Outcome);
        Assert.Contains("not installed", result.Reason, StringComparison.Ordinal);
        Assert.Equal(0, unavailable.Created);
        Assert.Empty(rig.Station.Plc.Calls);
    }

    [Fact]
    public async Task A_latched_interlock_blocks_the_test()
    {
        var interlock = new RejectInterlock();
        interlock.Latch(Guid.NewGuid(), "Reject output BLOCKED: earlier uncertain write.");
        var rig = new Rig(interlock: interlock);

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Blocked, result.Outcome);
        Assert.Empty(rig.Stations.Stations);
        Assert.Empty(rig.Relay.Writes);
    }

    [Fact]
    public async Task Running_production_blocks_the_test()
    {
        var backend = new ConsoleBackend();
        var plant = backend.AddFactory("F" + Guid.NewGuid().ToString("N")[..6]);
        var product = backend.AddProduct(plant, "P-1");
        var batch = backend.AddBatch(plant, "B1");
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.Never, TimeSpan.Zero);
        var factory = new RecordingFactory(new SimulatedMxComponentFactory(relay));
        var driver = new MxComponentRejectDriver(Options.Create(Enabled()), factory, NullLogger<MxComponentRejectDriver>.Instance);
        var station = FakeStation.Over(backend, driver: driver);
        var test = new PlcManualTest(Options.Create(Enabled()), driver, factory, station.Console, null, TimeProvider.System,
            NullLogger<PlcManualTest>.Instance);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        if (station.Console.Factory?.Id != plant)
        {
            Assert.True((await station.Console.SelectFactoryAsync(plant, None)).Ok);
        }

        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);

        var running = await test.RunAsync(Request(), None);
        Assert.Equal(PlcTestWriteOutcome.Blocked, running.Outcome);
        Assert.Contains("production is running", running.Reason, StringComparison.Ordinal);

        // A scan emitted before Stop is still in its flow: still blocked.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Before = request => request.Path.EndsWith("/scan-events", StringComparison.Ordinal) ? hold.Task : Task.CompletedTask;
        var scan = station.Console.Emit("ABC123", 90m, 12)!;
        var processing = station.Console.ProcessAsync(scan, None);
        Assert.True(station.Console.Stop().Ok);
        await Eventually(() => backend.To(HttpMethod.Post, "/scan-events").Count > 0);

        var inFlight = await test.RunAsync(Request(), None);
        Assert.Equal(PlcTestWriteOutcome.Blocked, inFlight.Outcome);
        Assert.Contains("still being processed", inFlight.Reason, StringComparison.Ordinal);

        hold.SetResult();
        await processing;
        Assert.Null(test.BlockReason());
        Assert.Empty(factory.Stations);
        Assert.Empty(relay.Writes);
    }

    [Fact]
    public async Task A_PLC_call_still_running_refuses_the_test_without_waiting()
    {
        var rig = new Rig(Enabled(timeoutSeconds: 30), configure: (session, _) => session.Write = SimulatedWrite.AppliedLateAnswer);
        rig.Options.RejectTimeWindowMilliseconds = 60000;
        var production = rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None);
        await Eventually(() => rig.Relay.Writes.Count == 1);

        var watch = Stopwatch.StartNew();
        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Blocked, result.Outcome);
        Assert.Contains("PLC call", result.Reason, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the test waited for the gate");
        rig.Simulated.Sessions.Single().Release.Set();
        Assert.Equal(DriverResult.Acknowledged, await production);
        Assert.Equal([("M420", 1)], rig.Relay.Writes);
    }

    // --- one at a time ------------------------------------------------------------------------------

    [Fact]
    public async Task Repeated_requests_while_one_runs_send_one_write_and_Start_is_refused_meanwhile()
    {
        var rig = new Rig(configure: (session, _) => session.Write = SimulatedWrite.AppliedLateAnswer);
        var request = Request();

        var first = rig.Test.RunAsync(request, None);
        await Eventually(() => rig.Relay.Writes.Count == 1);
        var second = await rig.Test.RunAsync(request, None);
        var third = await rig.Test.RunAsync(Request("1", "M2"), None);

        Assert.Equal(PlcTestWriteOutcome.Blocked, second.Outcome);
        Assert.Equal(PlcTestWriteOutcome.Blocked, third.Outcome);
        Assert.True(rig.Test.IsRunning);
        Assert.False(rig.Station.Console.TryBeginPlcTest(out _));
        Assert.Contains("manual PLC test", rig.Station.Console.StartBlocker!, StringComparison.Ordinal);
        Assert.False((await rig.Station.Console.StartAsync(None)).Ok);

        rig.Simulated.Sessions.Single().Release.Set();
        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await first).Outcome);
        Assert.Equal([("M1", 1)], rig.Relay.Writes);
        Assert.False(rig.Test.IsRunning);
        Assert.DoesNotContain("manual PLC test", rig.Station.Console.StartBlocker ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_caller_is_not_blocked_while_the_PLC_does_not_answer()
    {
        var rig = new Rig(configure: (session, _) => session.Write = SimulatedWrite.AppliedLateAnswer);

        var watch = Stopwatch.StartNew();
        var running = rig.Test.RunAsync(Request(), None);
        var returnedAfter = watch.Elapsed;

        Assert.True(returnedAfter < TimeSpan.FromSeconds(1), $"RunAsync held its caller for {returnedAfter}");
        await Eventually(() => rig.Relay.Writes.Count == 1);
        Assert.False(running.IsCompleted);
        rig.Simulated.Sessions.Single().Release.Set();
        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await running).Outcome);
    }

    // --- unclear outcomes: latched, never resent, never 0 -------------------------------------------

    [Fact]
    public async Task A_non_zero_return_is_uncertain_latches_persistently_and_is_never_resent()
    {
        var directory = FakeStation.NewStateDirectory();
        var interlockPath = Path.Combine(directory, RejectInterlock.FileName);
        var rig = new Rig(interlock: new RejectInterlock(interlockPath), configure: (session, _) =>
        {
            session.Write = SimulatedWrite.ErrorCode;
            session.ErrorCode = 0x01802001;
        });

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Uncertain, result.Outcome);
        Assert.Equal(0x01802001, result.WriteCode);
        Assert.Contains("0x01802001", PlcManualTestResult.Code(result.WriteCode), StringComparison.Ordinal);
        Assert.Contains("Outcome unknown", result.Headline, StringComparison.Ordinal);
        Assert.True(rig.Interlock.IsLatched);
        Assert.True(new RejectInterlock(interlockPath).IsLatched, "the latch must survive a restart");

        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.Equal(PlcTestWriteOutcome.Blocked, (await rig.Test.RunAsync(Request(), None)).Outcome);
        Assert.Equal(1, rig.Simulated.Sessions.Sum(s => s.Calls.Count(c => c.StartsWith("SetDevice", StringComparison.Ordinal))));
        Assert.DoesNotContain(rig.Simulated.Sessions.SelectMany(s => s.Calls), c => c.EndsWith("=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_exception_from_the_write_is_uncertain_and_latches()
    {
        var rig = new Rig(configure: (session, _) => session.Write = SimulatedWrite.AppliedReplyLost);

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Uncertain, result.Outcome);
        Assert.Null(result.WriteCode);
        Assert.Contains("COMException", result.Reason, StringComparison.Ordinal);
        Assert.True(rig.Interlock.IsLatched);
        Assert.Equal([("M1", 1)], rig.Relay.Writes);
    }

    [Fact]
    public async Task No_answer_in_time_is_uncertain_latches_and_the_late_answer_changes_nothing()
    {
        var rig = new Rig(Enabled(timeoutSeconds: 1), configure: (session, _) => session.Write = SimulatedWrite.AppliedLateAnswer);

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.Uncertain, result.Outcome);
        Assert.True(rig.Interlock.IsLatched);
        Assert.True(rig.Driver.CallInProgress, "the running call keeps the device gate");
        Assert.NotNull(rig.Driver.ResumeAfterUncertain());

        rig.Simulated.Sessions.Single().Release.Set();
        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.True(rig.Interlock.IsLatched);
        Assert.Equal([("M1", 1)], rig.Relay.Writes);
    }

    [Fact]
    public async Task Cancelling_after_the_write_began_is_uncertain_never_not_written()
    {
        var rig = new Rig(configure: (session, _) => session.Write = SimulatedWrite.AppliedLateAnswer);
        using var closing = new CancellationTokenSource();

        var running = rig.Test.RunAsync(Request(), closing.Token);
        await Eventually(() => rig.Relay.Writes.Count == 1);
        closing.Cancel();
        var result = await running;

        Assert.Equal(PlcTestWriteOutcome.Uncertain, result.Outcome);
        Assert.True(rig.Interlock.IsLatched);
        rig.Simulated.Sessions.Single().Release.Set();
    }

    [Fact]
    public async Task Closing_the_window_while_the_write_is_still_queued_withdraws_it_and_it_never_runs_later()
    {
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.Never, TimeSpan.Zero);
        var queued = new QueuedSession(relay);
        var rig = new Rig(factory: new QueuedFactory(queued));
        using var closing = new CancellationTokenSource();

        var running = rig.Test.RunAsync(Request(), closing.Token);
        Assert.True(queued.Queued.Wait(TimeSpan.FromSeconds(10)));
        closing.Cancel();
        var result = await running;

        Assert.Equal(PlcTestWriteOutcome.Abandoned, result.Outcome);
        Assert.DoesNotContain("not written", result.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("will never run", result.Headline, StringComparison.Ordinal);
        Assert.True(rig.Driver.CallInProgress, "the gate is kept until the queued item has been refused");

        queued.Proceed.Set();
        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.False(queued.Allowed);
        Assert.Equal(0, queued.VendorWrites);
        Assert.Empty(relay.Writes);
        Assert.False(rig.Interlock.IsLatched);
    }

    [Fact]
    public async Task A_failed_Open_is_reported_with_its_code_and_SetDevice_is_not_called()
    {
        var rig = new Rig(configure: (session, _) => session.OpenResult = 0x01808201);

        var result = await rig.Test.RunAsync(Request(), None);

        Assert.Equal(PlcTestWriteOutcome.NotCalled, result.Outcome);
        Assert.Equal(0x01808201, result.OpenCode);
        Assert.Null(result.WriteCode);
        Assert.Empty(rig.Relay.Writes);
        Assert.False(rig.Interlock.IsLatched);
    }

    // --- local test log -----------------------------------------------------------------------------

    [Fact]
    public async Task Every_confirmed_attempt_is_logged_locally_with_target_outcome_and_codes_only()
    {
        var rig = new Rig();
        var request = Request("3", "M7");

        await rig.Test.RunAsync(request, None);

        var lines = LogLines(rig.LogPath);
        Assert.Equal(["confirmed", "result"], lines.Select(l => l.GetProperty("stage").GetString()));
        Assert.All(lines, l =>
        {
            Assert.Equal(request.Id, l.GetProperty("test_id").GetGuid());
            Assert.Equal(3, l.GetProperty("logical_station_number").GetInt32());
            Assert.Equal("M7", l.GetProperty("device").GetString());
            Assert.Equal(1, l.GetProperty("value").GetInt32());
        });
        Assert.Equal("Acknowledged", lines[1].GetProperty("outcome").GetString());
        Assert.Equal(0, lines[1].GetProperty("write_code").GetInt32());

        var text = File.ReadAllText(rig.LogPath);
        foreach (var secret in new[] { "password", "postgresql", "token", "Authorization", "credential" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_blocked_attempt_is_logged_as_a_result_without_any_device_call()
    {
        var options = Enabled();
        options.RealDeviceWriteApproved = false;
        var rig = new Rig(options);

        await rig.Test.RunAsync(Request(), None);

        var line = Assert.Single(LogLines(rig.LogPath));
        Assert.Equal("result", line.GetProperty("stage").GetString());
        Assert.Equal("Blocked", line.GetProperty("outcome").GetString());
        Assert.Empty(rig.Stations.Stations);
    }

    // --- "1" / "0" / "10" and M, Y, D addresses (Owner decision 2026-10-29) ----------------------------------

    /// <summary>A session whose SetDevice calls return the scripted codes in order (then 0), recording each call.</summary>
    private sealed class ScriptedSession(params int[] codes) : IMxComponentSession
    {
        private int _next;
        public List<string> Calls { get; } = [];
        public int Open() => 0;
        public int SetDevice(string device, int value)
        {
            Calls.Add($"{device}={value}");
            return _next < codes.Length ? codes[_next++] : 0;
        }

        public int Close() => 0;
        public void Dispose() { }
    }

    private sealed class ScriptedFactory(ScriptedSession session) : IMxComponentSessionFactory
    {
        public bool IsAvailable(out string unavailableReason) { unavailableReason = ""; return true; }
        public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason) { unavailableReason = ""; return session; }
    }

    private static PlcOptions Pulse(int milliseconds = 50)
    {
        var options = Enabled();
        options.RejectSignalBehaviour = PlcOptions.SignalPulse;
        options.RejectPulseMilliseconds = milliseconds;
        options.RejectTimeWindowMilliseconds = 60000;
        return options;
    }

    private static PlcManualTestRequest Request(string device, PlcTestKind kind, string pulse = "50")
    {
        var problems = PlcManualTestRequest.Validate("1", device, TimeProvider.System, out var request, kind, pulse);
        Assert.Empty(problems);
        return request!;
    }

    [Fact]
    public async Task Production_10_writes_1_then_0_once_after_the_pulse_time_and_keeps_the_output_open()
    {
        var rig = new Rig(Pulse(80));

        var watch = Stopwatch.StartNew();
        Assert.Equal(DriverResult.Acknowledged, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));

        Assert.True(watch.ElapsedMilliseconds >= 70, $"the 0 came after {watch.ElapsedMilliseconds} ms");
        Assert.Equal([("M420", 1), ("M420", 0)], rig.Relay.Writes);
        Assert.False(rig.Interlock.IsLatched);
        Assert.Null(rig.Interlock.InFlight);
    }

    [Fact]
    public async Task Production_1_never_writes_0()
    {
        var options = Enabled();
        options.RejectTimeWindowMilliseconds = 60000;
        var rig = new Rig(options);

        Assert.Equal(DriverResult.Acknowledged, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(DriverResult.Acknowledged, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal([("M420", 1), ("M420", 1)], rig.Relay.Writes);
    }

    [Fact]
    public async Task Production_10_whose_0_fails_blocks_the_output_says_it_may_still_be_1_and_never_retries()
    {
        var directory = FakeStation.NewStateDirectory();
        var session = new ScriptedSession(0, 0x01802001);
        var rig = new Rig(Pulse(), factory: new ScriptedFactory(session),
            interlock: new RejectInterlock(Path.Combine(directory, RejectInterlock.FileName)));

        // The 1 was acknowledged: the Reject was sent. The 0 was not: latched, kept across a restart.
        Assert.Equal(DriverResult.Acknowledged, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.True(rig.Interlock.IsLatched);
        Assert.Contains("may still be 1", rig.Interlock.State.Reason, StringComparison.Ordinal);
        Assert.True(new RejectInterlock(Path.Combine(directory, RejectInterlock.FileName)).IsLatched);

        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.Equal(DriverResult.Failed, await rig.Driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(["M420=1", "M420=0"], session.Calls);
    }

    [Fact]
    public async Task Test_0_writes_0_once_and_test_10_writes_1_then_0_on_Y_and_D_addresses()
    {
        var rig = new Rig();

        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await rig.Test.RunAsync(Request("M420", PlcTestKind.Off), None)).Outcome);
        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await rig.Test.RunAsync(Request("y5", PlcTestKind.Pulse, "60"), None)).Outcome);
        await Eventually(() => !rig.Driver.CallInProgress);
        Assert.Equal(PlcTestWriteOutcome.Acknowledged, (await rig.Test.RunAsync(Request("D1000", PlcTestKind.On), None)).Outcome);

        Assert.Equal([("M420", 0), ("Y5", 1), ("Y5", 0), ("D1000", 1)], rig.Relay.Writes);
        Assert.False(rig.Interlock.IsLatched);
        var signals = LogLines(rig.LogPath).Where(l => l.GetProperty("stage").GetString() == "result").Select(l => l.GetProperty("signal").GetString());
        Assert.Equal(["0", "10 (1, then 0 after 60 ms)", "1"], signals);
    }

    [Fact]
    public async Task Test_10_whose_0_fails_is_uncertain_and_blocks_the_output()
    {
        var session = new ScriptedSession(0, 0x01802001);
        var rig = new Rig(factory: new ScriptedFactory(session));

        var result = await rig.Test.RunAsync(Request("M420", PlcTestKind.Pulse), None);

        Assert.Equal(PlcTestWriteOutcome.Uncertain, result.Outcome);
        Assert.Contains("may still be 1", result.Reason, StringComparison.Ordinal);
        Assert.True(rig.Interlock.IsLatched);
        Assert.Equal(["M420=1", "M420=0"], session.Calls);
    }

    [Theory]
    [InlineData("10", "")]
    [InlineData("10", "19")]
    [InlineData("10", "5001")]
    [InlineData("10", "abc")]
    public void Test_10_needs_a_pulse_time_from_20_to_5000_ms(string _, string pulse)
    {
        Assert.NotEmpty(PlcManualTestRequest.Validate("1", "M420", TimeProvider.System, out var request, PlcTestKind.Pulse, pulse));
        Assert.Null(request);
        Assert.Empty(PlcManualTestRequest.Validate("1", "M420", TimeProvider.System, out var off, PlcTestKind.Off, pulse));
        Assert.Equal((0, 0), (off!.Value, off.PulseMilliseconds));
    }
}
