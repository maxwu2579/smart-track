namespace SmartTrack.ClientCore.Logging;

/// <summary>
/// Limits of the local log file, bound from the "Logging:File" configuration section.
///
/// No file written by the logger exceeds <see cref="MaxFileSizeBytes"/>, because a single
/// entry is shortened to fit (see <see cref="MaxEntryBytes"/>). Normally at most
/// <see cref="RetainedFileCount"/> files exist. If old files cannot be deleted, logging
/// continues up to twice that number and then stops until deletion succeeds.
/// </summary>
public sealed class FileLoggerOptions
{
    public const string SectionName = "Logging:File";

    /// <summary>
    /// Largest encoded size of one entry, line break included. An entry is shortened to
    /// this or to <see cref="MaxFileSizeBytes"/>, whichever is smaller.
    /// </summary>
    public const int MaxEntryBytes = 8 * 1024;

    /// <summary>Set by the application, not by configuration.</summary>
    public string Directory { get; set; } = "";

    /// <summary>A file is closed and a new one started before it would exceed this size.</summary>
    public long MaxFileSizeBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Number of log files kept; older ones are deleted when a new file is started.</summary>
    public int RetainedFileCount { get; set; } = 10;

    /// <summary>Entries waiting to be written. When full, new entries are dropped and counted.</summary>
    public int QueueCapacity { get; set; } = 2048;

    /// <summary>How long shutdown waits for queued entries to reach the file.</summary>
    public int ShutdownFlushMilliseconds { get; set; } = 2000;

    /// <summary>
    /// Files allowed on disk when old ones cannot be deleted. Reaching it stops logging.
    /// </summary>
    public int HardFileLimit => RetainedFileCount * 2;

    public IReadOnlyList<string> Validate()
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(Directory))
        {
            failures.Add("Logging:File directory is required.");
        }

        if (MaxFileSizeBytes is < 1024 or > 100 * 1024 * 1024)
        {
            failures.Add("Logging:File:MaxFileSizeBytes must be between 1024 and 104857600.");
        }

        if (RetainedFileCount is < 1 or > 100)
        {
            failures.Add("Logging:File:RetainedFileCount must be between 1 and 100.");
        }

        if (QueueCapacity is < 1 or > 65536)
        {
            failures.Add("Logging:File:QueueCapacity must be between 1 and 65536.");
        }

        if (ShutdownFlushMilliseconds is < 0 or > 30000)
        {
            failures.Add("Logging:File:ShutdownFlushMilliseconds must be between 0 and 30000.");
        }

        return failures;
    }
}
