using System.Net;
using System.Net.Sockets;
using System.Text;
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
/// A local stand-in for the SICK InspectorP611 result server: 127.0.0.1 only, on a
/// port chosen by the system. Never a real device or address.
/// </summary>
internal sealed class FakeSickCameraServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public FakeSickCameraServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public int Port { get; }

    public async Task<Socket> AcceptAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await _listener.AcceptSocketAsync(timeout.Token);
    }

    public static async Task SendAsync(Socket connection, string text) =>
        await connection.SendAsync(Encoding.UTF8.GetBytes(text), SocketFlags.None);

    /// <summary>Closes like a powered-off or unplugged camera: reset, no orderly close.</summary>
    public static void Reset(Socket connection)
    {
        connection.LingerState = new LingerOption(true, 0);
        connection.Close();
    }

    public void Dispose() => _listener.Stop();
}

/// <summary>
/// The real SICK Camera adapter (Phase 2, development): SICK string-formatter
/// parsing, the TCP transport against a local fake server, the configuration
/// safety switches, and real frames through the operator Console with the
/// in-memory backend. No real Camera, no network beyond 127.0.0.1.
/// </summary>
public class SickCameraTcpAdapterTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    internal static SickCameraTcpAdapter Adapter(int port) => new(
        new SickCameraEndpoint(
            IPAddress.Loopback, port, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)),
        TimeProvider.System, NullLogger.Instance);

    /// <summary>Every event read until <paramref name="until"/> holds for one (that one included).</summary>
    internal static async Task<List<CameraAdapterEvent>> ReadUntilAsync(
        SickCameraTcpAdapter adapter, Func<CameraAdapterEvent, bool> until)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var events = new List<CameraAdapterEvent>();
        while (true)
        {
            var next = await adapter.Events.ReadAsync(timeout.Token);
            events.Add(next);
            if (until(next))
            {
                return events;
            }
        }
    }

    private static bool Is(CameraAdapterEvent e, CameraConnectionState state) =>
        e is CameraConnectionEvent connection && connection.State == state;

    private static List<CameraFrame> Frames(IEnumerable<CameraAdapterEvent> events) =>
        [.. events.OfType<CameraFrameEvent>().Select(e => e.Result.Frame!)];

    private static CameraLineResult Single(string bytes)
    {
        var results = new CameraLineReader().Feed(Encoding.UTF8.GetBytes(bytes));
        return Assert.Single(results);
    }

    // --- SICK string formatter: OCR=<TextResult>;Score=<MatchScore>;Count=<NumChars>\n ------------

    [Fact]
    public void A_sick_result_keeps_the_ocr_text_exactly_with_its_leading_zeros()
    {
        var frame = Single("OCR=00114503;Score=85;Count=8\n").Frame!;

        Assert.Equal("00114503", frame.Barcode);
        Assert.Equal(85m, frame.CameraScore);
        Assert.Equal(8, frame.CameraCount);
        Assert.Empty(frame.Fields);
        Assert.Empty(frame.Issues);
    }

    [Fact]
    public void Spaces_inside_and_around_the_ocr_text_and_the_score_scale_are_kept_and_cr_lf_is_accepted()
    {
        var frame = Single("OCR= 0012 AB ;Score=85.50;Count=10\r\n").Frame!;

        Assert.Equal(" 0012 AB ", frame.Barcode);
        Assert.Equal("85.50", frame.CameraScore.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(10, frame.CameraCount);
    }

    [Fact]
    public void An_empty_ocr_result_is_a_frame_with_an_empty_barcode_the_backend_records_as_no_read()
    {
        var frame = Single("OCR=;Score=0;Count=0\n").Frame!;

        Assert.Equal("", frame.Barcode);
    }

    [Theory]
    [InlineData("OCR=00114503;Score=85\n", CameraFrameFaults.CoreMissing)]
    [InlineData("Score=85;Count=8\n", CameraFrameFaults.CoreMissing)]
    [InlineData("OCR=00114503;Score=abc;Count=8\n", CameraFrameFaults.ScoreInvalid)]
    [InlineData("OCR=00114503;Score=85;Count=-1\n", CameraFrameFaults.CountInvalid)]
    [InlineData("OCR=00114503;Score=85;Count=8;OCR=1\n", CameraFrameFaults.CoreDuplicated)]
    [InlineData("NoRead\n", CameraFrameFaults.CoreMissing)]
    public void An_incomplete_or_unreadable_result_is_an_input_fault_and_never_a_scan(string bytes, string fault)
    {
        var result = Single(bytes);

        Assert.True(result.IsFault);
        Assert.Equal(fault, result.FaultCode);
        Assert.Null(result.Frame);
    }

    [Fact]
    public void Several_results_in_one_read_and_one_result_split_across_reads_are_framed_in_order()
    {
        var reader = new CameraLineReader();
        var first = reader.Feed(Encoding.UTF8.GetBytes("OCR=A1;Score=90;Count=2\nOCR=A2;Score=91;Count=2\nOCR=00"));
        var rest = new List<CameraLineResult>();
        foreach (var b in Encoding.UTF8.GetBytes("7;Score=92;Count=3\n"))
        {
            rest.AddRange(reader.Feed([b]));
        }

        Assert.Equal(["A1", "A2"], first.Select(r => r.Frame!.Barcode));
        Assert.Equal("007", Assert.Single(rest).Frame!.Barcode);
        Assert.Null(reader.Close());
    }

    // --- TCP transport (local fake server) ------------------------------------------------------

    [Fact]
    public async Task Results_arrive_in_order_and_the_adapter_never_sends_anything_to_the_camera()
    {
        using var server = new FakeSickCameraServer();
        var adapter = Adapter(server.Port);
        adapter.Start();
        using var connection = await server.AcceptAsync();

        await FakeSickCameraServer.SendAsync(connection, "OCR=00114503;Score=85;Count=8\nOCR=SYN-2;Sco");
        await FakeSickCameraServer.SendAsync(connection, "re=40;Count=8\nOCR=;Score=0;Count=0\n");
        var events = await ReadUntilAsync(adapter, e => Frames([e]).Count > 0 && Frames([e])[0].Barcode == "");

        Assert.Equal(CameraConnectionState.Connecting, ((CameraConnectionEvent)events[0]).State);
        Assert.Equal(CameraConnectionState.Connected, ((CameraConnectionEvent)events[1]).State);
        Assert.Equal(["00114503", "SYN-2", ""], Frames(events).Select(f => f.Barcode));
        Assert.Equal(CameraConnectionState.Connected, adapter.State);

        await adapter.DisposeAsync();
        // The adapter closed its side without ever writing: the server reads end-of-stream, no byte.
        var buffer = new byte[16];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await connection.ReceiveAsync(buffer, SocketFlags.None, timeout.Token));
    }

    [Fact]
    public async Task A_closed_connection_is_a_disconnection_event_not_a_scan_and_the_adapter_reconnects()
    {
        using var server = new FakeSickCameraServer();
        await using var adapter = Adapter(server.Port);
        adapter.Start();
        using (var first = await server.AcceptAsync())
        {
            await FakeSickCameraServer.SendAsync(first, "OCR=SYN-1;Score=90;Count=5\n");
            first.Shutdown(SocketShutdown.Both);
        }

        var untilDown = await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Disconnected));
        Assert.Equal(["SYN-1"], Frames(untilDown).Select(f => f.Barcode));
        Assert.Equal(CameraConnectionReasons.ClosedByCamera, ((CameraConnectionEvent)untilDown[^1]).Reason);

        using var second = await server.AcceptAsync();
        var untilUp = await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Connected));
        // Between the disconnection and the new connection: no frame of any kind (no NO_READ, no fault).
        Assert.Empty(untilUp.OfType<CameraFrameEvent>());

        await FakeSickCameraServer.SendAsync(second, "OCR=SYN-2;Score=90;Count=5\n");
        var after = await ReadUntilAsync(adapter, e => e is CameraFrameEvent);
        Assert.Equal("SYN-2", Frames(after).Single().Barcode);
    }

    [Fact]
    public async Task A_reset_connection_is_a_disconnection_with_no_frame()
    {
        using var server = new FakeSickCameraServer();
        await using var adapter = Adapter(server.Port);
        adapter.Start();
        var connection = await server.AcceptAsync();
        await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Connected));

        FakeSickCameraServer.Reset(connection);
        var events = await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Disconnected));

        Assert.Empty(events.OfType<CameraFrameEvent>());
        Assert.Contains(
            ((CameraConnectionEvent)events[^1]).Reason,
            new[] { CameraConnectionReasons.ConnectionLost, CameraConnectionReasons.ClosedByCamera });
    }

    [Fact]
    public async Task A_result_cut_off_by_the_disconnection_is_an_input_fault_never_a_scan()
    {
        using var server = new FakeSickCameraServer();
        await using var adapter = Adapter(server.Port);
        adapter.Start();
        using (var connection = await server.AcceptAsync())
        {
            await FakeSickCameraServer.SendAsync(connection, "OCR=00114503;Score=8");
            connection.Shutdown(SocketShutdown.Both);
        }

        var events = await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Disconnected));

        var frame = Assert.Single(events.OfType<CameraFrameEvent>());
        Assert.True(frame.Result.IsFault);
        Assert.Equal(CameraFrameFaults.FrameNotTerminated, frame.Result.FaultCode);
    }

    [Fact]
    public async Task An_unreachable_camera_gives_failed_attempts_and_retries_but_never_a_frame()
    {
        int port;
        using (var closed = new FakeSickCameraServer())
        {
            port = closed.Port;
        }

        await using var adapter = Adapter(port);
        adapter.Start();
        var failures = 0;
        var events = await ReadUntilAsync(adapter, e =>
            e is CameraConnectionEvent { State: CameraConnectionState.Disconnected } && ++failures == 3);

        Assert.Empty(events.OfType<CameraFrameEvent>());
        // Windows retries a refused SYN for about 2 s, so a short connect timeout may end the attempt first.
        Assert.All(
            events.OfType<CameraConnectionEvent>().Where(e => e.State == CameraConnectionState.Disconnected),
            e => Assert.Contains(e.Reason, new[] { CameraConnectionReasons.ConnectFailed, CameraConnectionReasons.ConnectTimeout }));
        Assert.DoesNotContain(events, e => Is(e, CameraConnectionState.Connected));
    }

    [Fact]
    public async Task Stopping_closes_the_connection_reports_stopped_and_completes_the_events()
    {
        using var server = new FakeSickCameraServer();
        var adapter = Adapter(server.Port);
        adapter.Start();
        using var connection = await server.AcceptAsync();
        await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Connected));

        await adapter.DisposeAsync();

        var rest = new List<CameraAdapterEvent>();
        await foreach (var e in adapter.Events.ReadAllAsync())
        {
            rest.Add(e);
        }

        Assert.Equal(CameraConnectionReasons.Stopped, Assert.IsType<CameraConnectionEvent>(rest[^1]).Reason);
        Assert.DoesNotContain(rest, e => e is CameraFrameEvent);
        Assert.Equal(CameraConnectionState.Stopped, adapter.State);
        Assert.Throws<ObjectDisposedException>(adapter.Start);
    }

    // --- configuration safety -------------------------------------------------------------------

    private static readonly CameraOptionsValidator Validator = new();

    private static CameraOptions Real(string host = "192.0.2.10", int port = 8500, bool approved = true) => new()
    {
        Mode = CameraOptions.SickTcpMode, RealDeviceConnectionApproved = approved, Host = host, Port = port,
    };

    [Fact]
    public void The_default_is_the_fake_camera_and_the_real_adapter_cannot_be_created_from_it()
    {
        var defaults = new CameraOptions();

        Assert.Equal(CameraOptions.FakeMode, defaults.Mode);
        Assert.False(defaults.UsesRealCamera);
        Assert.False(defaults.RealDeviceConnectionApproved);
        Assert.Equal("", defaults.Host);
        Assert.True(Validator.Validate(null, defaults).Succeeded);
        Assert.Throws<InvalidOperationException>(() =>
            SickCameraTcpAdapter.Create(defaults, TimeProvider.System, NullLogger<SickCameraTcpAdapter>.Instance));
    }

    [Fact]
    public void Selecting_the_real_camera_without_the_owner_approval_is_refused()
    {
        var options = Real(approved: false);

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("RealDeviceConnectionApproved", result.FailureMessage);
        Assert.Throws<InvalidOperationException>(() =>
            SickCameraTcpAdapter.Create(options, TimeProvider.System, NullLogger<SickCameraTcpAdapter>.Instance));
    }

    [Theory]
    [InlineData("192.0.2.10", 8500, true)]
    [InlineData("127.0.0.1", 1, true)]
    [InlineData("", 8500, false)]
    [InlineData("camera.local", 8500, false)]
    [InlineData("192.0.2.10 ", 8500, false)]
    [InlineData("1", 8500, false)]
    [InlineData("0.0.0.0", 8500, false)]
    [InlineData("255.255.255.255", 8500, false)]
    [InlineData("224.0.0.1", 8500, false)]
    [InlineData("192.0.2.10", 0, false)]
    [InlineData("192.0.2.10", 65536, false)]
    public void The_real_camera_needs_a_literal_unicast_address_and_a_valid_port(string host, int port, bool valid)
    {
        Assert.Equal(valid, Validator.Validate(null, Real(host, port)).Succeeded);
    }

    [Fact]
    public void Unknown_modes_timeouts_and_backoff_outside_their_ranges_are_refused()
    {
        Assert.True(Validator.Validate(null, new CameraOptions { Mode = "sicktcp" }).Failed);
        Assert.True(Validator.Validate(null, new CameraOptions { ConnectTimeoutSeconds = 0 }).Failed);
        Assert.True(Validator.Validate(null, new CameraOptions { ReconnectDelayMilliseconds = 10 }).Failed);
        Assert.True(Validator.Validate(null, new CameraOptions { MaxReconnectDelayMilliseconds = 500 }).Failed);
    }

    [Fact]
    public async Task An_approved_configuration_creates_the_adapter_without_connecting_until_started()
    {
        using var server = new FakeSickCameraServer();
        var options = Real("127.0.0.1", server.Port);

        await using var adapter = SickCameraTcpAdapter.Create(options, TimeProvider.System, NullLogger<SickCameraTcpAdapter>.Instance);

        Assert.Equal(CameraConnectionState.Stopped, adapter.State);
        Assert.False(adapter.Events.TryRead(out _));
    }

    [Fact]
    public void Without_a_camera_section_the_client_uses_the_fake_camera_and_unknown_keys_are_refused()
    {
        static IOptions<CameraOptions> Resolve(Dictionary<string, string?> settings)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            return new ServiceCollection().AddSmartTrackClientCore(configuration).BuildServiceProvider()
                .GetRequiredService<IOptions<CameraOptions>>();
        }

        Assert.False(Resolve([]).Value.UsesRealCamera);
        Assert.Throws<InvalidOperationException>(() => Resolve(new() { ["Camera:Hostname"] = "192.0.2.10" }).Value);
        Assert.Throws<OptionsValidationException>(() => Resolve(new() { ["Camera:Mode"] = "SickTcp" }).Value);
    }

    // --- real frames through the operator Console (in-memory backend) -----------------------------

    /// <summary>Feeds the adapter's frames to the Console one by one, as received; returns what was processed.</summary>
    internal static async Task<List<ConsoleScanResult>> PumpAsync(
        SickCameraTcpAdapter adapter, ProductionConsole console, int frames, List<InputFault>? faults = null)
    {
        var results = new List<ConsoleScanResult>();
        var seen = 0;
        while (seen < frames)
        {
            var events = await ReadUntilAsync(adapter, e => e is CameraFrameEvent);
            var frame = (CameraFrameEvent)events[^1];
            seen++;
            var emission = console.EmitCameraResult(frame.Result, frame.At);
            if (emission?.Fault is { } fault)
            {
                faults?.Add(fault);
            }
            else if (emission?.Scan is { } scan)
            {
                results.Add(await console.ProcessAsync(scan, None));
            }
        }

        return results;
    }

    private static async Task<(ConsoleBackend Backend, FakeStation Station, Guid Product, Guid Batch)> RunningStationAsync()
    {
        var backend = new ConsoleBackend();
        var factory = backend.AddFactory("F1");
        var product = backend.AddProduct(factory, "P-50-12");
        var batch = backend.AddBatch(factory, "B1");
        var station = FakeStation.Over(backend);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        return (backend, station, product, batch);
    }

    [Fact]
    public void A_frame_received_while_production_is_not_running_is_not_submitted()
    {
        var backend = new ConsoleBackend();
        var station = FakeStation.Over(backend);

        Assert.Null(station.Console.EmitCameraResult(Single("OCR=PASS-1;Score=90;Count=12\n"), DateTimeOffset.UtcNow));
        Assert.Empty(backend.To(HttpMethod.Post, "/scan-events"));
    }

    [Fact]
    public async Task Real_camera_results_go_through_the_one_scan_flow_with_the_existing_dispatch_rules()
    {
        var (backend, station, product, batch) = await RunningStationAsync();
        using var server = new FakeSickCameraServer();
        await using var adapter = Adapter(server.Port);
        adapter.Start();
        using var connection = await server.AcceptAsync();

        // Scripted in-memory backend: "PASS…" PASS, a repeat DUPLICATE, empty NO_READ, other RED.
        await FakeSickCameraServer.SendAsync(connection,
            "OCR=PASS-00114503;Score=90;Count=12\nOCR=SYN-RED;Score=10;Count=12\nOCR=;Score=0;Count=0\n"
            + "OCR=PASS-00114503;Score=95;Count=12\nOCR=SYN-BAD;Score=x;Count=1\n");
        var faults = new List<InputFault>();
        var results = await PumpAsync(adapter, station.Console, 5, faults);

        Assert.Equal(
            [ScanStatus.Pass, ScanStatus.Red, ScanStatus.NoRead, ScanStatus.Red],
            results.Select(r => r.Outcome.Status));
        Assert.Equal(
            [DispatchStatus.NotRequired, DispatchStatus.Dispatched, DispatchStatus.NotRequired, DispatchStatus.Dispatched],
            results.Select(r => r.Outcome.Dispatch.Status));
        Assert.Equal(2, station.Plc.InvocationCount);
        var fault = Assert.Single(faults);
        Assert.Equal(InputFaultKind.MalformedMessage, fault.Kind);
        Assert.Contains(CameraFrameFaults.ScoreInvalid, fault.Message);

        var posts = backend.To(HttpMethod.Post, "/scan-events");
        Assert.Equal(4, posts.Count);
        Assert.Equal(
            ["PASS-00114503", "SYN-RED", "", "PASS-00114503"],
            posts.Select(p => p.Json.GetProperty("barcode").GetString()));
        Assert.All(posts, p => Assert.Equal(product, p.Json.GetProperty("product_id").GetGuid()));
        Assert.All(posts, p => Assert.Equal(batch, p.Json.GetProperty("batch_id").GetGuid()));
        Assert.Equal(4, posts.Select(p => p.Json.GetProperty("source_event_id").GetGuid()).Distinct().Count());

        // Disconnection: an event, never a scan; nothing more is submitted.
        connection.Shutdown(SocketShutdown.Both);
        var down = await ReadUntilAsync(adapter, e => Is(e, CameraConnectionState.Disconnected));
        Assert.Empty(down.OfType<CameraFrameEvent>());
        Assert.Equal(4, backend.To(HttpMethod.Post, "/scan-events").Count);
    }
}
