using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Binding round 2 (Fake testing only): the Reject deadline at the real execution boundary (gate,
/// session, Open, the STA queue, the moment before the vendor call), invalidation of queued writes,
/// the monotonic clock, manual recovery while a call is in flight, the write-ahead in-flight record and
/// its persistence failures. The STA worker and session are the production classes; the vendor control
/// is a local double. No MX Component, no PLC.
/// </summary>
public class MxComponentTimingAndRecoveryTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>A test clock: the wall clock and the monotonic clock advance together unless told otherwise.</summary>
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = start;
        private long _ticks = 1_000_000_000;

        public override DateTimeOffset GetUtcNow() { lock (_gate) { return _now; } }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() { lock (_gate) { return _ticks; } }

        public void Advance(TimeSpan by) { lock (_gate) { _now += by; _ticks += by.Ticks; } }

        /// <summary>A system clock change: the wall clock jumps, the monotonic clock does not.</summary>
        public void JumpWallClock(TimeSpan by) { lock (_gate) { _now += by; } }
    }

    /// <summary>The vendor control double: records each call and the thread it ran on.</summary>
    private sealed class ControlDouble : IMxComponentControl
    {
        private readonly object _gate = new();
        private readonly List<(string Call, int Thread)> _calls = [];

        public Func<int> OnOpen { get; set; } = () => 0;

        public Func<int> OnSet { get; set; } = () => 0;

        public Action OnRelease { get; set; } = () => { };

        public Func<int> OnClose { get; set; } = () => 0;

        public IReadOnlyList<(string Call, int Thread)> Calls { get { lock (_gate) { return [.. _calls]; } } }

        public int Writes => Calls.Count(c => c.Call.StartsWith("SetDevice", StringComparison.Ordinal));

        public int Open() { Record("Open"); return OnOpen(); }

        public int SetDevice(string device, int value) { Record($"SetDevice {device}={value}"); return OnSet(); }

        public int Close() { Record("Close"); return OnClose(); }

        public void Release() { Record("Release"); OnRelease(); }

        private void Record(string call) { lock (_gate) { _calls.Add((call, Environment.CurrentManagedThreadId)); } }
    }

    private sealed class StaFactory(StaComWorker sta, ControlDouble control) : IMxComponentSessionFactory
    {
        public int Created { get; private set; }

        public bool IsAvailable(out string unavailableReason) { unavailableReason = ""; return true; }

        public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
        {
            unavailableReason = "";
            Created++;
            return new StaMxComponentSession(sta, control);
        }
    }

    private static PlcOptions Enabled(int timeoutSeconds = 5) => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = 1, RejectDevice = "M420",
        RejectSignalBehaviour = PlcOptions.SignalOnOnly, FieldInterfaceConfirmed = true,
        RejectTimeWindowMilliseconds = 60000, OperationTimeoutSeconds = timeoutSeconds,   // test value, not a factory value
    };

    private static MxComponentRejectDriver Driver(IMxComponentSessionFactory factory, int timeoutSeconds = 5, RejectInterlock? interlock = null) =>
        new(Options.Create(Enabled(timeoutSeconds)), factory, NullLogger<MxComponentRejectDriver>.Instance, interlock);

    private static RejectDeadline In(ManualTime time, TimeSpan window) => RejectDeadline.AfterCapture(time.GetTimestamp(), window, time);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"not reached in time: {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>Blocks the STA thread until the returned handle is set (another item is "running").</summary>
    private static (ManualResetEventSlim Release, Task Running) Occupy(StaComWorker sta)
    {
        var release = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        var running = sta.InvokeAsync(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(30)); return 0; });
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        return (release, running);
    }

    // --- the deadline up to the execution boundary ------------------------------------------------

    [Fact]
    public async Task An_open_that_completes_after_the_deadline_writes_nothing()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        var control = new ControlDouble { OnOpen = () => { time.Advance(TimeSpan.FromSeconds(2)); return 0; } };
        var factory = new StaFactory(sta, control);
        using var driver = Driver(factory);

        var result = await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromSeconds(1)), None);

        Assert.Equal(DriverResult.Failed, result);
        Assert.Equal(0, control.Writes);
        Assert.False(driver.Interlock.IsLatched);
        Assert.Null(driver.Interlock.InFlight);

        // The station stays open; a request within its own window writes once, without a second Open.
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromSeconds(1)), None));
        Assert.Equal(1, control.Writes);
        Assert.Equal(1, factory.Created);
    }

    [Fact]
    public async Task A_write_waiting_in_the_sta_queue_while_the_deadline_passes_never_reaches_the_control()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        var control = new ControlDouble();
        using var driver = Driver(new StaFactory(sta, control));
        await driver.PrepareAsync(None);   // station open

        var (release, running) = Occupy(sta);
        var send = driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromSeconds(1)), None);
        await Eventually(() => sta.QueuedItems == 1, "the write is queued on the STA thread");
        time.Advance(TimeSpan.FromSeconds(2));   // the deadline passes while it waits
        release.Set();
        await running;

        Assert.Equal(DriverResult.Failed, await send);   // refused on the STA thread: known not written
        Assert.Equal(0, control.Writes);
        Assert.False(driver.Interlock.IsLatched);
        Assert.Null(driver.Interlock.InFlight);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_queued_write_whose_caller_cancelled_or_stopped_waiting_does_not_run_when_the_queue_resumes(bool cancel)
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        var control = new ControlDouble();
        using var driver = Driver(new StaFactory(sta, control), timeoutSeconds: 1);
        await driver.PrepareAsync(None);

        var (release, running) = Occupy(sta);
        using var cts = new CancellationTokenSource();
        var send = driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), cts.Token);
        await Eventually(() => sta.QueuedItems == 1, "the write is queued on the STA thread");
        if (cancel)
        {
            cts.Cancel();
        }

        // Without cancellation the 1 s wait ends; either way the caller gets an answer while the item is still queued.
        Assert.Equal(DriverResult.Failed, await send);
        release.Set();
        await running;
        Assert.Equal(0, await sta.InvokeAsync(() => 0));   // everything queued before has run

        Assert.Equal(0, control.Writes);
        Assert.False(driver.Interlock.IsLatched);
        await Eventually(() => driver.Interlock.InFlight is null, "the in-flight record is ended");
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.Equal(1, control.Writes);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("latch")]
    public async Task Closing_or_latching_after_the_checks_but_before_the_vendor_call_writes_nothing(string what)
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        var control = new ControlDouble();
        var interlock = new RejectInterlock();
        var driver = Driver(new StaFactory(sta, control), interlock: interlock);
        await driver.PrepareAsync(None);

        var (release, running) = Occupy(sta);
        var send = driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None);
        await Eventually(() => sta.QueuedItems == 1, "the write is queued on the STA thread");
        if (what == "close")
        {
            driver.Dispose();
        }
        else
        {
            interlock.Latch(Guid.NewGuid(), "latched elsewhere (test)");
        }

        release.Set();
        await running;

        Assert.Equal(DriverResult.Failed, await send);
        Assert.Equal(0, control.Writes);
        driver.Dispose();
    }

    [Fact]
    public async Task A_windowed_driver_is_never_called_without_a_capture_time_and_the_window_uses_the_monotonic_clock()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.AfterDelay, TimeSpan.Zero);
        var options = Enabled();
        options.RejectTimeWindowMilliseconds = 1000;   // test value
        using var driver = new MxComponentRejectDriver(
            Options.Create(options), new SimulatedMxComponentFactory(relay), NullLogger<MxComponentRejectDriver>.Instance);
        var handler = new RecordingHandler(RedBackend());
        var dispatcher = new RejectDispatcher(FakeStation.Over(handler).Api, driver, new DispatchAttemptGuard(), NullLogger<RejectDispatcher>.Instance, time);

        // No capture: fail closed, nothing asked of the backend, nothing written.
        var unknown = await dispatcher.DispatchAsync(Guid.NewGuid(), capture: null, None);
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, unknown.Status);
        Assert.Empty(handler.Requests);

        // The system clock jumps forward an hour after the capture: still within the window on the monotonic clock.
        var captured = new ScanCapture(time.GetUtcNow(), time.GetTimestamp());
        time.JumpWallClock(TimeSpan.FromHours(1));
        Assert.Equal(DispatchStatus.Dispatched, (await dispatcher.DispatchAsync(Guid.NewGuid(), captured, None)).Status);

        // The system clock jumps back while real time passes beyond the window: too late on the monotonic clock.
        var older = new ScanCapture(time.GetUtcNow(), time.GetTimestamp());
        time.Advance(TimeSpan.FromSeconds(2));
        time.JumpWallClock(TimeSpan.FromSeconds(-10));
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, (await dispatcher.DispatchAsync(Guid.NewGuid(), older, None)).Status);

        Assert.Single(relay.Writes);
    }

    [Fact]
    public void Fake_scans_carry_a_monotonic_capture_stamp()
    {
        // Real Camera frames: CameraStampAndPlcOutputLockTests (round 3 removed the wall-clock back-dating).
        var time = new ManualTime(DateTimeOffset.UnixEpoch.AddDays(1));
        var camera = new FakeCamera(time);

        var scan = camera.EmitScan(new FakeTestContext(Guid.NewGuid(), Guid.NewGuid()), "PASS-1", 90m, 12);
        var line = camera.EmitFrame(new FakeTestContext(Guid.NewGuid(), Guid.NewGuid()), "OCR=PASS-2;Score=90;Count=12");

        Assert.Equal(time.GetTimestamp(), scan.CapturedTimestamp);
        Assert.Equal(time.GetTimestamp(), line.Observation!.CapturedTimestamp);
    }

    // --- manual recovery and in-flight calls ------------------------------------------------------------

    [Fact]
    public async Task Resume_is_refused_while_an_uncertain_write_still_runs_and_its_end_never_clears_the_block()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        using var hang = new ManualResetEventSlim(false);
        var first = true;
        var control = new ControlDouble { OnSet = () => { if (first) { first = false; hang.Wait(TimeSpan.FromSeconds(30)); } return 0; } };
        using var driver = Driver(new StaFactory(sta, control), timeoutSeconds: 1);

        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.True(driver.Interlock.IsLatched);

        Assert.NotNull(driver.ResumeAfterUncertain());   // the vendor call is still running
        Assert.True(driver.Interlock.IsLatched);

        hang.Set();   // the old call ends (late success)
        Assert.Equal(0, await sta.InvokeAsync(() => 0));
        await Task.Delay(200);
        Assert.True(driver.Interlock.IsLatched);   // not cleared by the call ending

        await Eventually(() => driver.ResumeAfterUncertain() is null, "resume once nothing is running");
        Assert.False(driver.Interlock.IsLatched);
        Assert.Equal(1, control.Writes);   // nothing replayed by resuming

        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.Equal(2, control.Writes);
        Assert.DoesNotContain(control.Calls, c => c.Call.EndsWith("=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_process_ending_during_the_write_leaves_an_in_flight_record_and_the_next_start_is_blocked()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        var file = Path.Combine(FakeStation.NewStateDirectory(), RejectInterlock.FileName);
        using var sta = new StaComWorker("test STA");
        RejectInterlockState? seenByRestart = null;
        // At the moment of the vendor call, a "restarted" process reads the record: as after a crash during the write.
        var control = new ControlDouble { OnSet = () => { seenByRestart = new RejectInterlock(file).State; return 0; } };
        using var driver = Driver(new StaFactory(sta, control), interlock: new RejectInterlock(file));

        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));

        Assert.NotNull(seenByRestart);
        Assert.True(seenByRestart.Latched);
        Assert.Contains("in progress when the client stopped", seenByRestart.Reason);
        Assert.False(File.Exists(file));   // acknowledged: the record is ended
        Assert.False(new RejectInterlock(file).IsLatched);
    }

    private sealed class FaultyFiles(bool failWrite, bool failRead) : IStateFileSystem
    {
        public void CreateDirectory(string directory) => StateFileSystem.Instance.CreateDirectory(directory);

        public void VerifyDirectory(string directory) => StateFileSystem.Instance.VerifyDirectory(directory);

        public Stream OpenRead(string path) => failRead ? throw new UnauthorizedAccessException("synthetic") : StateFileSystem.Instance.OpenRead(path);

        public Stream CreateNew(string path) => failWrite ? throw new IOException("synthetic: disk full") : StateFileSystem.Instance.CreateNew(path);

        public void Replace(string source, string destination) => StateFileSystem.Instance.Replace(source, destination);

        public void Delete(string path) => StateFileSystem.Instance.Delete(path);
    }

    [Fact]
    public async Task When_the_in_flight_record_cannot_be_written_or_read_nothing_is_written_and_output_stays_blocked()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        var control = new ControlDouble();
        var file = Path.Combine(FakeStation.NewStateDirectory(), RejectInterlock.FileName);
        var interlock = new RejectInterlock(file, files: new FaultyFiles(failWrite: true, failRead: false));
        using var driver = Driver(new StaFactory(sta, control), interlock: interlock);

        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.Equal(0, control.Writes);
        Assert.True(interlock.IsLatched);
        Assert.Contains("could not be written", interlock.State.Reason);
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.Equal(0, control.Writes);

        await File.WriteAllTextAsync(file, "{}");
        Assert.True(new RejectInterlock(file, files: new FaultyFiles(failWrite: false, failRead: true)).IsLatched);
    }

    // --- P1 review fixes ------------------------------------------------------------------------------

    [Fact]
    public async Task Call_in_progress_is_shown_while_the_clean_up_after_an_uncertain_write_runs_and_agrees_with_resume()
    {
        // The Console disables Resume from this read-only flag; the driver's own refusal must agree with it.
        var time = new ManualTime(DateTimeOffset.UtcNow);
        using var sta = new StaComWorker("test STA");
        using var closeRelease = new ManualResetEventSlim(false);
        var control = new ControlDouble
        {
            OnSet = () => 0x01800001,
            OnClose = () => { closeRelease.Wait(TimeSpan.FromSeconds(30)); return 0; },   // the clean-up blocks
        };
        using var driver = Driver(new StaFactory(sta, control), timeoutSeconds: 1);
        Assert.False(driver.CallInProgress);

        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));

        Assert.True(driver.CallInProgress);
        Assert.NotNull(driver.ResumeAfterUncertain());
        Assert.True(driver.Interlock.IsLatched);

        closeRelease.Set();
        await Eventually(() => !driver.CallInProgress, "the clean-up has ended");
        Assert.Null(driver.ResumeAfterUncertain());
        Assert.False(driver.Interlock.IsLatched);
        Assert.Equal(1, control.Writes);   // nothing resent by the resume
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_write_whose_close_blocks_is_uncertain_and_reported_at_once_with_the_block_persisted(bool throws)
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var file = Path.Combine(FakeStation.NewStateDirectory(), RejectInterlock.FileName);
        using var sta = new StaComWorker("test STA");
        using var closeRelease = new ManualResetEventSlim(false);
        var writes = 0;
        var control = new ControlDouble
        {
            OnSet = () => ++writes == 1
                ? (throws ? throw new System.Runtime.InteropServices.COMException("synthetic: write failed") : 0x01800001)
                : 0,
            OnClose = () => { closeRelease.Wait(TimeSpan.FromSeconds(30)); return 0; },   // the clean-up blocks
        };
        using var driver = Driver(new StaFactory(sta, control), timeoutSeconds: 1, interlock: new RejectInterlock(file));
        var handler = new RecordingHandler(RedBackend());
        var dispatcher = new RejectDispatcher(FakeStation.Over(handler).Api, driver, new DispatchAttemptGuard(), NullLogger<RejectDispatcher>.Instance, time);

        var watch = Stopwatch.StartNew();
        var outcome = await dispatcher.DispatchAsync(Guid.NewGuid(), new ScanCapture(time.GetUtcNow(), time.GetTimestamp()), None);
        watch.Stop();

        // Returned and reported without waiting for Close (which blocks for up to 30 s).
        Assert.Equal(DispatchStatus.Uncertain, outcome.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"dispatch took {watch.Elapsed}");
        Assert.True(outcome.BackendRecorded);
        var report = handler.Requests.Single(r => r.Path.EndsWith("/dispatch-result", StringComparison.Ordinal));
        Assert.Equal("UNCERTAIN", report.Json.GetProperty("outcome").GetString());

        // Persisted before the clean-up: a restart now would be blocked.
        Assert.True(new RejectInterlock(file).IsLatched);

        // While Close is still blocked the clean-up owns the device: no write, no resume, no second session.
        await Eventually(() => control.Calls.Any(c => c.Call == "Close"), "the clean-up has started Close");
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.NotNull(driver.ResumeAfterUncertain());
        Assert.True(driver.Interlock.IsLatched);
        Assert.Equal(1, control.Writes);
        Assert.DoesNotContain(control.Calls, c => c.Call == "Release");   // never released while Close runs

        // Clean-up ends: the block stays until an operator resumes; then one new write, nothing replayed.
        closeRelease.Set();
        await Eventually(() => control.Calls.Any(c => c.Call == "Release"), "the clean-up has released the session");
        Assert.True(driver.Interlock.IsLatched);
        await Eventually(() => driver.ResumeAfterUncertain() is null, "resume once the clean-up has ended");
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        Assert.Equal(2, control.Writes);
        Assert.DoesNotContain(control.Calls, c => c.Call.EndsWith("=0", StringComparison.Ordinal));
        Assert.Single(control.Calls.Select(c => c.Thread).Distinct());   // every control call on the one STA thread
    }

    [Fact]
    public async Task A_fresh_record_without_a_monotonic_stamp_never_asks_for_authorisation_or_reaches_the_device()
    {
        // The real clock, not adjusted: the record is brand new by any wall-clock measure.
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.AfterDelay, TimeSpan.Zero);
        using var driver = new MxComponentRejectDriver(
            Options.Create(Enabled()), new SimulatedMxComponentFactory(relay), NullLogger<MxComponentRejectDriver>.Instance);
        var handler = new RecordingHandler(RedBackend());
        var dispatcher = new RejectDispatcher(FakeStation.Over(handler).Api, driver, new DispatchAttemptGuard(), NullLogger<RejectDispatcher>.Instance);

        var unstamped = await dispatcher.DispatchAsync(Guid.NewGuid(), new ScanCapture(DateTimeOffset.UtcNow, null), None);
        var nothing = await dispatcher.DispatchAsync(Guid.NewGuid(), None);

        Assert.Equal(DispatchStatus.NotDispatchedTooLate, unstamped.Status);
        Assert.Contains("no monotonic capture stamp", unstamped.Message);
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, nothing.Status);
        Assert.Empty(handler.Requests);
        Assert.Empty(relay.Writes);

        // Through the scan flow: a Camera result emitted just now without its frame's stamp.
        var backend = new ConsoleBackend();
        var plant = backend.AddFactory("F1");
        var product = backend.AddProduct(plant, "P-50-12");
        var batch = backend.AddBatch(plant, "B1");
        var station = FakeStation.Over(backend, driver: driver);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var scan = station.Console.EmitCameraResult(CameraLineParser.ParseText("OCR=SYN-NOSTAMP;Score=10;Count=12"), DateTimeOffset.UtcNow)!.Scan!;

        var result = await station.Console.ProcessAsync(scan, None);

        Assert.Equal(ScanStatus.Red, result.Outcome.Status);
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, result.Outcome.Dispatch.Status);
        Assert.DoesNotContain(backend.Requests, r => r.Path.EndsWith("/dispatch-start", StringComparison.Ordinal));
        Assert.Empty(relay.Writes);
    }

    [Fact]
    public async Task A_release_that_throws_neither_keeps_the_device_gate_nor_writes_anything_extra()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var sta = new StaComWorker("test STA");
        var writes = 0;
        var control = new ControlDouble
        {
            OnSet = () => ++writes == 1 ? 0x01800001 : 0,
            OnRelease = () => throw new System.Runtime.InteropServices.COMException("synthetic: release failed"),
        };
        using var driver = Driver(new StaFactory(sta, control));

        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));
        // Clean-up runs off the dispatch path and holds the gate until it ends; then the gate is released despite the failing release.
        await Eventually(() => driver.ResumeAfterUncertain() is null, "resume once the clean-up has ended");
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), In(time, TimeSpan.FromMinutes(1)), None));

        Assert.Equal(2, control.Writes);
        Assert.All(control.Calls.Where(c => c.Call.StartsWith("SetDevice", StringComparison.Ordinal)), c => Assert.Equal("SetDevice M420=1", c.Call));
        Assert.Single(control.Calls.Select(c => c.Thread).Distinct());   // every control call on the one STA thread
        Assert.Equal(sta.ManagedThreadId, control.Calls[0].Thread);
    }
}
