namespace SmartTrack.ClientCore.Configuration;

public sealed class NovaLiveViewOptions
{
    public string Url { get; set; } = "";
}

public static class NovaLiveViewAddress
{
    public static Uri? Resolve(string? configured, string? cameraHost)
    {
        var text = configured;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (string.IsNullOrWhiteSpace(cameraHost)) return null;
            // The effective Camera Host is a literal IP address, validated by Camera settings.
            if (!CameraOptionsValidator.TryEndpointAddress(cameraHost, out var address)) return null;
            text = new UriBuilder("http", address.ToString()).Uri.AbsoluteUri;
        }
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
               && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0
            ? uri : null;
    }

    public static bool Allows(Uri origin, string destination) =>
        Uri.TryCreate(destination, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0
        && string.Equals(uri.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase)
        && uri.Port == origin.Port;
}
