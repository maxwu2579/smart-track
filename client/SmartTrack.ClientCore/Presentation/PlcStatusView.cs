using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.ClientCore.Presentation;

/// <summary>
/// What the operator is told about the Reject device (Phase 2). Read-only: it is
/// derived from the validated configuration and from whether MX Component can be
/// used; it opens nothing, writes nothing and authorises nothing.
/// </summary>
/// <param name="ModeText">The selected PLC mode and its state.</param>
/// <param name="SignalText">The configured Reject signal and how it is used.</param>
/// <param name="RealPlc">True when the MX Component driver is selected.</param>
/// <param name="RealPlcAvailable">True only when MX Component is selected and can be used.</param>
/// <param name="FakeControlsVisible">The FakePLC settings (outcome, delay) apply only to the FakePLC.</param>
public sealed record PlcStatusView(
    string ModeText, string SignalText, bool RealPlc, bool RealPlcAvailable, bool FakeControlsVisible)
{
    public static PlcStatusView Describe(PlcOptions options, IMxComponentSessionFactory mxComponent)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mxComponent);
        if (!(options.UsesRealPlc && options.RealDeviceWriteApproved))
        {
            var configured = PlcOptions.IsValidRejectDevice(options.RejectDevice)
                ? $"Reject signal configured: {options.RejectDevice} - NOT written (FakePLC mode)."
                : "Reject signal: none - the FakePLC only simulates the Reject call.";
            return new(
                "PLC: FakePLC (synthetic, in memory). No PLC is connected; nothing is written to a PLC.",
                configured, RealPlc: false, RealPlcAvailable: false, FakeControlsVisible: true);
        }

        var signal = $"Reject signal: {options.RejectDevice} (logical station {options.LogicalStationNumber})"
            + " - set ON once per authorised RED; its reset belongs to the PLC.";
        return mxComponent.IsAvailable(out _)
            ? new(
                $"PLC: MX Component (logical station {options.LogicalStationNumber}) - available; real writes approved"
                + " in the configuration. DISPATCHED means MX Component acknowledged the write, not a confirmed"
                + " physical rejection.",
                signal, RealPlc: true, RealPlcAvailable: true, FakeControlsVisible: false)
            : new(
                "PLC: MX Component - UNAVAILABLE: MX Component unavailable (SDK binding missing). Reject requests are"
                + " NOT written; RED results show DISPATCH_FAILED.",
                signal, RealPlc: true, RealPlcAvailable: false, FakeControlsVisible: false);
    }
}
