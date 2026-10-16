using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The real Camera wired to the operator Console (Phase 2): selection, Start/Stop,
/// order, disconnection and restart. Local fake SICK server on 127.0.0.1 and the
/// in-memory backend; no real Camera, no PLC.
/// </summary>
public class CameraFeedTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed class Rig : IAsyncDisposable
    {
        private readonly object _gate = new();

        public Rig(CameraOptions options)
        {
            var factory = Backend.AddFactory("F1");
            Product = Backend.AddProduct(factory, "P-50-12");
            Batch = Backend.AddBatch(factory, "B1");
            Station = FakeStation.Over(Backend);
            Feed = new CameraFeed(
                Options.Create(options), Station.Console, TimeProvider.System,
                NullLogger<CameraFeed>.Instance, NullLogger<SickCameraTcpAdapter>.Instance);
            Feed.StatusChanged += (_, s) => { lock (_gate) { Statuses.Add(s); } };
            Feed.ScanEmitted += (_, s) => { lock (_gate) { Order.Add($"emitted {s.Observation.Barcode}"); } };
            Feed.ScanProcessed += (_, r) => { lock (_gate) { Processed.Add(r); Order.Add($"processed {r.Scan.Observation.Barcode}"); } };
            Feed.FaultReceived += (_, f) => { lock (_gate) { Faults.Add(f); } };
        }

        public ConsoleBackend Backend { get; } = new();
        public Guid Product { get; }
        public Guid Batch { get; }
        public FakeStation Station { get; }
        public CameraFeed Feed { get; }
        public List<CameraFeedStatus> Statuses { get; } = [];
        public List<string> Order { get; } = [];
        public List<ConsoleScanResult> Processed { get; } = [];
        public List<InputFault> Faults { get; } = [];

        public T Read<T>(Func<Rig, T> read)
        {
            lock (_gate)
            {
                return read(this);
            }
        }

        public async Task StartProductionAsync()
        {
            if (Station.Console.Factory is null)
            {
                Assert.True((await Station.Console.LoadFactoriesAsync(None)).Ok);
                Assert.True((await Station.Console.SelectProductAsync(Product, None)).Ok);
                Assert.True(Station.Console.SelectBatch(Batch).Ok);
                Assert.True(Station.Console.LockBatch().Ok);
            }

            Assert.True((await Station.Console.StartAsync(None)).Ok);
            await Feed.StartAsync();
        }

        public async Task StopProductionAsync()
        {
            Assert.True(Station.Console.Stop().Ok);
            await Feed.StopAsync();
        }

        public int ScanPosts => Backend.To(HttpMethod.Post, "/scan-events").Count;

        public ValueTask DisposeAsync() => Feed.DisposeAsync();
    }

    private static CameraOptions Real(int port, bool approved = true, string host = "127.0.0.1") => new()
    {
        Mode = CameraOptions.SickTcpMode, RealDeviceConnectionApproved = approved, Host = host, Port = port,
        ConnectTimeoutSeconds = 2, ReconnectDelayMilliseconds = 100, MaxReconnectDelayMilliseconds = 400,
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

            await Task.Delay(20);
        }
    }

    /// <summary>True when a client connects within the time (the server accepts it); false otherwise.</summary>
    private static async Task<Socket?> TryAcceptAsync(FakeSickCameraServer server, TimeSpan within)
    {
        var accept = server.AcceptAsync();
        var finished = await Task.WhenAny(accept, Task.Delay(within));
        return finished == accept ? await accept : null;
    }

    [Fact]
    public async Task Fake_mode_is_the_default_and_starting_production_connects_nothing()
    {
        await using var rig = new Rig(new CameraOptions());

        await rig.StartProductionAsync();

        Assert.False(rig.Feed.UsesRealCamera);
        Assert.Equal(CameraFeedState.Fake, rig.Feed.Status.State);
        Assert.Empty(rig.Read(r => r.Statuses.ToList()));
        // The FakeCamera path is untouched.
        var emission = rig.Station.Console.EmitFrame("OCR=PASS-F1;Score=90;Count=12");
        var result = await rig.Station.Console.ProcessAsync(emission!.Scan!, None);
        Assert.Equal(ScanStatus.Pass, result.Outcome.Status);
        Assert.Equal(1, rig.ScanPosts);
    }

    [Fact]
    public async Task The_real_camera_without_the_owner_approval_is_never_connected()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Real(server.Port, approved: false));

        await rig.StartProductionAsync();

        Assert.False(rig.Feed.UsesRealCamera);
        Assert.Null(await TryAcceptAsync(server, TimeSpan.FromMilliseconds(800)));
    }

    [Fact]
    public async Task Start_connects_once_stop_closes_the_connection_and_shows_the_states()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Real(server.Port));
        Assert.Equal(CameraFeedState.Stopped, rig.Feed.Status.State);

        await rig.StartProductionAsync();
        using var connection = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "Connected");
        await rig.Feed.StartAsync(); // a second start while running: no second adapter
        Assert.Null(await TryAcceptAsync(server, TimeSpan.FromMilliseconds(600)));

        await rig.StopProductionAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await connection.ReceiveAsync(new byte[8], SocketFlags.None, timeout.Token));
        Assert.Equal(CameraFeedState.Stopped, rig.Feed.Status.State);
        var states = rig.Read(r => r.Statuses.Select(s => s.State).ToList());
        Assert.Equal([CameraFeedState.Connecting, CameraFeedState.Connected], states.Take(2));
        Assert.Equal(CameraFeedState.Stopped, states[^1]);
    }

    [Fact]
    public async Task Received_results_go_through_the_console_in_order_with_the_exact_barcode()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Real(server.Port));
        await rig.StartProductionAsync();
        using var connection = await server.AcceptAsync();

        // Scripted in-memory backend: "PASS…" PASS, a repeat DUPLICATE, empty NO_READ, other RED.
        await FakeSickCameraServer.SendAsync(connection,
            "OCR=PASS-00114503;Score=90;Count=12\nOCR=00720;Score=10;Count=12\nOCR=;Score=0;Count=0\nOCR=PASS-00114503;Score=95;Count=12\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 4, "4 processed scans");

        var processed = rig.Read(r => r.Processed.ToList());
        Assert.Equal(["PASS-00114503", "00720", "", "PASS-00114503"], processed.Select(p => p.Scan.Observation.Barcode));
        Assert.Equal(
            [ScanStatus.Pass, ScanStatus.Red, ScanStatus.NoRead, ScanStatus.Red],
            processed.Select(p => p.Outcome.Status));
        Assert.Equal(
            [DispatchStatus.NotRequired, DispatchStatus.Dispatched, DispatchStatus.NotRequired, DispatchStatus.Dispatched],
            processed.Select(p => p.Outcome.Dispatch.Status));
        Assert.Equal(2, rig.Station.Plc.InvocationCount);
        Assert.Equal(
            ["PASS-00114503", "00720", "", "PASS-00114503"],
            rig.Backend.To(HttpMethod.Post, "/scan-events").Select(p => p.Json.GetProperty("barcode").GetString()));
        // One at a time: each scan is processed before the next one is emitted.
        Assert.Equal(
            ["emitted PASS-00114503", "processed PASS-00114503", "emitted 00720", "processed 00720", "emitted ",
             "processed ", "emitted PASS-00114503", "processed PASS-00114503"],
            rig.Read(r => r.Order.ToList()));
        Assert.All(processed, p => Assert.Equal(rig.Product, p.Scan.Product.Id));
        Assert.All(processed, p => Assert.Equal(rig.Batch, p.Scan.Batch.Id));
    }

    [Fact]
    public async Task An_unreadable_result_is_a_fault_and_a_lost_connection_is_one_fault_and_never_a_scan()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Real(server.Port));
        await rig.StartProductionAsync();
        var first = await server.AcceptAsync();
        await FakeSickCameraServer.SendAsync(first, "OCR=SYN-1;Score=x;Count=3\n");
        await WaitUntilAsync(() => rig.Read(r => r.Faults.Count) == 1, "malformed fault");

        FakeSickCameraServer.Reset(first);
        await WaitUntilAsync(() => rig.Read(r => r.Faults.Count) == 2, "disconnection fault");
        await WaitUntilAsync(() => rig.Feed.Status.State is CameraFeedState.Disconnected or CameraFeedState.Connecting, "disconnected");

        var faults = rig.Read(r => r.Faults.ToList());
        Assert.Equal([InputFaultKind.MalformedMessage, InputFaultKind.Disconnected], faults.Select(f => f.Kind));
        Assert.Equal(0, rig.ScanPosts);
        Assert.Empty(rig.Read(r => r.Processed.ToList()));
        Assert.Equal(2, rig.Station.Console.Counters.Fault);

        // Reconnects by itself; the next real result is processed once.
        using var second = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "reconnected");
        await FakeSickCameraServer.SendAsync(second, "OCR=PASS-2;Score=90;Count=12\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 1, "1 processed scan");
        Assert.Equal(1, rig.ScanPosts);
        Assert.Equal(2, rig.Read(r => r.Faults.Count));
    }

    [Fact]
    public async Task Stop_and_start_again_use_one_new_connection_and_never_duplicate_a_result()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Real(server.Port));
        await rig.StartProductionAsync();
        using (var first = await server.AcceptAsync())
        {
            await FakeSickCameraServer.SendAsync(first, "OCR=PASS-A;Score=90;Count=12\n");
            await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 1, "first scan");
            await rig.StopProductionAsync();
        }

        await rig.StartProductionAsync();
        using var second = await server.AcceptAsync();
        Assert.Null(await TryAcceptAsync(server, TimeSpan.FromMilliseconds(600)));
        await FakeSickCameraServer.SendAsync(second, "OCR=PASS-B;Score=90;Count=12\n");
        await WaitUntilAsync(() => rig.Read(r => r.Processed.Count) == 2, "second scan");
        await Task.Delay(300);

        Assert.Equal(["PASS-A", "PASS-B"], rig.Read(r => r.Processed.Select(p => p.Scan.Observation.Barcode).ToList()));
        Assert.Equal(2, rig.ScanPosts);
        Assert.Equal(2, rig.Read(r => r.Order.Count(o => o.StartsWith("emitted", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task A_result_still_in_transit_when_production_stops_is_not_submitted()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Real(server.Port));
        await rig.StartProductionAsync();
        using var connection = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "Connected");

        Assert.True(rig.Station.Console.Stop().Ok);
        await FakeSickCameraServer.SendAsync(connection, "OCR=PASS-LATE;Score=90;Count=12\n");
        await WaitUntilAsync(() => rig.Feed.FramesNotSubmitted == 1, "frame not submitted");
        await rig.Feed.StopAsync();

        Assert.Equal(0, rig.ScanPosts);
        Assert.Empty(rig.Read(r => r.Processed.ToList()));
    }

    [Fact]
    public async Task An_unusable_real_camera_configuration_shows_an_error_and_connects_nothing()
    {
        await using var rig = new Rig(Real(8500, host: "camera.local"));

        await rig.StartProductionAsync();

        Assert.True(rig.Feed.UsesRealCamera);
        Assert.Equal(CameraFeedState.Error, rig.Feed.Status.State);
        Assert.Contains("ERROR", rig.Feed.Status.Text);
    }

    [Fact]
    public async Task The_host_provides_one_camera_feed_and_disposes_it_with_the_container()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmartTrack:Environment"] = "Development", ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
                ["SmartTrack:StateDirectory"] = FakeStation.NewStateDirectory(),
            })
            .Build();
        var provider = new ServiceCollection().AddLogging().AddSmartTrackClientCore(configuration).BuildServiceProvider();

        var feed = provider.GetRequiredService<CameraFeed>();
        Assert.Same(feed, provider.GetRequiredService<CameraFeed>());
        Assert.Equal(CameraFeedState.Fake, feed.Status.State);

        // Synchronous, as the client host does at exit: must not throw for the feed (it is IDisposable too).
        var exception = Record.Exception(provider.Dispose);
        Assert.Null(exception);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Disposing_at_exit_closes_the_connection_and_the_feed_cannot_start_again()
    {
        using var server = new FakeSickCameraServer();
        var rig = new Rig(Real(server.Port));
        await rig.StartProductionAsync();
        using var connection = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "Connected");

        rig.Feed.Dispose(); // the host's synchronous disposal at client exit

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await connection.ReceiveAsync(new byte[8], SocketFlags.None, timeout.Token));
        await Assert.ThrowsAsync<ObjectDisposedException>(rig.Feed.StartAsync);
        await rig.Feed.DisposeAsync(); // a second disposal is harmless
    }
}
