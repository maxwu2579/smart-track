using System.Diagnostics;

namespace SmartTrack.ClientCore.Logging;

/// <summary>Overall condition of the file log, most serious first.</summary>
public enum FileLogHealth
{
    Healthy,

    /// <summary>Old log files could not be deleted; entries are still being written.</summary>
    RetentionFailing,

    /// <summary>The most recent attempt to write an entry failed.</summary>
    WriteFailing,

    /// <summary>Shutdown gave up waiting for the writer; logging has stopped.</summary>
    ShutdownTimedOut,
}

/// <summary>
/// Health and accounting of the file log, readable from any thread. This is how a
/// logging failure is made visible: the log cannot report its own failure by logging it.
///
/// Every accepted entry ends in exactly one of: written, lost to a write failure,
/// dropped at shutdown, or (only while an operating-system call is still outstanding
/// after a shutdown timeout) uncertain. So, once the writer has stopped:
///   AcceptedEntries = WrittenEntries + EntriesLostToWriteFailures
///                     + DroppedAtShutdown + UncertainEntries
/// Entries refused before they were accepted are counted separately.
/// Each property is exact on its own; reading several is not an atomic snapshot.
/// </summary>
public sealed class FileLogStatus
{
    private long _accepted;
    private long _written;
    private long _lostToWriteFailures;
    private long _droppedAtShutdown;
    private long _uncertain;
    private long _droppedQueueFull;
    private long _rejectedAfterShutdown;
    private long _truncated;
    private long _filesOverRetentionLimit;
    private volatile string? _writeFailureType;
    private volatile string? _retentionFailureType;
    private volatile bool _shutdownTimedOut;

    /// <summary>Entries placed on the queue.</summary>
    public long AcceptedEntries => Interlocked.Read(ref _accepted);

    /// <summary>Entries whose write call returned successfully.</summary>
    public long WrittenEntries => Interlocked.Read(ref _written);

    /// <summary>Accepted entries discarded because writing to the file failed.</summary>
    public long EntriesLostToWriteFailures => Interlocked.Read(ref _lostToWriteFailures);

    /// <summary>Accepted entries that were definitely not written because shutdown timed out.</summary>
    public long DroppedAtShutdown => Interlocked.Read(ref _droppedAtShutdown);

    /// <summary>
    /// Entries whose write was in progress when shutdown timed out and has not returned.
    /// At most one. It moves to written, lost or dropped if the call ever returns.
    /// </summary>
    public long UncertainEntries => Interlocked.Read(ref _uncertain);

    /// <summary>Entries refused because the queue was full. Never accepted.</summary>
    public long DroppedQueueFull => Interlocked.Read(ref _droppedQueueFull);

    /// <summary>Entries refused because shutdown had begun. Never accepted.</summary>
    public long RejectedAfterShutdown => Interlocked.Read(ref _rejectedAfterShutdown);

    /// <summary>All entries that were definitely not written, other than write failures.</summary>
    public long DroppedEntries => DroppedQueueFull + RejectedAfterShutdown + DroppedAtShutdown;

    /// <summary>Entries shortened to fit the size limit. They are written, with a marker.</summary>
    public long TruncatedEntries => Interlocked.Read(ref _truncated);

    /// <summary>Log files beyond the retention limit that could not be deleted.</summary>
    public long FilesOverRetentionLimit => Interlocked.Read(ref _filesOverRetentionLimit);

    /// <summary>True while the most recent write attempt failed.</summary>
    public bool IsFailing => _writeFailureType is not null;

    /// <summary>True while old log files cannot be deleted.</summary>
    public bool IsRetentionFailing => _retentionFailureType is not null;

    /// <summary>True once shutdown gave up waiting for the writer.</summary>
    public bool ShutdownTimedOut => _shutdownTimedOut;

    /// <summary>Exception type of the current write failure. Never the exception message.</summary>
    public string? LastFailureType => _writeFailureType;

    /// <summary>Exception type of the current retention failure. Never the exception message.</summary>
    public string? LastRetentionFailureType => _retentionFailureType;

