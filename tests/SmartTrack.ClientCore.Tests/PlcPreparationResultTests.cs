using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;

namespace SmartTrack.ClientCore.Tests;

public class PlcPreparationResultTests
{
    private static PlcOptions Enabled() => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = 7,
        RejectDevice = "M420", RejectSignalBehaviour = PlcOptions.SignalOnOnly,
        FieldInterfaceConfirmed = true, RejectTimeWindowMilliseconds = 1000, OperationTimeoutSeconds = 1,
    };

    [Theory]
    [InlineData(0, true)]
    [InlineData(0x0180840B, false)]
    public async Task Reports_actual_open_code_and_station_without_writing(int code, bool ok)
    {
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.Never, TimeSpan.Zero);
        var factory = new SimulatedMxComponentFactory(relay, (s, _) => s.OpenResult = code);
        using var driver = new MxComponentRejectDriver(Options.Create(Enabled()), factory, NullLogger<MxComponentRejectDriver>.Instance);
        var result = await driver.PrepareWithResultAsync(CancellationToken.None);
        Assert.Equal(ok, result.Opened);
        Assert.Equal(code, result.OpenCode);
        Assert.Equal(7, result.LogicalStation);
        Assert.Contains($"0x{code:X8}", result.Summary);
        Assert.DoesNotContain(factory.Sessions.SelectMany(s => s.Calls), c => c.StartsWith("SetDevice"));
    }

    [Fact]
    public async Task No_approval_returns_a_block_and_creates_no_session()
    {
        var options = Enabled(); options.RealDeviceWriteApproved = false;
        var relay = new SimulatedPlcRelay("M420", SimulatedPlcReset.Never, TimeSpan.Zero);
        var factory = new SimulatedMxComponentFactory(relay);
        using var driver = new MxComponentRejectDriver(Options.Create(options), factory, NullLogger<MxComponentRejectDriver>.Instance);
        var result = await driver.PrepareWithResultAsync(CancellationToken.None);
        Assert.False(result.Opened);
        Assert.Null(result.OpenCode);
        Assert.Empty(factory.Sessions);
    }

    [Fact]
    public async Task Simulation_never_claims_a_real_open_succeeded()
    {
        IRejectDriver driver = new FakePlc();
        var result = await driver.PrepareWithResultAsync(CancellationToken.None);
        Assert.Null(result.Opened);
        Assert.Null(result.OpenCode);
    }

    [Theory]
    [InlineData("the PLC mode in effect is not MX Component", "Simulation mode")]
    [InlineData("real write approval is not given", "not approved")]
    [InlineData("the Reject interlock is latched", "interlock is latched")]
    [InlineData("scan processing has not ended", "scans to finish")]
    public void Short_reason_preserves_important_blocker(string reason, string expected) =>
        Assert.Contains(expected, PlcTestText.Blocked(reason));
}
