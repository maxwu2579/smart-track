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
    /// Same-machine start (set by Start-SmartTrack.ps1): the launcher opens the client while the backend is still
    /// starting, and the client waits up to this many seconds, behind its start screen, for the backend to be ready
    /// before the main window opens (Api.BackendStartupWait). 0, the default: no wait.
    /// </summary>
    public int StartupWaitSeconds { get; set; }

    /// <summary>
    /// Development and test only: the business requests go to the backend's internal, unauthenticated Fake
    /// endpoints. Off unless asked for; refused in Production, and only with a backend on this machine.
    /// It says nothing about the devices: the Camera and PLC modes are separate settings.
    /// </summary>
    public bool FakeScanEnabled { get; set; }

    /// <summary>
    /// The station credential file (same-machine production): a DPAPI blob for the current Windows user,
    /// written by the installation's management command. Set: the business requests go to the station API
    /// with this credential. Empty: no station API. Never the credential itself.
    /// </summary>
    public string StationCredentialFile { get; set; } = "";

    /// <summary>True when the business requests use the station API (a station credential file is configured).</summary>
    public bool StationApiEnabled => StationCredentialFile.Length > 0;

    /// <summary>
    /// True when the client has a business API at all: the station API, or the internal Fake endpoints in
    /// development and test. False: the operator areas are inactive.
    /// </summary>
    public bool BusinessApiEnabled => StationApiEnabled || FakeScanEnabled;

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