    public FileLogHealth Health =>
        _shutdownTimedOut ? FileLogHealth.ShutdownTimedOut
        : _writeFailureType is not null ? FileLogHealth.WriteFailing
        : _retentionFailureType is not null ? FileLogHealth.RetentionFailing
        : FileLogHealth.Healthy;

    /// <summary>A short description that is safe to show to a user.</summary>
    public string Describe()
    {
        var lost = DroppedEntries + EntriesLostToWriteFailures;
        var retention = _retentionFailureType is { } retentionFailure
            ? $"old log files cannot be deleted ({retentionFailure}); {FilesOverRetentionLimit} over the limit"
            : null;

        switch (Health)
        {
            case FileLogHealth.ShutdownTimedOut:
                return $"Stopped: shutdown timed out; {lost} entries lost, {UncertainEntries} uncertain";
            case FileLogHealth.WriteFailing:
                var writing = $"Not writing to the log file ({_writeFailureType}); {lost} entries lost";
                return retention is null ? writing : $"{writing}; {retention}";
            case FileLogHealth.RetentionFailing:
                return $"Writing, but {retention}";
            default:
                return lost == 0 ? "OK" : $"OK ({lost} entries were lost earlier)";
        }
    }

    internal void RecordAccepted() => Interlocked.Increment(ref _accepted);

    internal void RecordQueueFull() => Interlocked.Increment(ref _droppedQueueFull);

    internal void RecordRejectedAfterShutdown() => Interlocked.Increment(ref _rejectedAfterShutdown);

    internal void RecordTruncated() => Interlocked.Increment(ref _truncated);

    internal void RecordEntryWritten(bool wasUncertain)
    {
        Interlocked.Increment(ref _written);
        ResolveUncertain(wasUncertain);
    }

    internal void RecordEntryLostToWriteFailure(bool wasUncertain)
    {
        Interlocked.Increment(ref _lostToWriteFailures);
        ResolveUncertain(wasUncertain);
    }

    internal void RecordEntryDroppedAtShutdown(bool wasUncertain)
    {
        Interlocked.Increment(ref _droppedAtShutdown);
        ResolveUncertain(wasUncertain);
    }

    /// <param name="exceptionType">What failed.</param>
    /// <param name="furtherLostEntries">Entries lost in addition to the one already recorded.</param>
    internal void RecordWriteFailed(string exceptionType, long furtherLostEntries)
    {
        Interlocked.Add(ref _lostToWriteFailures, furtherLostEntries);
        var wasHealthy = _writeFailureType is null;
        _writeFailureType = exceptionType;
        if (wasHealthy)
        {
            // Reported once per failure episode, through a channel that is not this logger.
            Trace.TraceWarning($"Smart Track client log file is not writable ({exceptionType}).");
        }
    }

    internal void RecordWriteSucceeded() => _writeFailureType = null;

    internal void RecordRetentionFailed(string exceptionType, long filesOverLimit)
    {
        Interlocked.Exchange(ref _filesOverRetentionLimit, filesOverLimit);
        var wasHealthy = _retentionFailureType is null;
        _retentionFailureType = exceptionType;
        if (wasHealthy)
        {
            Trace.TraceWarning($"Smart Track client log retention is failing ({exceptionType}).");
        }
    }

    internal void RecordRetentionSucceeded()
    {
        Interlocked.Exchange(ref _filesOverRetentionLimit, 0);
        _retentionFailureType = null;
    }

    internal void RecordShutdownTimedOut(long dropped, long uncertain)
    {
        Interlocked.Add(ref _droppedAtShutdown, dropped);
        Interlocked.Add(ref _uncertain, uncertain);
        _shutdownTimedOut = true;
        Trace.TraceWarning("Smart Track client log did not finish writing before shutdown timed out.");
    }

    private void ResolveUncertain(bool wasUncertain)
    {
        if (wasUncertain)
        {
            Interlocked.Decrement(ref _uncertain);
        }
    }
}
