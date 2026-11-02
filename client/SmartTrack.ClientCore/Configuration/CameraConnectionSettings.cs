using System.Globalization;

namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// The part of the Camera configuration an operator may change in the window:
/// the source mode and the Camera's address and port. Deliberately without the
/// real-device approval, which only the client's startup configuration can give
/// (<see cref="CameraOptions.RealDeviceConnectionApproved"/>).
/// </summary>
/// <param name="Mode"><see cref="CameraOptions.FakeMode"/> or <see cref="CameraOptions.SickTcpMode"/>.</param>
/// <param name="Host">A literal IP address, or empty.</param>
/// <param name="Port">1–65535, or null when not set.</param>
public sealed record CameraConnectionSettings(string Mode, string Host, int? Port)
{
    public bool SelectsRealCamera => string.Equals(Mode, CameraOptions.SickTcpMode, StringComparison.Ordinal);

    public string Endpoint => Host.Length == 0 && Port is null ? "(not set)" : $"{(Host.Length == 0 ? "?" : Host)}:{Port?.ToString(CultureInfo.InvariantCulture) ?? "?"}";

    /// <summary>
    /// Checks what an operator entered. The address rules are those of the
    /// startup configuration (<see cref="CameraOptionsValidator.TryEndpointAddress"/>):
    /// a literal unicast IP, no host names. For the FakeCamera the address and
    /// port may stay empty; when given they must still be valid, so a later
    /// switch to SICK TCP never starts from a value that was never checked.
    /// Messages describe the problem and never repeat the entered value.
    /// </summary>
    public static IReadOnlyList<string> Validate(string? mode, string? host, string? portText, out CameraConnectionSettings? settings)
    {
        settings = null;
        var failures = new List<string>();
        if (mode is not (CameraOptions.FakeMode or CameraOptions.SickTcpMode))
        {
            failures.Add("Camera source: choose Fake Camera or SICK TCP.");
        }

        var real = mode == CameraOptions.SickTcpMode;
        var hostValue = host ?? "";
        if (hostValue.Length == 0)
        {
            if (real)
            {
                failures.Add("Camera IP address: required for SICK TCP.");
            }
        }
        else if (!CameraOptionsValidator.TryEndpointAddress(hostValue, out _))
        {
            failures.Add(
                "Camera IP address: enter the Camera's IPv4 or IPv6 address as digits, for example 192.168.3.100,"
                + " without spaces. Host names, 0.0.0.0, broadcast and multicast addresses are not accepted.");
        }

        int? port = null;
        var portValue = portText ?? "";
        if (portValue.Length == 0)
        {
            if (real)
            {
                failures.Add("Camera TCP port: required for SICK TCP.");
            }
        }
        else if (portValue.Any(c => c is < '0' or > '9') || portValue.Length > 5
                 || !int.TryParse(portValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                 || parsed is < 1 or > 65535)
        {
            failures.Add("Camera TCP port: enter a whole number from 1 to 65535.");
        }
        else
        {
            port = parsed;
        }

        if (failures.Count == 0)
        {
            settings = new CameraConnectionSettings(mode!, hostValue, port);
        }

        return failures;
    }
}

/// <summary>
/// Which Camera values the client's startup configuration (settings files or
/// environment variables, for example <c>Camera__Host</c>) sets explicitly. Those
/// win over the values saved from the window, so existing development and test
/// launch configurations behave exactly as before.
/// </summary>
public sealed record CameraStartupKeys(bool Mode, bool Host, bool Port)
{
    public static CameraStartupKeys None { get; } = new(false, false, false);

    public bool Any => Mode || Host || Port;
}
