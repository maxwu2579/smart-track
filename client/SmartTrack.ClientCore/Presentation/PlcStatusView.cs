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
/// <param name="RealPlcAvailable">True only when MX Component is selected, can be used and its write behaviour is confirmed.</param>
/// <param name="FakeControlsVisible">The FakePLC settings (outcome, delay) apply only to the FakePLC.</param>
public sealed record PlcStatusView(
    string ModeText, string SignalText, bool RealPlc, bool RealPlcAvailable, bool FakeControlsVisible)
{
    public static PlcStatusView Describe(PlcOptions options, IMxComponentSessionFactory mxComponent)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mxComponent);
        if (!options.UsesRealPlc)
        {
            var configured = PlcOptions.IsValidRejectDevice(options.RejectDevice)
                ? $"Reject signal configured: {options.RejectDevice} - NOT written (FakePLC mode)."
                : "Reject signal: none - the FakePLC only simulates the Reject call.";
            return new(
                "PLC: FakePLC (synthetic, in memory). No PLC is connected; nothing is written to a PLC.",
                configured, RealPlc: false, RealPlcAvailable: false, FakeControlsVisible: true);
        }

        var station = $"logical station {options.LogicalStationNumber}";
        var blocked = options.WriteBlockReason;
        var signal = blocked is null
            ? options.UsesPulse
                ? $"Reject signal: {options.RejectDevice} ({station}) - \"10\": 1 once per authorised RED, then 0 after {options.RejectPulseMilliseconds} ms;"
                  + " a 0 that is not acknowledged blocks the Reject output."
                : $"Reject signal: {options.RejectDevice} ({station}) - \"1\": 1 once per authorised RED; never written 0; its reset belongs to the PLC."
            : !options.RejectSignalConfirmed
                ? $"Reject signal: {options.RejectDevice} ({station}) - writes DISABLED: ON only, or ON then OFF, is not"
                  + " confirmed by the PLC engineer."
                : $"Reject signal: {options.RejectDevice} ({station}) - writes DISABLED: {blocked}";
        if (!mxComponent.IsAvailable(out var reason))
        {
            return new(
                $"PLC: MX Component - UNAVAILABLE: {reason} Reject requests are NOT written; RED results show DISPATCH_FAILED.",
                signal, RealPlc: true, RealPlcAvailable: false, FakeControlsVisible: false);
        }

        // "Available" means only that the component is registered for this process: never a validated or accepted interface.
        return blocked is null
            ? new(
                $"PLC: MX Component ({station}) - available; real writes enabled by the configuration. DISPATCHED"
                + " means MX Component acknowledged the write, not a confirmed physical rejection.",
                signal, RealPlc: true, RealPlcAvailable: true, FakeControlsVisible: false)
            : !options.RejectSignalConfirmed
                ? new(
                    $"PLC: MX Component ({station}) - available, but Reject writes are DISABLED until the signal behaviour"
                    + " is confirmed. Reject requests are NOT written; RED results show DISPATCH_FAILED.",
                    signal, RealPlc: true, RealPlcAvailable: false, FakeControlsVisible: false)
                : new(
                    $"PLC: MX Component ({station}) - available, but Reject writes are DISABLED: {blocked} Reject requests"
                    + " are NOT written; RED results show DISPATCH_FAILED.",
                    signal, RealPlc: true, RealPlcAvailable: false, FakeControlsVisible: false);
    }
}
