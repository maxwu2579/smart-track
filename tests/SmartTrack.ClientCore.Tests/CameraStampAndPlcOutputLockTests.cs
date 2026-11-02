using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>A test clock: the wall clock and the monotonic clock advance together unless told otherwise.</summary>
internal sealed class SteppedTime(DateTimeOffset start) : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now = start;
    private long _ticks = 5_000_000_000;

    public override DateTimeOffset GetUtcNow() { lock (_gate) { return _now; } }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() { lock (_gate) { return _ticks; } }

    public void Advance(TimeSpan by) { lock (_gate) { _now += by; _ticks += by.Ticks; } }

    /// <summary>A system clock change: the wall clock jumps, the monotonic clock does not.</summary>
    public void JumpWallClock(TimeSpan by) { lock (_gate) { _now += by; } }
}

/// <summary>
/// Round 3: the real Camera frame's own monotonic stamp, carried unchanged to the scan (no wall-clock
/// back-dating). Metadata only: the protocol and the connection are unchanged. Local fake SICK server
/// on 127.0.0.1 and the in-memory backend; no real Camera, no PLC.
/// </summary>
public class CameraFrameStampTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static async Task<CameraFrameEvent> ReadFrameAsync(SickCameraTcpAdapter adapter) =>
        (CameraFrameEvent)(await SickCameraTcpAdapterTests.ReadUntilAsync(adapter, e => e is CameraFrameEvent))[^1];

    [Fact]
    public async Task A_complete_frame_and_a_cut_off_frame_carry_the_adapter_monotonic_stamp_taken_independently_of_the_wall_clock()
    {
        var time = new SteppedTime(DateTimeOffset.UnixEpoch.AddDays(10));
        using var server = new FakeSickCameraServer();
        await using var adapter = new SickCameraTcpAdapter(
            new SickCameraEndpoint(IPAddress.Loopback, server.Port, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)),
            time, NullLogger.Instance);
        adapter.Start();
        using var connection = await server.AcceptAsync();

        time.JumpWallClock(TimeSpan.FromHours(1));   // the wall clock moves; the monotonic clock does not
        await FakeSickCameraServer.SendAsync(connection, "OCR=PASS-1;Score=90;Count=12\n");
        var frame = await ReadFrameAsync(adapter);

        Assert.False(frame.Result.IsFault);
        Assert.Equal(time.GetUtcNow(), frame.At);
        Assert.Equal(time.GetTimestamp(), frame.Timestamp);

        time.Advance(TimeSpan.FromSeconds(3));
        await FakeSickCameraServer.SendAsync(connection, "OCR=PART;Score=9");   // no terminator, then the Camera closes
        connection.Shutdown(System.Net.Sockets.SocketShutdown.Both);
        var cut = await ReadFrameAsync(adapter);

        Assert.True(cut.Result.IsFault);
        Assert.Equal(time.GetTimestamp(), cut.Timestamp);
    }

    [Fact]
    public async Task The_console_takes_the_frame_stamp_unchanged_and_never_back_dates_it_from_the_wall_clock()
    {
        var time = new SteppedTime(DateTimeOffset.UtcNow);
        var backend = new ConsoleBackend();
        var plant = backend.AddFactory("F1");
        var product = backend.AddProduct(plant, "P-50-12");
        var batch = backend.AddBatch(plant, "B1");
        var station = FakeStation.Over(backend);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var result = CameraLineParser.ParseText("OCR=SYN-STAMP;Score=10;Count=12");

        // A frame received "an hour ago" by the wall clock: its stamp is used as given, not recomputed from the wall clock.
        var stamped = station.Console.EmitCameraResult(result, time.GetUtcNow() - TimeSpan.FromHours(1), time.GetTimestamp())!.Scan!;
        var unstamped = station.Console.EmitCameraResult(result, time.GetUtcNow())!.Scan!;

        Assert.Equal(time.GetTimestamp(), stamped.Observation.CapturedTimestamp);
        Assert.Null(unstamped.Observation.CapturedTimestamp);

        // The deadline follows the stamp: a wall-clock jump does not make it late; real time beyond the window does.
        var options = new PlcOptions
        {
            Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = 1, RejectDevice = "M420",
            RejectSignalBehaviour = PlcOptions.SignalOnOnly, FieldInterfaceConfirmed = true, RejectTimeWindowMilliseconds = 1000,   // test value
        };
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.AfterDelay, TimeSpan.Zero);
        using var driver = new MxComponentRejectDriver(
            Options.Create(options), new SimulatedMxComponentFactory(relay), NullLogger<MxComponentRejectDriver>.Instance);
        var dispatcher = new RejectDispatcher(
            FakeStation.Over(new RecordingHandler(RedBackend())).Api, driver, new DispatchAttemptGuard(), NullLogger<RejectDispatcher>.Instance, time);
        ScanCapture Capture(ScanObservation o) => new(o.CapturedAt, o.CapturedTimestamp);

        time.JumpWallClock(TimeSpan.FromHours(2));
        Assert.Equal(DispatchStatus.Dispatched, (await dispatcher.DispatchAsync(Guid.NewGuid(), Capture(stamped.Observation), None)).Status);
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, (await dispatcher.DispatchAsync(Guid.NewGuid(), Capture(unstamped.Observation), None)).Status);   // no stamp: a windowed driver is not called
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(DispatchStatus.NotDispatchedTooLate, (await dispatcher.DispatchAsync(Guid.NewGuid(), Capture(stamped.Observation), None)).Status);
        Assert.Single(relay.Writes);
    }

    [Fact]
    public async Task Through_the_feed_a_real_camera_scan_carries_the_stamp_of_its_frame()
    {
        using var server = new FakeSickCameraServer();
        var backend = new ConsoleBackend();
        var plant = backend.AddFactory("F1");
        var product = backend.AddProduct(plant, "P-50-12");
        var batch = backend.AddBatch(plant, "B1");
        var station = FakeStation.Over(backend);
        await using var feed = new CameraFeed(
            Options.Create(new CameraOptions
            {
                Mode = CameraOptions.SickTcpMode, RealDeviceConnectionApproved = true, Host = "127.0.0.1", Port = server.Port,
                ConnectTimeoutSeconds = 2, ReconnectDelayMilliseconds = 100, MaxReconnectDelayMilliseconds = 400,
            }),
            station.Console, TimeProvider.System, NullLogger<CameraFeed>.Instance, NullLogger<SickCameraTcpAdapter>.Instance);
        var emitted = new TaskCompletionSource<ScanObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.ScanEmitted += (_, scan) => emitted.TrySetResult(scan.Observation);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        await feed.StartAsync();
        using var connection = await server.AcceptAsync();

        var before = TimeProvider.System.GetTimestamp();
        await FakeSickCameraServer.SendAsync(connection, "OCR=PASS-FEED;Score=90;Count=12\n");
        var observation = await emitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var after = TimeProvider.System.GetTimestamp();

        Assert.NotNull(observation.CapturedTimestamp);
        Assert.InRange(observation.CapturedTimestamp!.Value, before, after);
    }
}

