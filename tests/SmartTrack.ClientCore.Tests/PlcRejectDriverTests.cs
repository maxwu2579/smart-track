using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// A local stand-in for MX Component's ActUtlType: records every call, writes to
/// nothing. Return codes and delays are test settings, not MX Component behaviour.
/// </summary>
internal sealed class RecordingMxSession : IMxComponentSession
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];
    private int _busy;
    private int _disposeCount;
    private bool _closedWhileBusy;

    public Func<int> OpenResult { get; set; } = () => 0;

    public Func<string, int, int> SetResult { get; set; } = (_, _) => 0;

    public IReadOnlyList<string> Calls { get { lock (_gate) { return [.. _calls]; } } }

    public bool Disposed => DisposeCount > 0;

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>True if Close or Dispose ran while Open or SetDevice was still running.</summary>
    public bool ClosedWhileBusy { get { lock (_gate) { return _closedWhileBusy; } } }

    public int Open() { Record("Open"); return Busy(OpenResult); }

    public int SetDevice(string device, int value) { Record($"SetDevice {device}={value}"); return Busy(() => SetResult(device, value)); }

    public int Close() { Record("Close"); CheckIdle(); return 0; }

    public void Dispose() { CheckIdle(); Interlocked.Increment(ref _disposeCount); }

    private int Busy(Func<int> call)
    {
        Interlocked.Increment(ref _busy);
        try { return call(); }
        finally { Interlocked.Decrement(ref _busy); }
    }

    private void CheckIdle() { lock (_gate) { _closedWhileBusy |= Volatile.Read(ref _busy) > 0; } }

    private void Record(string call) { lock (_gate) { _calls.Add(call); } }
}

internal sealed class RecordingMxFactory(Func<RecordingMxSession>? make = null) : IMxComponentSessionFactory
{
    private readonly object _gate = new();
    private readonly List<RecordingMxSession> _sessions = [];

    public IReadOnlyList<RecordingMxSession> Sessions { get { lock (_gate) { return [.. _sessions]; } } }

    public List<int> Stations { get; } = [];

    public IEnumerable<string> AllCalls => Sessions.SelectMany(session => session.Calls);

    public int Writes => AllCalls.Count(call => call.StartsWith("SetDevice", StringComparison.Ordinal));

    public bool IsAvailable(out string unavailableReason)
    {
        unavailableReason = "";
        return true;
    }

    public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
    {
        unavailableReason = "";
        var session = (make ?? (() => new RecordingMxSession()))();
        lock (_gate)
        {
            Stations.Add(logicalStationNumber);
            _sessions.Add(session);
        }

        return session;
    }
}

