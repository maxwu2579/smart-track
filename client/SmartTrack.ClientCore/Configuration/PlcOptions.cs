using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// Which Reject device the client uses, bound from the "Plc" configuration section.
/// The default is the FakePLC: nothing is written to a PLC unless a configuration
/// explicitly selects MX Component AND records the Owner's approval to write. No
/// PLC setting is shipped in any settings file.
/// </summary>
public sealed partial class PlcOptions
{
    public const string SectionName = "Plc";

    public const string FakeMode = "Fake";

    /// <summary>Mitsubishi MX Component (ActUtlType), through a logical station configured with its Communication Setup Utility.</summary>
    public const string MxComponentMode = "MxComponent";

    /// <summary><see cref="FakeMode"/> (default) or <see cref="MxComponentMode"/>.</summary>
    public string Mode { get; set; } = FakeMode;

    /// <summary>Second, separate switch: true only when the Owner has approved writing to the real PLC.</summary>
    public bool RealDeviceWriteApproved { get; set; }

    /// <summary>The MX Component logical station (the factory configuration names station 1). Unset (-1) by default.</summary>
    public int LogicalStationNumber { get; set; } = -1;

    /// <summary>
    /// The Reject signal: one internal relay bit, such as <c>M420</c> or <c>M430</c>. No default.
    /// What Windows writes to it is set by <see cref="RejectSignalBehaviour"/>.
    /// </summary>
    public string RejectDevice { get; set; } = "";

    /// <summary>Not confirmed (default): no real Reject write is made.</summary>
    public const string SignalUnconfirmed = "Unconfirmed";

    /// <summary>
    /// Windows sets the bit ON once per authorised RED request and the PLC program owns its reset.
    /// Reserved: refused at startup in this build (see <see cref="RejectSignalBehaviour"/>).
    /// </summary>
    public const string SignalOnOnly = "OnOnly";

    /// <summary>
    /// What Windows writes to <see cref="RejectDevice"/> (P-15). Unresolved: the Owner understood that the
    /// PLC resets the bit, while a factory screen describes HIGH -> 100 ms -> LOW. Until the PLC engineer
    /// confirms ON only or ON then OFF, only <see cref="SignalUnconfirmed"/> is accepted, so no real write is
    /// made. No pulse (ON then OFF) is implemented.
    /// </summary>
    public string RejectSignalBehaviour { get; set; } = SignalUnconfirmed;

    /// <summary>How long one MX Component call may take before its outcome is treated as unknown.</summary>
    public int OperationTimeoutSeconds { get; set; } = 5;

    public bool UsesRealPlc => string.Equals(Mode, MxComponentMode, StringComparison.Ordinal);

    /// <summary>True only for a confirmed write behaviour; the driver writes nothing otherwise.</summary>
    public bool RejectSignalConfirmed => string.Equals(RejectSignalBehaviour, SignalOnOnly, StringComparison.Ordinal);

    /// <summary>An M (internal relay) device, decimal number without leading zeros: M420, M430.</summary>
    [GeneratedRegex("^M(0|[1-9][0-9]{0,5})$", RegexOptions.CultureInvariant)]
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

        if (options.UsesRealPlc)
        {
            if (!options.RealDeviceWriteApproved)
            {
                failures.Add(
                    "Plc:Mode MxComponent writes to a real PLC and also needs Plc:RealDeviceWriteApproved set to true,"
                    + " recording the Owner's approval.");
            }

            if (options.LogicalStationNumber is < 0 or > 1023)
            {
                failures.Add("Plc:LogicalStationNumber must be set (0-1023), as configured in the MX Component Communication Setup Utility.");
            }

            if (!PlcOptions.IsValidRejectDevice(options.RejectDevice))
            {
                failures.Add("Plc:RejectDevice must be one internal relay bit written as M<number>, for example M420 or M430.");
            }
        }

        if (!string.Equals(options.RejectSignalBehaviour, PlcOptions.SignalUnconfirmed, StringComparison.Ordinal))
        {
            failures.Add(
                "Plc:RejectSignalBehaviour must be Unconfirmed in this build: the PLC engineer has not confirmed whether"
                + " Windows sends ON only or ON then OFF, so real Reject writes stay disabled.");
        }

        if (options.OperationTimeoutSeconds is < 1 or > 30)
        {
            failures.Add("Plc:OperationTimeoutSeconds must be between 1 and 30.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
