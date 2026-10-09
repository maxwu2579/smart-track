namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// Non-sensitive client settings, bound from the "SmartTrack" configuration section.
/// The client never holds database connection details, credentials or license data.
/// </summary>
public sealed class ClientOptions
{
    public const string SectionName = "SmartTrack";

    /// <summary>Development, Test or Production. Set by the host, not by a settings file.</summary>
    public string Environment { get; set; } = "";

    public string ApiBaseUrl { get; set; } = "";

    public int HttpTimeoutSeconds { get; set; } = 10;
}
