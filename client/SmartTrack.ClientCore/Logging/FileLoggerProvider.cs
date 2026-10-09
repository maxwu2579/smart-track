using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace SmartTrack.ClientCore.Logging;

/// <summary>
/// Local rolling log file behind the standard ILogger interface.
///
/// Logging never blocks the caller: an entry is formatted and placed on a bounded
/// in-memory queue, and a single background task writes the queue to disk, one
/// unbuffered operating-system write per entry.
///
/// Failure policy while running:
///  - Queue full: the new entry is refused and counted.
///  - Write fails: the entry and the rest of its batch are lost and counted; the next
///    entry tries again.
///  - Old files cannot be deleted: reported as a retention failure and retried with
///    every write. Logging continues until <see cref="FileLoggerOptions.HardFileLimit"/>
///    files exist, then stops (as a write failure) until deletion succeeds.
///
/// Shutdown (<see cref="Dispose"/>):
///  1. New entries are refused from this point on.
///  2. The caller waits a bounded time for the writer to drain the queue.
///  3. If the wait times out the log is abandoned. From then on the writer starts no
///     further write. Everything not yet handed to the operating system is counted as
///     dropped and will not be written. The single write that may be in progress cannot
///     be cancelled; it is counted as uncertain until the call returns, and then as
///     written or lost.
///
/// Nothing here makes the log durable: queued entries are lost if the process is
/// killed, and a write the operating system accepted can still be lost with the disk.
/// All state is reported through <see cref="FileLogStatus"/>.
/// </summary>
[ProviderAlias("File")]
public sealed partial class FileLoggerProvider : ILoggerProvider
{
    internal const string FilePrefix = "client-";
    internal const string TruncationMarker = "...[truncated]";
    private const string FileSuffix = ".log";
    private const string Component = "SmartTrack.ClientCore.Logging";
    private const int MaxBatchSize = 256;

