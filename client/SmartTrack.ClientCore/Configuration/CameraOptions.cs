using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// Which Camera source the client uses, bound from the "Camera" configuration
/// section. The default is the FakeCamera: nothing connects to a device unless a
/// configuration explicitly selects the real adapter AND records the Owner's
/// approval to connect. No device address is shipped in any settings file.
/// </summary>
public sealed class CameraOptions
{
    public ImagePreviewOptions ImagePreview { get; set; } = new();
    public NovaLiveViewOptions LiveView { get; set; } = new();
    public const string SectionName = "Camera";

    public const string FakeMode = "Fake";

    /// <summary>The real SICK InspectorP611 result stream: the Camera is the TCP server, Windows the client.</summary>
    public const string SickTcpMode = "SickTcp";

    /// <summary><see cref="FakeMode"/> (default) or <see cref="SickTcpMode"/>.</summary>
    public string Mode { get; set; } = FakeMode;

    /// <summary>
    /// Second, separate switch for the real adapter: true only when the Owner has
    /// approved connecting to the device named by <see cref="Host"/> and <see cref="Port"/>.
    /// </summary>
    public bool RealDeviceConnectionApproved { get; set; }

    /// <summary>The Camera's IP address, as a literal (no host names). Empty by default.</summary>
    public string Host { get; set; } = "";

    /// <summary>The Camera's TCP port. 0 (unset) by default.</summary>
    public int Port { get; set; }

    public int ConnectTimeoutSeconds { get; set; } = 5;

    /// <summary>First pause before reconnecting; doubled after each failure up to <see cref="MaxReconnectDelayMilliseconds"/>.</summary>
    public int ReconnectDelayMilliseconds { get; set; } = 1000;

    public int MaxReconnectDelayMilliseconds { get; set; } = 30000;

    public bool UsesRealCamera => string.Equals(Mode, SickTcpMode, StringComparison.Ordinal);
}

public sealed class ImagePreviewOptions
{
    public string Folder { get; set; } = "";
    public string Match { get; set; } = "Latest";
    public string NumberField { get; set; } = "Img";
    public int MatchTimeoutMilliseconds { get; set; } = 3000;
}

/// <summary>
/// Rejects an invalid Camera configuration at startup. Messages name the setting,
/// never repeat its value.
/// </summary>
public sealed class CameraOptionsValidator : IValidateOptions<CameraOptions>
{
    public ValidateOptionsResult Validate(string? name, CameraOptions options)
    {
        var failures = new List<string>();
        if (options.ImagePreview.Match is not ("Latest" or "ImageNumber"))
        {
            failures.Add("Camera:ImagePreview:Match must be Latest or ImageNumber.");
        }

        if (!Scanning.CameraFieldRules.IsValidName(options.ImagePreview.NumberField))
        {
            failures.Add("Camera:ImagePreview:NumberField must be a valid Camera field name.");
        }

        if (options.ImagePreview.MatchTimeoutMilliseconds is < 500 or > 10000)
        {
            failures.Add("Camera:ImagePreview:MatchTimeoutMilliseconds must be between 500 and 10000.");
        }
        if (options.Mode is not (CameraOptions.FakeMode or CameraOptions.SickTcpMode))
        {
            failures.Add("Camera:Mode must be Fake or SickTcp.");
        }

        if (options.UsesRealCamera)
        {
            if (!options.RealDeviceConnectionApproved)
            {
                failures.Add(
                    "Camera:Mode SickTcp connects to a real device and also needs Camera:RealDeviceConnectionApproved"
                    + " set to true, recording the Owner's approval.");
            }

            if (!TryEndpointAddress(options.Host, out _))
            {
                failures.Add("Camera:Host must be the Camera's IPv4 or IPv6 address written as a literal (no host names, not any/broadcast/multicast).");
            }

            if (options.Port is < 1 or > 65535)
            {
                failures.Add("Camera:Port must be between 1 and 65535.");
            }
        }

        if (options.ConnectTimeoutSeconds is < 1 or > 60)
        {
            failures.Add("Camera:ConnectTimeoutSeconds must be between 1 and 60.");
        }

        if (options.ReconnectDelayMilliseconds is < 100 or > 60000)
        {
            failures.Add("Camera:ReconnectDelayMilliseconds must be between 100 and 60000.");
        }

        if (options.MaxReconnectDelayMilliseconds < options.ReconnectDelayMilliseconds
            || options.MaxReconnectDelayMilliseconds > 300000)
        {
            failures.Add("Camera:MaxReconnectDelayMilliseconds must be at least ReconnectDelayMilliseconds and at most 300000.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>A literal unicast IP address. Host names are refused: name resolution is not part of the device contract.</summary>
    public static bool TryEndpointAddress(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || !IPAddress.TryParse(text, out var parsed))
        {
            return false;
        }

        // IPAddress.TryParse also accepts forms such as "1" or "0x01"; only the canonical spelling is a literal here.
        if (!string.Equals(parsed.ToString(), text, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var unusable = parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) || parsed.Equals(IPAddress.Broadcast)
            || (parsed.AddressFamily == AddressFamily.InterNetwork && parsed.GetAddressBytes()[0] >= 224)
            || (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.IsIPv6Multicast);
        if (unusable)
        {
            return false;
        }

        address = parsed;
        return true;
    }
}