/// <summary>
/// The Mitsubishi MX Component Reject driver (Phase 2, development) with a local
/// double of the vendor control: configuration and approval, the configurable
/// Reject signal, write-once ON semantics, outcomes, and routing through the
/// existing dispatcher and its once-only guard. No PLC, no MX Component, no network.
/// </summary>
public class PlcRejectDriverTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    // The driver tests set a confirmed signal behaviour directly: startup validation refuses it in this
    // build (writes stay disabled until the PLC engineer confirms ON only or ON then OFF).
    private static PlcOptions Real(
        string device = "M430", int station = 1, bool approved = true, int timeout = 1, bool signalConfirmed = true) => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = approved, LogicalStationNumber = station,
        RejectDevice = device, OperationTimeoutSeconds = timeout,
        RejectSignalBehaviour = signalConfirmed ? PlcOptions.SignalOnOnly : PlcOptions.SignalUnconfirmed,
        // The other write conditions of this round; the window is a test value, not a factory value.
        FieldInterfaceConfirmed = signalConfirmed, RejectTimeWindowMilliseconds = signalConfirmed ? 60000 : 0,
    };

    private static MxComponentRejectDriver Driver(IMxComponentSessionFactory factory, PlcOptions? options = null) =>
        new(Options.Create(options ?? Real()), factory, NullLogger<MxComponentRejectDriver>.Instance);

    private static ServiceProvider Provider(Dictionary<string, string?> plc, IMxComponentSessionFactory? factory = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["SmartTrack:Environment"] = "Development", ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
            ["SmartTrack:StateDirectory"] = FakeStation.NewStateDirectory(),
        };
        foreach (var (key, value) in plc)
        {
            settings[key] = value;
        }

        var services = new ServiceCollection().AddLogging();
        if (factory is not null)
        {
            services.AddSingleton(factory);
        }

        return services.AddSmartTrackClientCore(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
            .BuildServiceProvider();
    }

    private static readonly PlcOptionsValidator Validator = new();

    // --- configuration and selection ------------------------------------------------------------

    [Fact]
    public void FakePlc_is_the_default_reject_driver()
    {
        using var provider = Provider([]);

        var options = provider.GetRequiredService<IOptions<PlcOptions>>().Value;
        Assert.Equal(PlcOptions.FakeMode, options.Mode);
        Assert.False(options.RealDeviceWriteApproved);
        Assert.Same(provider.GetRequiredService<FakePlc>(), provider.GetRequiredService<IRejectDriver>());
    }

    [Fact]
    public void Mx_component_without_the_owner_write_approval_stays_mx_component_and_writes_nothing()
    {
        using var provider = Provider(new()
        {
            ["Plc:Mode"] = "MxComponent", ["Plc:LogicalStationNumber"] = "1", ["Plc:RejectDevice"] = "M420",
        });

        var options = provider.GetRequiredService<IOptions<PlcOptions>>().Value;
        Assert.True(options.UsesRealPlc);
        Assert.Contains("real-write approval", options.WriteBlockReason);
        // The real driver, which refuses every write while blocked: never the FakePLC, never a simulated success.
        Assert.IsType<MxComponentRejectDriver>(provider.GetRequiredService<IRejectDriver>());
    }

    [Theory]
    [InlineData("M420", true)]
    [InlineData("M430", true)]
    [InlineData("M0", true)]
    [InlineData("m420", false)]
    [InlineData("M0420", false)]
    [InlineData("M420 ", false)]
    [InlineData("M", false)]
    [InlineData("M-1", false)]
    [InlineData("M1234567", false)]
    [InlineData("D420", true)]
    [InlineData("D1000", true)]
    [InlineData("D01000", false)]
    [InlineData("Y420", true)]
    [InlineData("Y5", true)]
    [InlineData("Y17", true)]
    [InlineData("Y8", false)]
    [InlineData("Y18", false)]
    [InlineData("Y05", false)]
    [InlineData("X0", false)]
    [InlineData("", false)]
    public void The_reject_signal_is_one_configurable_M_Y_or_D_address(string device, bool valid)
    {
        Assert.Equal(valid, Validator.Validate(null, Real(device, signalConfirmed: false)).Succeeded);
    }

    [Fact]
    public void The_logical_station_must_be_set_and_unknown_keys_are_refused()
    {
        Assert.True(Validator.Validate(null, Real(station: -1, signalConfirmed: false)).Failed);
        Assert.True(Validator.Validate(null, Real(station: 1, signalConfirmed: false)).Succeeded);
        Assert.True(Validator.Validate(null, new PlcOptions { Mode = "mxcomponent" }).Failed);
        using var provider = Provider(new() { ["Plc:Address"] = "M420" });
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOptions<PlcOptions>>().Value);
    }

    [Fact]
    public async Task An_approved_configuration_selects_the_mx_driver_which_refuses_while_mx_component_is_not_available()
    {
        using var provider = Provider(new()
        {
            ["Plc:Mode"] = "MxComponent", ["Plc:RealDeviceWriteApproved"] = "true",
            ["Plc:LogicalStationNumber"] = "1", ["Plc:RejectDevice"] = "M420",
        });

        var driver = Assert.IsType<MxComponentRejectDriver>(provider.GetRequiredService<IRejectDriver>());
        Assert.IsType<ComMxComponentSessionFactory>(provider.GetRequiredService<IMxComponentSessionFactory>());
        Assert.IsType<WindowsComRegistrationSource>(provider.GetRequiredService<IComRegistrationSource>());
        // This build has no MX Component call binding and no confirmed signal behaviour: known that nothing was written.
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
    }

    // --- the driver ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("M420")]
    [InlineData("M430")]
    public async Task One_request_sets_the_configured_signal_on_once_and_never_resets_it(string device)
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real(device, station: 1));

        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));

        var session = Assert.Single(factory.Sessions);
        Assert.Equal([1], factory.Stations);
        Assert.Equal(["Open", $"SetDevice {device}=1", $"SetDevice {device}=1"], session.Calls);
        Assert.DoesNotContain(factory.AllCalls, call => call.EndsWith("=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bottle_number_is_written_just_before_the_reject_and_without_a_bottle_only_the_reject_is()
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real("M420"));

        Assert.Equal(DriverResult.Acknowledged,
            await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, new RejectBottle("D201", 1001), None));
        // The counter word goes back unchanged, also above 32767 (written as the same 16 bits).
        Assert.Equal(DriverResult.Acknowledged,
            await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, new RejectBottle("D201", unchecked((short)40000)), None));
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, null, None));

        Assert.Equal(
            ["Open", "SetDevice D201=1001", "SetDevice M420=1", "SetDevice D201=-25536", "SetDevice M420=1", "SetDevice M420=1"],
            Assert.Single(factory.Sessions).Calls);
        Assert.Equal("40000", new RejectBottle("D201", unchecked((short)40000)).Shown);
    }

    [Fact]
    public async Task A_bottle_number_that_cannot_be_written_means_no_reject_and_no_latch()
    {
        var calls = 0;
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            SetResult = (device, _) => device == "D201" && ++calls switch { 1 => true, 2 => throw new COMException("synthetic"), _ => false }
                ? 0x01800001
                : 0,
        });
        using var driver = Driver(factory, Real("M420"));
        var bottle = new RejectBottle("D201", 7);

        // An error code, then an exception: the Reject signal is not written either time (the PLC could not tell which bottle).
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, bottle, None));
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, bottle, None));
        Assert.DoesNotContain(factory.AllCalls, call => call.StartsWith("SetDevice M420", StringComparison.Ordinal));
        // Nothing uncertain was written to the Reject signal: no interlock; the next bottle is written normally.
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, bottle, None));
        Assert.Equal(["SetDevice D201=7", "SetDevice M420=1"], factory.AllCalls.Where(c => c.StartsWith("SetDevice", StringComparison.Ordinal)).TakeLast(2));
        // A failed number write closes the station; the next request opens it again.
        Assert.Equal(3, factory.Sessions.Count);
    }

    [Fact]
    public async Task A_bottle_number_register_that_is_not_a_d_register_is_never_written()
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real("M420"));

        Assert.Equal(DriverResult.Failed,
            await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), null, new RejectBottle("M420", 1), None));
        Assert.Equal(0, factory.Writes);
    }

    [Fact]
    public async Task A_station_that_cannot_be_opened_is_a_known_failure_with_no_write()
    {
        var factory = new RecordingMxFactory(() => new RecordingMxSession { OpenResult = () => 0x01808001 });
        using var driver = Driver(factory);

        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));

        Assert.Equal(0, factory.Writes);
        Assert.Equal(2, factory.Sessions.Count); // a new attempt to open for the next request
        Assert.All(factory.Sessions, s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task An_error_code_or_exception_from_the_write_is_uncertain_and_never_resent()
    {
        var calls = 0;
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            SetResult = (_, _) => ++calls switch
            {
                1 => 0x01800001,
                2 => throw new COMException("synthetic"),
                _ => 0,
            },
        });
        using var driver = Driver(factory);

        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        // Binding round: an unclear write latches the interlock; the next request writes nothing until an operator resumes.
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(1, factory.Writes);
        Assert.Null(driver.ResumeAfterUncertain());
        Assert.Equal(1, factory.Writes);   // resuming writes nothing
        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Null(driver.ResumeAfterUncertain());
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));

        // One write per request; after an unclear write the station is closed and opened again.
        Assert.Equal(3, factory.Writes);
        Assert.Equal(3, factory.Sessions.Count);
        Assert.Equal(["Open", "SetDevice M430=1", "Close"], factory.Sessions[0].Calls);
    }

    [Fact]
    public async Task A_write_that_does_not_answer_is_uncertain_and_no_other_write_starts_until_it_ends()
    {
        using var release = new ManualResetEventSlim(false);
        var first = true;
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            SetResult = (_, _) =>
            {
                if (first)
                {
                    first = false;
                    release.Wait(TimeSpan.FromSeconds(30));
                }

                return 0;
            },
        });
        using var driver = Driver(factory, Real(timeout: 1));

        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        // The hung call still holds the device: the next request writes nothing and says so.
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(1, factory.Writes);

        release.Set();
        await Task.Delay(300);
        // The late answer ends the call but the outcome stays UNCERTAIN: blocked until an operator resumes.
        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(1, factory.Writes);
        Assert.Null(driver.ResumeAfterUncertain());
        Assert.Equal(DriverResult.Acknowledged, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Equal(2, factory.Writes);
        Assert.Equal(2, factory.Sessions.Count);
    }

    [Fact]
    public async Task The_mx_driver_writes_nothing_when_it_is_not_enabled_and_approved()
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real(approved: false));

        Assert.Equal(DriverResult.Failed, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None));
        Assert.Empty(factory.Sessions);
    }

    // --- through the existing dispatcher ---------------------------------------------------------

    private static DispatchStartResponse Authorised(Guid eventId, Guid attempt) =>
        JsonSerializer.Deserialize<DispatchStartResponse>(
            Start(eventId, attempt),
            new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
            })!;

    [Fact]
    public async Task Pass_writes_nothing_and_each_red_and_no_read_writes_the_signal_once()
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real("M420"));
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

        // Scripted in-memory backend: "PASS…" PASS, empty NO_READ, a repeat DUPLICATE, other RED.
        var results = new List<ConsoleScanResult>();
        foreach (var line in new[] { "OCR=PASS-1;Score=90;Count=12", "OCR=;Score=0;Count=0", "OCR=SYN-RED;Score=10;Count=12", "OCR=PASS-1;Score=95;Count=12" })
        {
            var emission = station.Console.EmitFrame(line);
            results.Add(await station.Console.ProcessAsync(emission!.Scan!, None));
        }

        Assert.Equal([ScanStatus.Pass, ScanStatus.NoRead, ScanStatus.Red, ScanStatus.Red], results.Select(r => r.Outcome.Status));
        Assert.Equal(
            [DispatchStatus.NotRequired, DispatchStatus.Dispatched, DispatchStatus.Dispatched, DispatchStatus.Dispatched],
            results.Select(r => r.Outcome.Dispatch.Status));
        Assert.Equal(3, factory.Writes);
        Assert.All(factory.AllCalls.Where(c => c.StartsWith("SetDevice", StringComparison.Ordinal)), c => Assert.Equal("SetDevice M420=1", c));
        Assert.Equal(0, station.Plc.InvocationCount); // the FakePLC was not used
    }

    [Fact]
    public async Task The_same_authorisation_handled_concurrently_writes_the_signal_exactly_once()
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory);
        var station = FakeStation.Over(new RecordingHandler(RedBackend()), driver: driver);
        var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());
        var response = Authorised(eventId, attempt);
        using var release = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            release.Wait();
            return await station.Dispatcher.HandleAuthorisationAsync(eventId, attempt, response, None);
        })).ToArray();
        release.Set();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Equal(1, factory.Writes);
        Assert.Single(outcomes, o => o.DriverInvoked);
        Assert.Equal(15, outcomes.Count(o => o.Status == DispatchStatus.AlreadyHandled));
    }

    [Fact]
    public async Task An_uncertain_write_is_reported_uncertain_to_the_backend_and_not_resent()
    {
        var factory = new RecordingMxFactory(() => new RecordingMxSession { SetResult = (_, _) => 0x01800001 });
        using var driver = Driver(factory);
        var handler = new RecordingHandler(RedBackend());
        var station = FakeStation.Over(handler, driver: driver);

        // A windowed real driver needs the scan's capture time (binding round 2: fail closed without it).
        var outcome = await station.Dispatcher.DispatchAsync(
            Guid.NewGuid(), new ScanCapture(DateTimeOffset.UtcNow, TimeProvider.System.GetTimestamp()), None);

        Assert.Equal(DispatchStatus.Uncertain, outcome.Status);
        Assert.Equal(1, factory.Writes);
        var report = handler.Requests.Single(r => r.Path.EndsWith("/dispatch-result", StringComparison.Ordinal));
        Assert.Equal("UNCERTAIN", report.Json.GetProperty("outcome").GetString());
    }
}