    private static readonly int NewLineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);

    private readonly FileLoggerOptions _options;
    private readonly FileLogStatus _status;
    private readonly TimeProvider _time;
    private readonly Func<string, Stream> _openAppend;
    private readonly Channel<string> _queue;
    private readonly Task _writer;
    private readonly int _maxLineBytes;

    private long _lostSinceLastWrite;
    private int _disposed;

    // Shutdown hand-over between Dispose and the writer. Guarded by _gate, which is
    // only ever held for a few field updates and never across file I/O.
    private readonly Lock _gate = new();
    private volatile bool _abandoned;
    private bool _entryInFlight;
    private int _batchUnclaimed;

    // Touched only by the writer task.
    private string _fileDate = "";
    private int _fileSequence;

    public FileLoggerProvider(FileLoggerOptions options, FileLogStatus status)
        : this(options, status, TimeProvider.System, OpenAppend)
    {
    }

    /// <summary>Test seam: lets tests control the clock and the file open call.</summary>
    internal FileLoggerProvider(
        FileLoggerOptions options, FileLogStatus status, TimeProvider time, Func<string, Stream> openAppend)
    {
        var failures = options.Validate();
        if (failures.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", failures), nameof(options));
        }

        _options = options;
        _status = status;
        _time = time;
        _openAppend = openAppend;
        _maxLineBytes =
            (int)Math.Min(FileLoggerOptions.MaxEntryBytes, options.MaxFileSizeBytes) - NewLineBytes;
        _queue = Channel.CreateBounded<string>(
            new BoundedChannelOptions(options.QueueCapacity) { SingleReader = true });
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>Test seam: completes when the background writer has exited.</summary>
    internal Task WriterCompletion => _writer;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 1. Refuse new entries. Once TryComplete returns no TryWrite can succeed.
        _queue.Writer.TryComplete();

        // 2. Bounded wait for the writer to drain what was accepted.
        if (_writer.Wait(TimeSpan.FromMilliseconds(_options.ShutdownFlushMilliseconds)))
        {
            return;
        }

        // 3. Abandon. The writer dequeues and claims entries only under this lock, so
        //    what is counted here is exactly what it will never write.
        lock (_gate)
        {
            if (_writer.IsCompleted)
            {
                return;
            }

            _abandoned = true;
            var dropped = _batchUnclaimed + _queue.Reader.Count;
            _batchUnclaimed = 0;
            _status.RecordShutdownTimedOut(dropped, uncertain: _entryInFlight ? 1 : 0);
        }
    }

    internal static Stream OpenAppend(string path) =>
        // bufferSize 1 turns FileStream buffering off: one entry is one OS write, so an
        // entry counted as written has been handed to the operating system.
        new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 1);

    /// <summary>
    /// Shortens <paramref name="text"/> so its UTF-8 encoding fits <paramref name="maxBytes"/>,
    /// cutting only between characters and ending with <see cref="TruncationMarker"/>.
    /// </summary>
    internal static string TruncateUtf8(string text, int maxBytes, out bool truncated)
    {
        truncated = Encoding.UTF8.GetByteCount(text) > maxBytes;
        if (!truncated)
        {
            return text;
        }

        var budget = maxBytes - TruncationMarker.Length;
        var bytes = 0;
        var chars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > budget)
            {
                break;
            }

            bytes += rune.Utf8SequenceLength;
            chars += rune.Utf16SequenceLength;
        }

        return string.Concat(text.AsSpan(0, chars), TruncationMarker);
    }

    private void Enqueue(LogLevel level, string category, string message, Exception? exception)
    {
        var line = FormatEntry(level, category, message, exception, out var truncated);

        // TryWrite never waits: it fails when the queue is full or shutdown has begun.
        if (_queue.Writer.TryWrite(line))
        {
            _status.RecordAccepted();
            if (truncated)
            {
                _status.RecordTruncated();
            }
        }
        else if (Volatile.Read(ref _disposed) != 0)
        {
            _status.RecordRejectedAfterShutdown();
        }
        else
        {
            Interlocked.Increment(ref _lostSinceLastWrite);
            _status.RecordQueueFull();
        }
    }

    /// <summary>
    /// Builds one line that is guaranteed to fit both the entry limit and a log file.
    /// The message is shortened first so the timestamp, level, component and exception
    /// type survive; only if those alone are too long is the whole line shortened.
    /// </summary>
    private string FormatEntry(
        LogLevel level, string category, string message, Exception? exception, out bool truncated)
    {
        // Line breaks are flattened so one entry is always one line.
        var text = message.ReplaceLineEndings(" ");
        var prefix = FormatPrefix(level, category.ReplaceLineEndings(" "));
        // Type only: exception messages can carry request data and credentials.
        var suffix = exception is null ? "" : $" | {exception.GetType().Name}";

        var budget = _maxLineBytes - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
        if (budget >= TruncationMarker.Length)
        {
            return prefix + TruncateUtf8(text, budget, out truncated) + suffix;
        }

        return TruncateUtf8(prefix + text + suffix, _maxLineBytes, out truncated);
    }

    private string FormatPrefix(LogLevel level, string category) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{_time.GetUtcNow():yyyy-MM-dd'T'HH:mm:ss.fff'Z'} [{level}] {category}: ");

    private async Task WriteLoopAsync()
    {
        var batch = new List<string>(MaxBatchSize);
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            if (!TryDequeueBatch(batch))
            {
                return;
            }

            WriteBatch(batch);
        }
    }

    private bool TryDequeueBatch(List<string> batch)
    {
        batch.Clear();
        lock (_gate)
        {
            if (_abandoned)
            {
                return false;
            }

            while (batch.Count < MaxBatchSize && _queue.Reader.TryRead(out var line))
            {
                batch.Add(line);
            }

            _batchUnclaimed = batch.Count;
            return true;
        }
    }

    private void WriteBatch(List<string> batch)
    {
        var lostBefore = Interlocked.Exchange(ref _lostSinceLastWrite, 0);
        var lostToFailuresBefore = _status.EntriesLostToWriteFailures;
        var noticeWritten = lostBefore == 0;
        try
        {
            Directory.CreateDirectory(_options.Directory);
            if (_status.IsRetentionFailing)
            {
                ApplyRetention(_options.RetainedFileCount);
            }

            Stream? stream = null;
            try
            {
                if (!noticeWritten)
                {
                    var notice = FormatPrefix(LogLevel.Warning, Component)
                        + $"{lostBefore} log entries were lost before this point (queue full or write failure).";
                    if (!TryWriteLine(ref stream, notice, isEntry: false))
                    {
                        return;
                    }

                    noticeWritten = true;
                }

                foreach (var line in batch)
                {
                    if (!TryWriteLine(ref stream, line, isEntry: true))
                    {
                        return;
                    }
                }
            }
            finally
            {
                stream?.Dispose();
            }

            _status.RecordWriteSucceeded();
        }
        catch (Exception ex)
        {
            // Logging must never take the application down, whatever the cause.
            // The entry that failed has already been recorded; the rest of the batch
            // is lost with it unless shutdown has already counted it as dropped.
            int unclaimed;
            lock (_gate)
            {
                unclaimed = _batchUnclaimed;
                _batchUnclaimed = 0;
            }

            _status.RecordWriteFailed(
                ex is LogStorageLimitException ? "LogStorageLimit" : ex.GetType().Name, unclaimed);

            // Carried forward so the next successful write can say how much is missing.
            // Only this thread records write failures, so the difference is this batch's.
            Interlocked.Add(
                ref _lostSinceLastWrite,
                (noticeWritten ? 0 : lostBefore) + (_status.EntriesLostToWriteFailures - lostToFailuresBefore));
        }
    }

    /// <summary>
    /// Writes one line. Returns false, without writing, once shutdown has abandoned the log.
    /// An entry is claimed under the lock, written outside it, and resolved under the lock,
    /// so shutdown always knows whether a write is in progress.
    /// </summary>
    private bool TryWriteLine(ref Stream? stream, string line, bool isEntry)
    {
        lock (_gate)
        {
            if (_abandoned)
            {
                return false;
            }

            if (isEntry)
            {
                _batchUnclaimed--;
                _entryInFlight = true;
            }
        }

        var outcome = WriteOutcome.Failed;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            if (stream is null || (stream.Length > 0 && stream.Length + bytes.Length > _options.MaxFileSizeBytes))
            {
                stream?.Dispose();
                stream = null;
                stream = OpenFileWithRoomFor(bytes.Length);
            }

            // Opening a file can block too. If shutdown gave up meanwhile, do not start
            // the write: the entry is then known not to have been written.
            if (_abandoned)
            {
                outcome = WriteOutcome.NotStarted;
                return false;
            }

            stream.Write(bytes);
            outcome = WriteOutcome.Written;
            return true;
        }
        finally
        {
            if (isEntry)
            {
                lock (_gate)
                {
                    _entryInFlight = false;
                    // After abandonment this entry was reported as uncertain.
                    var wasUncertain = _abandoned;
                    switch (outcome)
                    {
                        case WriteOutcome.Written:
                            _status.RecordEntryWritten(wasUncertain);
                            break;
                        case WriteOutcome.NotStarted:
                            _status.RecordEntryDroppedAtShutdown(wasUncertain);
                            break;
                        default:
                            _status.RecordEntryLostToWriteFailure(wasUncertain);
                            break;
                    }
                }
            }
        }
    }

    private Stream OpenFileWithRoomFor(int byteCount)
    {
        var date = _time.GetUtcNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (date != _fileDate)
        {
            _fileDate = date;
            _fileSequence = LatestSequenceOnDisk(date);
        }

        while (true)
        {
            var path = PathFor(_fileDate, _fileSequence);
            if (!File.Exists(path))
            {
                // Make room before creating a file, and refuse to create one if old
                // files are piling up because they cannot be deleted.
                var remaining = ApplyRetention(_options.RetainedFileCount - 1);
                if (remaining >= _options.HardFileLimit)
                {
                    throw new LogStorageLimitException();
                }
            }

            var stream = _openAppend(path);
            if (stream.Length == 0 || stream.Length + byteCount <= _options.MaxFileSizeBytes)
            {
                return stream;
            }

            stream.Dispose();
            _fileSequence++;
        }
    }

    private string PathFor(string date, int sequence) =>
        Path.Combine(_options.Directory, $"{FilePrefix}{date}-{sequence:0000}{FileSuffix}");

    private int LatestSequenceOnDisk(string date) =>
        OwnedFiles().Where(f => f.Date == date).Select(f => f.Sequence).DefaultIfEmpty(1).Max();

    /// <summary>
    /// Files this provider created, oldest first. Ownership is decided by the exact name
    /// pattern client-YYYYMMDD-NNNN.log; nothing else in the directory is ever touched.
    /// </summary>
    private List<(string Path, string Date, int Sequence)> OwnedFiles()
    {
        var owned = new List<(string Path, string Date, int Sequence)>();
        foreach (var path in Directory.EnumerateFiles(_options.Directory, FilePrefix + "*" + FileSuffix))
        {
            var match = OwnedFileName().Match(Path.GetFileName(path));
            if (match.Success
                && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
            {
                owned.Add((path, match.Groups[1].Value, sequence));
            }
        }

        owned.Sort((a, b) =>
        {
            var byDate = string.CompareOrdinal(a.Date, b.Date);
            return byDate != 0 ? byDate : a.Sequence.CompareTo(b.Sequence);
        });
        return owned;
    }

    /// <summary>
    /// Deletes the oldest owned files until at most <paramref name="keep"/> remain, and
    /// reports the result. Returns how many owned files are left. A file that cannot be
    /// deleted is skipped, recorded, and tried again with the next write.
    /// </summary>
    private int ApplyRetention(int keep)
    {
        if (_abandoned)
        {
            return 0;
        }

        List<(string Path, string Date, int Sequence)> owned;
        try
        {
            owned = OwnedFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.RecordRetentionFailed(ex.GetType().Name, filesOverLimit: 0);
            return 0;
        }

        var remaining = owned.Count;
        string? failure = null;
        foreach (var file in owned.Take(Math.Max(0, owned.Count - keep)))
        {
            try
            {
                File.Delete(file.Path);
                remaining--;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex.GetType().Name;
            }
        }

        if (failure is null)
        {
            _status.RecordRetentionSucceeded();
        }
        else
        {
            _status.RecordRetentionFailed(failure, filesOverLimit: remaining - keep);
        }

        return remaining;
    }

    [GeneratedRegex(@"^client-(\d{8})-(\d{4,9})\.log$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnedFileName();

    private enum WriteOutcome
    {
        Failed,
        Written,
        NotStarted,
    }

    /// <summary>Raised instead of creating a file once undeletable files reach the hard limit.</summary>
    private sealed class LogStorageLimitException : IOException;

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = LogRedactor.Redact(
                formatter(state, exception), state as IEnumerable<KeyValuePair<string, object?>>);
            provider.Enqueue(logLevel, category, message, exception);
        }
    }
}