/// <summary>
/// Round 3: one real PLC output per computer, whatever the client's state folder, on the same single-owner
/// protection as the state folder lock. All in one class: the lock name is machine-wide.
/// </summary>
public class RealPlcOutputLockTests
{
    /// <summary>Holds the named mutex on its own thread, as another process would hold it.</summary>
    private sealed class OtherOwner : IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly Thread _thread;

        public OtherOwner(bool releaseOnEnd)
        {
            using var taken = new ManualResetEventSlim(false);
            _thread = new Thread(() =>
            {
                using var mutex = new Mutex(false, RealPlcOutputLock.MutexName);
                mutex.WaitOne();
                taken.Set();
                _release.Wait();
                if (releaseOnEnd)
                {
                    mutex.ReleaseMutex();
                }
            }) { IsBackground = true };
            _thread.Start();
            Assert.True(taken.Wait(TimeSpan.FromSeconds(10)));
        }

        public void Dispose()
        {
            _release.Set();
            _thread.Join(TimeSpan.FromSeconds(10));
            _release.Dispose();
        }
    }

    [Fact]
    public void One_owner_at_a_time_in_this_process_and_release_is_once_and_safe()
    {
        var first = RealPlcOutputLock.Acquire();
        var refused = Assert.Throws<RealPlcOutputUnavailableException>(RealPlcOutputLock.Acquire);
        Assert.Contains("already owns the real PLC Reject output", refused.Message);

        Parallel.For(0, 8, _ => first.Dispose());   // once, also concurrently
        using var again = RealPlcOutputLock.Acquire();
    }

    [Fact]
    public void Another_owner_refuses_the_lock_without_waiting_and_an_abandoned_lock_passes_on()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using (new OtherOwner(releaseOnEnd: true))
        {
            var refused = Assert.Throws<RealPlcOutputUnavailableException>(RealPlcOutputLock.Acquire);
            Assert.Contains("already owns the real PLC Reject output", refused.Message);
        }

        using (RealPlcOutputLock.Acquire())
        {
        }

        // The other owner ends without releasing it (as a crash would): ownership passes on.
        new OtherOwner(releaseOnEnd: false).Dispose();
        using var taken = RealPlcOutputLock.Acquire();
    }

    [Fact]
    public void Different_state_folders_do_not_allow_a_second_owner_of_the_real_plc_output()
    {
        using var folderA = StateDirectoryLock.Acquire(FakeStation.NewStateDirectory());
        using var folderB = StateDirectoryLock.Acquire(FakeStation.NewStateDirectory());   // allowed: different folders

        using var output = RealPlcOutputLock.Acquire();
        Assert.Throws<RealPlcOutputUnavailableException>(RealPlcOutputLock.Acquire);

        // The state folder lock still refuses a second owner of the same folder, with its own message.
        var refused = Assert.Throws<StateDirectoryUnavailableException>(() => StateDirectoryLock.Acquire(folderA.Directory));
        Assert.Contains("same state folder", refused.Message);
    }
}
