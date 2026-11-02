using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// Which Reject device the client uses, bound from the "Plc" configuration section (and the PLC field settings
/// saved for the installation). The default is the FakePLC. Selecting MX Component selects the real driver, which
/// writes only when every condition of <see cref="WriteBlockReason"/> is met; otherwise it writes nothing and every
/// Reject is DISPATCH_FAILED. Nothing is ever simulated for MX Component. No PLC setting is shipped in any settings file.
/// </summary>
public sealed partial class PlcOptions
{
    public const string SectionName = "Plc";

    public const string FakeMode = "Fake";

    /// <summary>Mitsubishi MX Component (ActUtlType), through a logical station configured with its Communication Setup Utility.</summary>
    public const string MxComponentMode = "MxComponent";

    /// <summary><see cref="FakeMode"/> (default) or <see cref="MxComponentMode"/>.</summary>
    public string Mode { get; set; } = FakeMode;

    /// <summary>
    /// The Owner's approval to write to the real PLC, for one start only (<c>Start-SmartTrack.ps1 -ApproveRealPlcWrite</c>).
    /// A write gate, not a selection: without it MX Component stays selected and writes nothing.
    /// </summary>
    public bool RealDeviceWriteApproved { get; set; }

    /// <summary>The MX Component logical station (the factory configuration names station 1). Unset (-1) by default.</summary>
    public int LogicalStationNumber { get; set; } = -1;

    /// <summary>
    /// The Reject signal address: an internal relay bit (<c>M420</c>), an output (<c>Y5</c>, octal) or a data register
    /// (<c>D1000</c>, written as the value 1 or 0). No default. What Windows writes to it is set by
    /// <see cref="RejectSignalBehaviour"/>.
    /// </summary>
    public string RejectDevice { get; set; } = "";

    /// <summary>Not confirmed (default): no real Reject write is made.</summary>
    public const string SignalUnconfirmed = "Unconfirmed";

    /// <summary>
    /// "1": Windows writes 1 once per authorised RED request and the PLC program owns the reset (Owner decision
    /// 2026-10-20). Windows writes no 0.
    /// </summary>
    public const string SignalOnOnly = "OnOnly";

    /// <summary>
    /// "10": Windows writes 1 once per authorised RED request, waits <see cref="RejectPulseMilliseconds"/>, then writes 0
    /// once (Owner decision 2026-10-29, for PLC programs that do not reset the signal themselves). A 0 that is not
    /// acknowledged latches the Reject interlock: the signal may still be 1.
    /// </summary>
    public const string SignalPulse = "Pulse";

    /// <summary>
    /// What Windows writes to <see cref="RejectDevice"/> (P-15). <see cref="SignalUnconfirmed"/> (default) writes nothing;
    /// <see cref="SignalOnOnly"/> writes 1; <see cref="SignalPulse"/> writes 1 and, after the pulse time, 0.
    /// </summary>
    public string RejectSignalBehaviour { get; set; } = SignalUnconfirmed;

    /// <summary>How long the signal stays 1 before the 0 in <see cref="SignalPulse"/> mode: 20-5000 ms. 0 = not set.</summary>
    public int RejectPulseMilliseconds { get; set; }

    public const int MinPulseMilliseconds = 20;
    public const int MaxPulseMilliseconds = 5000;

    public bool UsesPulse => string.Equals(RejectSignalBehaviour, SignalPulse, StringComparison.Ordinal);

    /// <summary>
    /// The PLC engineer's readiness confirmation for controlled real writes on this machine: the PLC program on this
    /// machine implements the agreed interface (it acts on the Reject bit set to 1 and resets the bit itself) and the
    /// PLC side is ready for controlled real Reject writes. Set only through the engineering command
    /// (<c>Manage-SmartTrack.ps1 plc-engineering</c>), with the engineer's name. Default false: no real write.
    /// It is an engineering confirmation, NOT an acceptance result: the real-device acceptance is decided by the Owner
    /// after the controlled site test and is never recorded or implied by this software. The interface agreement itself
    /// (<see cref="RejectSignalBehaviour"/> = OnOnly) is separate and already confirmed.
    /// </summary>
    public bool FieldInterfaceConfirmed { get; set; }

    /// <summary>
    /// The longest time from a scan's capture to its Reject write that the factory accepts (P-07). No default:
    /// the factory has not provided it, and the utility's 30 s communication timeout is not a Reject window.
    /// 0 (unset) keeps real writes disabled. Not used by the FakePLC.
    /// </summary>
    public int RejectTimeWindowMilliseconds { get; set; }

    /// <summary>
    /// How long the client waits for one MX Component call before treating its outcome as unknown. A wait
    /// that ends does not cancel the call. Not the utility's communication timeout.
    /// </summary>
    public int OperationTimeoutSeconds { get; set; } = 5;

    public bool UsesRealPlc => string.Equals(Mode, MxComponentMode, StringComparison.Ordinal);

    /// <summary>True only for a confirmed write behaviour ("1", or "10" with a valid pulse time); the driver writes nothing otherwise.</summary>
    public bool RejectSignalConfirmed =>
        string.Equals(RejectSignalBehaviour, SignalOnOnly, StringComparison.Ordinal)
        || (UsesPulse && RejectPulseMilliseconds is >= MinPulseMilliseconds and <= MaxPulseMilliseconds);

