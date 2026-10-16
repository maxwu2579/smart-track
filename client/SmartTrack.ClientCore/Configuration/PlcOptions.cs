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
    /// Windows sets it ON once per authorised RED request; the PLC program owns its reset
    /// and the mechanical action.
    /// </summary>
    public string RejectDevice { get; set; } = "";

    /// <summary>How long one MX Component call may take before its outcome is treated as unknown.</summary>
    public int OperationTimeoutSeconds { get; set; } = 5;

    public bool UsesRealPlc => string.Equals(Mode, MxComponentMode, StringComparison.Ordinal);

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

        if (options.OperationTimeoutSeconds is < 1 or > 30)
        {
            failures.Add("Plc:OperationTimeoutSeconds must be between 1 and 30.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
