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

    /// <summary>
    /// Turns on the Fake scanning station (FakeCamera, FakePLC and the internal Fake
    /// backend endpoints). Off unless asked for; refused in Production, and only
    /// with a backend on this machine.
    /// </summary>
    public bool FakeScanEnabled { get; set; }

    /// <summary>
    /// How many times a request whose outcome is unknown is sent again, with the
    /// same identity and content. A communication setting, not a PLC timing rule.
    /// </summary>
    public int HttpRetryCount { get; set; } = 2;

    public int HttpRetryDelayMilliseconds { get; set; } = 300;

    /// <summary>
    /// Where the client keeps its own small local state (the record of profile
    /// saves that are not settled). Empty means the per-user local application
    /// data folder. Never a place for credentials or production data.
    /// </summary>
    public string StateDirectory { get; set; } = "";

    /// <summary>
    /// How long a History Excel export may take, end to end (Phase 1.1G-M3-3B). The backend
    /// builds the whole workbook before answering: 100 000 rows took about 70 s when measured.
    /// An export is sent once and never retried automatically.
    /// </summary>
    public int HistoryExportTimeoutSeconds { get; set; } = 300;
}
