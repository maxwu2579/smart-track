using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Trigger mode: the PLC's bottle counter, one TRIGGER per bottle, one scan per bottle. A local fake camera on
/// 127.0.0.1, a scripted counter, the in-memory backend and the FakePLC; no PLC, no camera.
/// </summary>
public class BottleTriggerTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    // --- the counter --------------------------------------------------------------------------------

    [Fact]
    public void The_first_reading_is_where_counting_starts_and_each_step_is_that_many_bottles()
    {
        var counter = new BottleCounter();

        Assert.Equal(new CounterStep(CounterStepKind.Baseline), counter.Observe(500));
        Assert.Equal(new CounterStep(CounterStepKind.Unchanged), counter.Observe(500));
        Assert.Equal(new CounterStep(CounterStepKind.Bottles, 1), counter.Observe(501));
        Assert.Equal(new CounterStep(CounterStepKind.Bottles, 3), counter.Observe(504));
    }

    [Fact]
    public void The_counter_wraps_from_its_last_value_to_zero()
    {
        var counter = new BottleCounter();
        counter.Observe(32767);

        Assert.Equal(new CounterStep(CounterStepKind.Bottles, 1), counter.Observe(-32768));
        counter.Observe(-1); // 65535 as an unsigned word: a reset (too far), then counting from there
        Assert.Equal(new CounterStep(CounterStepKind.Bottles, 2), counter.Observe(1));
    }

    [Theory]
    [InlineData(100, 99)]   // went back
    [InlineData(100, 0)]    // reset by the PLC
    [InlineData(100, 200)]  // implausibly many in a few ms
    public void A_counter_that_goes_back_or_jumps_far_is_a_reset_and_counting_starts_again(short before, short after)
    {
        var counter = new BottleCounter();
        counter.Observe(before);

        Assert.Equal(new CounterStep(CounterStepKind.Reset), counter.Observe(after));
        Assert.Equal(new CounterStep(CounterStepKind.Bottles, 1), counter.Observe((short)(after + 1)));
    }

    // --- the settings -------------------------------------------------------------------------------

    [Theory]
    [InlineData("", null)]
    [InlineData("D200", null)]
    [InlineData("d7999", null)]
    [InlineData("M100", "D register")]
    [InlineData("D200.3", "D register")]
    [InlineData("X10", "D register")]
    [InlineData("200", "D register")]
    public void The_counter_must_be_a_d_register_or_empty(string device, string? problem)
    {
        var found = BottleTriggerSettings.CounterProblem(device);

        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found);
        }
    }

    [Theory]
    [InlineData("D200", "", null)]
    [InlineData("D200", "d201", null)]
    [InlineData("D200", "M5", "D register")]
    [InlineData("D200", "D201.1", "D register")]
    [InlineData("", "D201", "needs a bottle counter")]
    [InlineData("D200", "d200", "not be the bottle counter")]
    public void The_bottle_number_register_is_a_d_register_other_than_the_counter_and_needs_one(string counter, string number, string? problem)
    {
        var found = BottleTriggerSettings.NumberProblem(counter, number);

        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found);
        }
    }

    [Fact]
    public void No_counter_is_no_trigger_mode_and_a_counter_needs_mx_component()
    {
        Assert.Null(BottleTriggerSettings.From(new MachineOptions(), out var off));
        Assert.Null(off);

        Assert.Null(BottleTriggerSettings.From(new MachineOptions { BottleCounter = "D200" }, out var simulated));
        Assert.Contains("Simulated", simulated);

        var settings = BottleTriggerSettings.From(
            new MachineOptions { Source = MachineOptions.MxComponent, BottleCounter = "d200", CameraAnswerMilliseconds = 400 }, out var none);
        Assert.Null(none);
        Assert.Equal(new BottleTriggerSettings("D200", TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(400)), settings);

        var numbered = BottleTriggerSettings.From(
            new MachineOptions { Source = MachineOptions.MxComponent, BottleCounter = "D200", BottleNumber = " d201 " }, out _);
        Assert.Equal("D201", numbered!.NumberDevice);
        Assert.Null(BottleTriggerSettings.From(
            new MachineOptions { Source = MachineOptions.MxComponent, BottleCounter = "D200", BottleNumber = "D200" }, out var same));
        Assert.Contains("not be the bottle counter", same);
    }

    [Fact]
    public void The_counter_and_answer_time_are_saved_with_the_machine_link_and_old_files_keep_trigger_mode_off()
    {
        var folder = Path.Combine(Path.GetTempPath(), "stv2-trigger-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MachineSettingsStore(folder);
            Assert.Null(store.Save(new MachineOptions
            {
                Source = MachineOptions.MxComponent, LogicalStationNumber = 1, BottleCounter = "d200", CameraAnswerMilliseconds = 300,
                BottleNumber = "d201",
            }));
            var loaded = store.Load(new MachineOptions());
            Assert.Equal(("D200", 300, "D201"), (loaded.BottleCounter, loaded.CameraAnswerMilliseconds, loaded.BottleNumber));
            Assert.NotNull(store.Save(new MachineOptions { Source = MachineOptions.MxComponent, BottleCounter = "D200", BottleNumber = "D200" }));

            Assert.NotNull(store.Save(new MachineOptions { Source = MachineOptions.MxComponent, BottleCounter = "M100" }));
            Assert.NotNull(store.Save(new MachineOptions { Source = MachineOptions.MxComponent, CameraAnswerMilliseconds = 5 }));

            File.WriteAllText(store.FilePath, """{"Format":1,"Source":"MxComponent","LogicalStationNumber":1}""");
            Assert.Equal(("", 500, ""), (store.Load(new MachineOptions()).BottleCounter, store.Load(new MachineOptions()).CameraAnswerMilliseconds,
                store.Load(new MachineOptions()).BottleNumber));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- pairing answers with bottles ---------------------------------------------------------------

    private static CameraFrame Frame(string line) => CameraLineParser.ParseText(line).Frame!;

    [Fact]
    public void An_answer_is_paired_once_by_its_seq_and_nothing_else_is_paired()
    {
        var book = new BottleAnswerBook();
        var bottle = new BottleArrivedEvent(7, DateTimeOffset.UnixEpoch, 1234);
        book.Arrived(bottle);

        Assert.Null(book.Answer(Frame("OCR=1;Score=90;Count=1")));
        Assert.Null(book.Answer(Frame("OCR=1;Score=90;Count=1;Seq=8")));
        Assert.Null(book.Answer(Frame("OCR=1;Score=90;Count=1;Seq=x")));
        Assert.Same(bottle, book.Answer(Frame("OCR=1;Score=90;Count=1;Img=3;Seq=7")));
        Assert.Null(book.Answer(Frame("OCR=1;Score=90;Count=1;Seq=7"))); // a second answer
        Assert.Null(book.Due(new BottleAnswerDueEvent(7, BottleAnswerDueEvent.NoAnswer, DateTimeOffset.UnixEpoch)));
    }

    [Fact]
    public void A_bottle_without_an_answer_becomes_a_no_read_that_says_why()
    {
        var book = new BottleAnswerBook();
        book.Arrived(new BottleArrivedEvent(3, DateTimeOffset.UnixEpoch, 99));

        var (bottle, noRead) = book.Due(new BottleAnswerDueEvent(3, BottleAnswerDueEvent.NotSent, DateTimeOffset.UnixEpoch))!.Value;

        Assert.Equal(99, bottle.Timestamp);
        var frame = noRead.Frame!;
        Assert.Equal(("", 0m, 0), (frame.Barcode, frame.CameraScore, frame.CameraCount));
        Assert.Equal([("Seq", "3"), ("Answer", "NOT_SENT")], frame.Fields.Select(f => (f.Name, f.Value)));
        Assert.Equal(0, book.Waiting);
    }

    // --- end to end through the Camera feed ----------------------------------------------------------

    /// <summary>A bottle counter the test moves by hand; can be made unreadable.</summary>
    private sealed class ScriptedCounter : IMachineWordReader, IBottleCounterSource
    {
        private int _value = 1000;

        public volatile bool Broken;

        public List<string> Devices { get; } = [];

        // The loop keeps reading while a test looks: copy under the same lock.
        public string[] DevicesRead()
        {
            lock (Devices)
            {
                return [.. Devices];
            }
        }

        public void Add(int bottles) => Interlocked.Add(ref _value, bottles);

        public string Source => "scripted";

        public bool IsSimulated => false;

        public string? Unavailable() => null;

        public IMachineWordReader Open(MachineOptions options) => this;

        public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken)
        {
            if (Broken)
            {
                throw new MachineReadException("synthetic: the PLC did not answer.");
            }

            lock (Devices)
            {
                Devices.AddRange(devices);
            }

            return Task.FromResult<IReadOnlyDictionary<string, short>>(
                new Dictionary<string, short> { [devices[0]] = (short)Volatile.Read(ref _value) });
        }

        public Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The bottle counter is never written.");

        public void Dispose()
        {
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly object _gate = new();

        public Rig(MachineOptions machine, IBottleCounterSource? counters)
        {
            var factory = Backend.AddFactory("F1");
            Product = Backend.AddProduct(factory, "P-50-12");
            Batch = Backend.AddBatch(factory, "B1");
            Station = FakeStation.Over(Backend);
            Feed = new CameraFeed(
                CameraSourceConfiguration.Fixed(new CameraOptions
                {
                    Mode = CameraOptions.SickTcpMode, RealDeviceConnectionApproved = true, Host = "127.0.0.1", Port = Server.Port,
                    ConnectTimeoutSeconds = 2, ReconnectDelayMilliseconds = 100, MaxReconnectDelayMilliseconds = 400,
                }),
                Station.Console, TimeProvider.System, NullLogger<CameraFeed>.Instance, NullLogger<SickCameraTcpAdapter>.Instance,
                machine: () => machine, counters: counters, timing: Timing);
            Feed.ScanProcessed += (_, r) => { lock (_gate) { Processed.Add(r); } };
            Feed.FaultReceived += (_, f) => { lock (_gate) { Faults.Add(f); } };
        }

        public FakeSickCameraServer Server { get; } = new();
        public BottleTimingLog Timing { get; } = new(
            Path.Combine(Path.GetTempPath(), "stv2-timing-" + Guid.NewGuid().ToString("N")), NullLogger<BottleTimingLog>.Instance);
        public ConsoleBackend Backend { get; } = new();
        public Guid Product { get; }
        public Guid Batch { get; }
        public FakeStation Station { get; }
        public CameraFeed Feed { get; }
        public List<ConsoleScanResult> Processed { get; } = [];
        public List<InputFault> Faults { get; } = [];

        public T Read<T>(Func<Rig, T> read)
        {
            lock (_gate)
            {
                return read(this);
            }
        }

        public async Task<bool> StartProductionAsync()
        {
            Assert.True((await Station.Console.LoadFactoriesAsync(None)).Ok);
            Assert.True((await Station.Console.SelectProductAsync(Product, None)).Ok);
            Assert.True(Station.Console.SelectBatch(Batch).Ok);
            Assert.True(Station.Console.LockBatch().Ok);
            if (Feed.StartBlocker is not null)
            {
                return false;
            }

            Assert.True((await Station.Console.StartAsync(None)).Ok);
            await Feed.StartAsync();
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            await Feed.DisposeAsync();
            Server.Dispose();
            if (Directory.Exists(Timing.Directory))
            {
                Directory.Delete(Timing.Directory, recursive: true);
            }
        }
    }

    private static MachineOptions Machine(string counter = "D200", int answer = 400, string number = "") => new()
    {
        Source = MachineOptions.MxComponent, LogicalStationNumber = 1, BottleCounter = counter, CameraAnswerMilliseconds = answer,
        BottleNumber = number,
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for: {what}");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>The next line the camera received from Smart Track.</summary>
    private static async Task<string> ReceiveLineAsync(Socket camera)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await camera.ReceiveAsync(one, SocketFlags.None, timeout.Token);
            Assert.Equal(1, read);
            if (one[0] == (byte)'\n')
            {
                return Encoding.ASCII.GetString([.. bytes]);
            }

            bytes.Add(one[0]);
        }
    }

    private static async Task<(Rig Rig, ScriptedCounter Counter, Socket Camera)> RunningAsync(int answer = 400, string number = "")
    {
        var counter = new ScriptedCounter();
        var rig = new Rig(Machine(answer: answer, number: number), counter);
        Assert.True(await rig.StartProductionAsync());
        var camera = await rig.Server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "connected");
        await WaitUntilAsync(() => counter.DevicesRead().Length > 2, "the counter is being read");
        return (rig, counter, camera);
    }

    [Fact]
    public async Task Each_bottle_gets_one_trigger_and_its_answer_is_its_one_scan()
    {
        var (rig, counter, camera) = await RunningAsync();
        await using var _ = rig;
        using var __ = camera;
        Assert.Contains("one picture per bottle (counter D200)", rig.Feed.Status.Text);
        Assert.All(counter.DevicesRead(), device => Assert.Equal("D200", device));

        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=1", await ReceiveLineAsync(camera));
        await FakeSickCameraServer.SendAsync(camera, "OCR=PASS-417017;Score=99.7;Count=12;Img=1;Seq=1\n");
        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=2", await ReceiveLineAsync(camera));
        await FakeSickCameraServer.SendAsync(camera, "OCR=SYN-RED;Score=10;Count=12;Img=2;Seq=2\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 2, "2 scans");
        await Task.Delay(600); // past both answer times: an answered bottle gets no NO_READ

        var processed = rig.Read(r => r.Processed.ToList());
        Assert.Equal(["PASS-417017", "SYN-RED"], processed.Select(p => p.Scan.Observation.Barcode));
        Assert.Equal([ScanStatus.Pass, ScanStatus.Red], processed.Select(p => p.Outcome.Status));
        Assert.Equal(1, rig.Station.Plc.InvocationCount);
        Assert.Empty(rig.Read(r => r.Faults.ToList()));
        // The bottle's moment is the scan's monotonic time (the Reject time window runs from it).
        Assert.All(processed, p => Assert.NotNull(p.Scan.Observation.CapturedTimestamp));
        // Without a number register the Reject carries no bottle number.
        Assert.Null(Assert.Single(rig.Station.Plc.Calls).Bottle);
    }

    [Fact]
    public async Task With_a_number_register_each_reject_carries_its_bottles_counter_value()
    {
        var (rig, counter, camera) = await RunningAsync(answer: 300, number: "D201");
        await using var _ = rig;
        using var __ = camera;
        Assert.Contains("bottle number to D201", rig.Feed.Status.Text);

        // The counter starts at 1000: these bottles are 1001 (PASS), 1002 (RED) and 1003 (no answer: NO_READ).
        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=1", await ReceiveLineAsync(camera));
        await FakeSickCameraServer.SendAsync(camera, "OCR=PASS-417017;Score=99.7;Count=12;Seq=1\n");
        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=2", await ReceiveLineAsync(camera));
        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=3", await ReceiveLineAsync(camera));
        // The RED answer comes after the next bottle was counted: it is still bottle 1002's.
        await FakeSickCameraServer.SendAsync(camera, "OCR=SYN-RED;Score=10;Count=12;Seq=2\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 3, "3 scans");

        Assert.Equal(
            [new RejectBottle("D201", 1002), new RejectBottle("D201", 1003)],
            rig.Station.Plc.Calls.Select(call => call.Bottle));
        var processed = rig.Read(r => r.Processed.ToList());
        Assert.Equal([ScanStatus.Pass, ScanStatus.Red, ScanStatus.NoRead], processed.Select(p => p.Outcome.Status));
        Assert.Equal(new RejectBottle("D201", 1001), processed[0].Scan.Observation.Bottle);
        // Timing metadata: never sent to the backend.
        Assert.All(rig.Backend.To(HttpMethod.Post, "/scan-events"), request => Assert.DoesNotContain("D201", request.Json.GetRawText()));

        // One timing row per bottle, numbers only: written when the feed closes at the latest.
        Assert.Contains("ms from counter to Reject", rig.Feed.Status.Text);
        await rig.Feed.DisposeAsync();
        var lines = File.ReadAllLines(rig.Timing.PathFor(DateTimeOffset.UtcNow));
        Assert.Equal(BottleTimingRow.Header, lines[0]);
        var rows = lines.Skip(1).Select(line => line.Split(',')).ToList();
        Assert.Equal(["1", "2", "3"], rows.Select(r => r[1]));
        Assert.Equal(["1001", "1002", "1003"], rows.Select(r => r[2]));
        Assert.Equal(["PASS", "RED", "NO_READ"], rows.Select(r => r[3]));
        Assert.Equal(["OK", "OK", "NONE"], rows.Select(r => r[4]));
        // The camera time exists for an answer, the Reject time for a written Reject; the total always.
        Assert.Equal([true, true, false], rows.Select(r => r[6].Length > 0));
        Assert.Equal([false, true, true], rows.Select(r => r[7].Length > 0));
        Assert.All(rows, r => Assert.True(double.Parse(r[8], System.Globalization.CultureInfo.InvariantCulture) >= 0));
        // The NO_READ waited for its answer time (300 ms) before it was decided.
        Assert.True(double.Parse(rows[2][8], System.Globalization.CultureInfo.InvariantCulture) >= 290);
        Assert.Equal(["NotRequired", "Dispatched", "Dispatched"], rows.Select(r => r[9]));
        Assert.DoesNotContain(lines, line => line.Contains("PASS-417017", StringComparison.Ordinal) || line.Contains("SYN-RED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bottle_without_an_answer_is_a_no_read_and_is_rejected_and_a_late_answer_is_not_a_scan()
    {
        var (rig, counter, camera) = await RunningAsync(answer: 150);
        await using var _ = rig;
        using var __ = camera;

        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=1", await ReceiveLineAsync(camera));
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 1, "the NO_READ");
        await FakeSickCameraServer.SendAsync(camera, "OCR=PASS-LATE;Score=99;Count=12;Seq=1\n");
        await WaitUntilAsync(() => rig.Read(r => r.Faults.Count) == 1, "the late answer's fault");

        var noRead = Assert.Single(rig.Read(r => r.Processed.ToList()));
        Assert.Equal("", noRead.Scan.Observation.Barcode);
        Assert.Equal(ScanStatus.NoRead, noRead.Outcome.Status);
        Assert.Equal(DispatchStatus.Dispatched, noRead.Outcome.Dispatch.Status);
        Assert.Equal(1, rig.Station.Plc.InvocationCount);
        var sent = Assert.Single(rig.Backend.To(HttpMethod.Post, "/scan-events")).Json.GetProperty("camera_fields");
        Assert.Contains("\"Answer\"", sent.GetRawText());
        Assert.Contains("\"NONE\"", sent.GetRawText());
        var fault = Assert.Single(rig.Read(r => r.Faults.ToList()));
        Assert.Equal(InputFaultKind.BottleTrigger, fault.Kind);
        Assert.Contains("too late", fault.Message);
    }

    [Fact]
    public async Task An_answer_without_seq_is_a_fault_and_the_bottle_still_gets_its_no_read()
    {
        var (rig, counter, camera) = await RunningAsync(answer: 200);
        await using var _ = rig;
        using var __ = camera;

        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=1", await ReceiveLineAsync(camera));
        await FakeSickCameraServer.SendAsync(camera, "OCR=PASS-NOSEQ;Score=99;Count=12\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 1, "the NO_READ");

        Assert.Equal(ScanStatus.NoRead, Assert.Single(rig.Read(r => r.Processed.ToList())).Outcome.Status);
        Assert.Equal(InputFaultKind.BottleTrigger, Assert.Single(rig.Read(r => r.Faults.ToList())).Kind);
    }

    [Fact]
    public async Task Bottles_counted_together_are_reported_as_missed_and_only_the_last_one_is_triggered()
    {
        var (rig, counter, camera) = await RunningAsync();
        await using var _ = rig;
        using var __ = camera;

        counter.Add(3);
        Assert.Equal("TRIGGER;Seq=1", await ReceiveLineAsync(camera));
        await FakeSickCameraServer.SendAsync(camera, "OCR=PASS-1;Score=99;Count=12;Seq=1\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 1, "1 scan");

        var fault = Assert.Single(rig.Read(r => r.Faults.ToList()));
        Assert.StartsWith("2 bottle(s) passed without a picture", fault.Message);
        Assert.Equal(1, rig.Station.Console.Counters.Fault);
    }

    [Fact]
    public async Task A_counter_that_cannot_be_read_is_one_fault_until_it_can_again()
    {
        var (rig, counter, camera) = await RunningAsync();
        await using var _ = rig;
        using var __ = camera;

        counter.Broken = true;
        await WaitUntilAsync(() => rig.Read(r => r.Faults.Count) == 1, "the read fault");
        await Task.Delay(300);
        counter.Broken = false;
        counter.Add(1);
        Assert.Equal("TRIGGER;Seq=1", await ReceiveLineAsync(camera));

        var fault = Assert.Single(rig.Read(r => r.Faults.ToList()));
        Assert.Contains("cannot be read", fault.Message);
    }

    [Fact]
    public async Task With_the_camera_not_connected_a_bottle_is_a_no_read_at_once()
    {
        var counter = new ScriptedCounter();
        await using var rig = new Rig(Machine(answer: 5000), counter);
        rig.Server.Dispose(); // nothing listens: the trigger cannot be sent
        Assert.True(await rig.StartProductionAsync());
        await WaitUntilAsync(() => counter.DevicesRead().Length > 2, "the counter is being read");

        counter.Add(1);
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 1, "the NO_READ");

        var noRead = Assert.Single(rig.Read(r => r.Processed.ToList()));
        Assert.Equal(ScanStatus.NoRead, noRead.Outcome.Status);
        Assert.Contains("NOT_SENT", rig.Backend.To(HttpMethod.Post, "/scan-events")[0].Json.GetProperty("camera_fields").GetRawText());
    }

    [Fact]
    public async Task A_counter_that_cannot_be_used_blocks_production_and_no_counter_keeps_the_camera_as_before()
    {
        await using (var simulated = new Rig(new MachineOptions { BottleCounter = "D200" }, new ScriptedCounter()))
        {
            Assert.Contains("Simulated", simulated.Feed.StartBlocker);
            Assert.False(await simulated.StartProductionAsync());
        }

        await using (var noSource = new Rig(Machine(), counters: null))
        {
            Assert.Contains("cannot read the bottle counter", noSource.Feed.StartBlocker);
        }

        var counter = new ScriptedCounter();
        await using var plain = new Rig(new MachineOptions { Source = MachineOptions.MxComponent }, counter);
        Assert.Null(plain.Feed.StartBlocker);
        Assert.True(await plain.StartProductionAsync());
        using var camera = await plain.Server.AcceptAsync();
        await FakeSickCameraServer.SendAsync(camera, "OCR=PASS-PLAIN;Score=90;Count=12\n");
        await WaitUntilAsync(() => plain.Read(r => r.Processed.Count) == 1, "a scan without trigger mode");
        Assert.Empty(counter.DevicesRead());
        Assert.DoesNotContain("per bottle", plain.Feed.Status.Text);
    }
}
