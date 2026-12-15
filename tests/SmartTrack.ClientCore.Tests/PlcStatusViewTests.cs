using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// What the Console shows about the Reject device (Phase 2 WinForms integration):
/// the mode, the configured Reject signal, MX Component availability, the FakePLC
/// controls, and the driver named in each result row. Local doubles only; no PLC.
/// </summary>
public class PlcStatusViewTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static PlcOptions Real(string device = "M420", int station = 1, bool signalConfirmed = true) => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = station, RejectDevice = device,
        RejectSignalBehaviour = signalConfirmed ? PlcOptions.SignalOnOnly : PlcOptions.SignalUnconfirmed,
        // The other write conditions of this round; the window is a test value, not a factory value.
        FieldInterfaceConfirmed = signalConfirmed, RejectTimeWindowMilliseconds = signalConfirmed ? 60000 : 0,
    };

    private static ComMxComponentSessionFactory NotInstalled() => new(new FakeComRegistry());

    [Fact]
    public void Fake_mode_shows_the_fakeplc_and_keeps_its_controls()
    {
        var view = PlcStatusView.Describe(new PlcOptions(), NotInstalled());

        Assert.False(view.RealPlc);
        Assert.True(view.FakeControlsVisible);
        Assert.StartsWith("PLC: FakePLC", view.ModeText);
        Assert.Contains("nothing is written to a PLC", view.ModeText);
        Assert.Equal("Reject signal: none - the FakePLC only simulates the Reject call.", view.SignalText);
    }

    [Fact]
    public void A_reject_signal_configured_in_fake_mode_is_shown_as_not_written()
    {
        var view = PlcStatusView.Describe(new PlcOptions { RejectDevice = "M430" }, NotInstalled());

        Assert.Equal("Reject signal configured: M430 - NOT written (FakePLC mode).", view.SignalText);
        Assert.True(view.FakeControlsVisible);
    }

    [Fact]
    public void Mx_component_not_installed_is_shown_unavailable_and_hides_the_fakeplc_controls()
    {
        var view = PlcStatusView.Describe(Real("M420", 1), NotInstalled());

        Assert.True(view.RealPlc);
        Assert.False(view.RealPlcAvailable);
        Assert.False(view.FakeControlsVisible);
        Assert.Contains("MX Component unavailable: not installed on this PC", view.ModeText);
        Assert.Contains("NOT written", view.ModeText);
        Assert.StartsWith("Reject signal: M420 (logical station 1)", view.SignalText);
    }

    [Fact]
    public void An_unconfirmed_signal_behaviour_is_shown_as_writes_disabled_even_when_mx_component_is_available()
    {
        var view = PlcStatusView.Describe(Real("M420", 1, signalConfirmed: false), new RecordingMxFactory());

        Assert.True(view.RealPlc);
        Assert.False(view.RealPlcAvailable);
        Assert.Contains("Reject writes are DISABLED until the signal behaviour is confirmed", view.ModeText);
        Assert.Contains("RED results show DISPATCH_FAILED", view.ModeText);
        Assert.Equal(
            "Reject signal: M420 (logical station 1) - writes DISABLED: ON only, or ON then OFF, is not confirmed by the PLC engineer.",
            view.SignalText);
        Assert.DoesNotContain("reset belongs to the PLC", view.SignalText);
    }

    [Fact]
    public void An_available_mx_component_names_the_signal_and_does_not_claim_a_physical_rejection()
    {
        var view = PlcStatusView.Describe(Real("M430", 1), new RecordingMxFactory());

        Assert.True(view.RealPlcAvailable);
        Assert.False(view.FakeControlsVisible);
        Assert.Contains("not a confirmed physical rejection", view.ModeText);
        Assert.StartsWith("Reject signal: M430 (logical station 1)", view.SignalText);
        Assert.Contains("its reset belongs to the PLC", view.SignalText);
    }

    [Fact]
    public void Describing_the_status_opens_nothing_and_writes_nothing()
    {
        var factory = new RecordingMxFactory();

        PlcStatusView.Describe(Real(), factory);

        Assert.Empty(factory.Sessions);
    }

    [Fact]
    public void The_console_dependencies_resolve_with_the_unavailable_sdk_binding_by_default()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartTrack:Environment"] = "Development", ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
            ["SmartTrack:StateDirectory"] = FakeStation.NewStateDirectory(),
        }).Build();
        using var provider = new ServiceCollection().AddLogging().AddSmartTrackClientCore(configuration).BuildServiceProvider();

        var view = PlcStatusView.Describe(
            provider.GetRequiredService<IOptions<PlcOptions>>().Value, provider.GetRequiredService<IMxComponentSessionFactory>());

        Assert.False(view.RealPlc);
        Assert.Equal("FakePLC", provider.GetRequiredService<IRejectDriver>().DisplayName);
    }

    // --- the driver named in the result rows -----------------------------------------------------

    private static async Task<List<ConsoleScanResult>> RunAsync(IRejectDriver? driver, params string[] lines)
    {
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
        var results = new List<ConsoleScanResult>();
        foreach (var line in lines)
        {
            results.Add(await station.Console.ProcessAsync(station.Console.EmitFrame(line)!.Scan!, None));
        }

        return results;
    }

    [Fact]
    public async Task Fake_mode_rows_keep_their_fakeplc_wording()
    {
        var results = await RunAsync(null, "OCR=SYN-RED;Score=10;Count=12");

        Assert.Equal(
            "DISPATCHED - FakePLC adapter acknowledged one call (not a confirmed physical rejection).",
            ScanRow.From(results[0].Outcome).Dispatch);
    }

    [Fact]
    public async Task With_mx_component_unavailable_a_red_row_says_dispatch_failed_for_mx_component_never_fakeplc()
    {
        var driver = new MxComponentRejectDriver(
            Options.Create(Real("M420")), NotInstalled(), NullLogger<MxComponentRejectDriver>.Instance);

        var results = await RunAsync(driver, "OCR=PASS-1;Score=90;Count=12", "OCR=;Score=0;Count=0", "OCR=SYN-RED;Score=10;Count=12");

        Assert.Equal([ScanStatus.Pass, ScanStatus.NoRead, ScanStatus.Red], results.Select(r => r.Outcome.Status));
        Assert.Equal(DispatchStatus.DispatchFailed, results[2].Outcome.Dispatch.Status);
        var row = ScanRow.From(results[2].Outcome);
        Assert.Equal("DISPATCH_FAILED - MX Component (M420) reported a failure. Not resent.", row.Dispatch);
        Assert.DoesNotContain("FakePLC", row.Dispatch);
        Assert.DoesNotContain("DISPATCHED", row.Dispatch);
        Assert.Equal("", ScanRow.From(results[0].Outcome).Dispatch);
        Assert.Equal(DispatchStatus.DispatchFailed, results[1].Outcome.Dispatch.Status); // a NO_READ is rejected too
    }

    [Fact]
    public async Task With_an_available_mx_component_double_a_red_row_names_the_signal_and_one_write_was_made()
    {
        var factory = new RecordingMxFactory();
        var driver = new MxComponentRejectDriver(Options.Create(Real("M430")), factory, NullLogger<MxComponentRejectDriver>.Instance);

        var results = await RunAsync(driver, "OCR=SYN-RED;Score=10;Count=12", "OCR=;Score=0;Count=0");

        Assert.Equal(
            "DISPATCHED - MX Component (M430) adapter acknowledged one call (not a confirmed physical rejection).",
            ScanRow.From(results[0].Outcome).Dispatch);
        Assert.Equal(2, factory.Writes); // the RED and the NO_READ, one write each
    }
}