    /// <summary>
    /// Why a real Reject write may not be made, or null when every condition is met: the real driver, the
    /// Owner's write approval, a valid logical station and device, ON-only semantics, the confirmed field
    /// interface and a Reject time window. The first missing condition is named; values are never repeated.
    /// </summary>
    public string? WriteBlockReason =>
        !UsesRealPlc ? "Plc:Mode is not MxComponent."
        : !RealDeviceWriteApproved ? "the Owner's real-write approval is not given for this start (Start-SmartTrack.ps1 -ApproveRealPlcWrite)."
        : LogicalStationNumber is < 0 or > 1023 ? "Plc:LogicalStationNumber is not set."
        : !IsValidRejectDevice(RejectDevice) ? "Plc:RejectDevice is not a valid M, Y or D address."
        : !RejectSignalConfirmed ? "the Reject signal behaviour is not set (Plc:RejectSignalBehaviour must be OnOnly, or Pulse with a pulse time)."
        : !FieldInterfaceConfirmed ? "the PLC engineer's readiness confirmation is not given (Plc:FieldInterfaceConfirmed; Manage-SmartTrack.ps1 plc-engineering)."
        : RejectTimeWindowMilliseconds <= 0 ? "no Reject time window is set (Plc:RejectTimeWindowMilliseconds; the factory's value, set with Manage-SmartTrack.ps1 plc-engineering)."
        : null;

    /// <summary>
    /// Why a manual PLC test write (Settings › PLC › Test) may not be made, or null when its conditions are met: the
    /// real driver, the Owner's write approval for this start, ON-only semantics and the PLC engineer's readiness
    /// confirmation. The same gates as <see cref="WriteBlockReason"/> except two that do not apply to a test: the
    /// configured station and Reject device (the test supplies its own, validated separately) and the Reject time
    /// window (it limits the time from a scan's capture to its Reject; a test has no scan). Owner decision 2026-10-29.
    /// The interlock and the one-call-at-a-time device gate are checked by the driver, as for every write.
    /// </summary>
    public string? ManualTestBlockReason =>
        !UsesRealPlc ? "the PLC mode in effect is not MX Component (the FakePLC is never used for a test)."
        : !RealDeviceWriteApproved ? "the Owner's real-write approval is not given for this start (Start-SmartTrack.ps1 -ApproveRealPlcWrite)."
        : !RejectSignalConfirmed ? "the Reject signal behaviour is not set (Plc:RejectSignalBehaviour must be OnOnly, or Pulse with a pulse time)."
        : !FieldInterfaceConfirmed ? "the PLC engineer's readiness confirmation is not given (Plc:FieldInterfaceConfirmed; Manage-SmartTrack.ps1 plc-engineering)."
        : null;

    /// <summary>The Reject time window, when set.</summary>
    public TimeSpan? RejectTimeWindow =>
        RejectTimeWindowMilliseconds > 0 ? TimeSpan.FromMilliseconds(RejectTimeWindowMilliseconds) : null;

    /// <summary>
    /// One signal address, without leading zeros: an internal relay M (decimal, M420), an output Y (octal as on the FX5U:
    /// Y0-Y7, Y10-Y17, never Y8/Y9) or a data register D (decimal, D1000). Nothing else (no X, no word ranges).
    /// </summary>
    [GeneratedRegex("^(M(0|[1-9][0-9]{0,5})|Y(0|[1-7][0-7]{0,3})|D(0|[1-9][0-9]{0,4}))$", RegexOptions.CultureInvariant)]
    private static partial Regex RejectDevicePattern();

    public static bool IsValidRejectDevice(string? device) => device is not null && RejectDevicePattern().IsMatch(device);
}

/// <summary>Rejects an invalid PLC configuration at startup. Messages name the setting, never repeat its value.</summary>
public sealed class PlcOptionsValidator : IValidateOptions<PlcOptions>
{
    public ValidateOptionsResult Validate(string? name, PlcOptions options)
    {
        var failures = new List<string>();
        if (options.Mode is not (PlcOptions.FakeMode or PlcOptions.MxComponentMode))
        {
            failures.Add("Plc:Mode must be Fake or MxComponent.");
        }

        // MX Component without the Owner's approval is a valid selection: the driver writes nothing (WriteBlockReason).
        if (options.UsesRealPlc)
        {
            if (options.LogicalStationNumber is < 0 or > 1023)
            {
                failures.Add("Plc:LogicalStationNumber must be set (0-1023), as configured in the MX Component Communication Setup Utility.");
            }

            if (!PlcOptions.IsValidRejectDevice(options.RejectDevice))
            {
                failures.Add("Plc:RejectDevice must be one address: M<number> (M420), Y<octal number> (Y5, Y17) or D<number> (D1000).");
            }
        }

        if (options.RejectSignalBehaviour is not (PlcOptions.SignalUnconfirmed or PlcOptions.SignalOnOnly or PlcOptions.SignalPulse))
        {
            failures.Add("Plc:RejectSignalBehaviour must be Unconfirmed, OnOnly (write 1) or Pulse (write 1, then 0).");
        }

        if (options.UsesPulse
            && options.RejectPulseMilliseconds is < PlcOptions.MinPulseMilliseconds or > PlcOptions.MaxPulseMilliseconds)
        {
            failures.Add($"Plc:RejectPulseMilliseconds must be between {PlcOptions.MinPulseMilliseconds} and {PlcOptions.MaxPulseMilliseconds} for Pulse.");
        }

        if (options.RejectTimeWindowMilliseconds is < 0 or > 600000)
        {
            failures.Add("Plc:RejectTimeWindowMilliseconds must be unset (0) or between 1 and 600000.");
        }

        if (options.OperationTimeoutSeconds is < 1 or > 30)
        {
            failures.Add("Plc:OperationTimeoutSeconds must be between 1 and 30.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
