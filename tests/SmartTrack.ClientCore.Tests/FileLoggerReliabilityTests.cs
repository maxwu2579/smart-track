using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Logging;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// M0.2: shutdown accounting, retention failures and oversized entries. Everything runs
/// in a throw-away temp directory; blocked disks are simulated with events, not sleeps.
/// </summary>
public sealed class FileLoggerReliabilityTests : IDisposable
{
    private const string Category = "Synthetic.Component";
    private const string Prefix = "2026-01-02T10:00:00.000Z [Information] Synthetic.Component: ";

    private static readonly int NewLineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "SmartTrackV2.Tests", Guid.NewGuid().ToString("N"));

    private readonly FileLogStatus _status = new();
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // --- P1-A: shutdown -----------------------------------------------------

    [Fact]
    public async Task Timeout_during_a_blocked_write_drops_the_queue_and_leaves_one_entry_uncertain()
    {
        using var disk = new GatedDisk();
        var provider = CreateGated(disk, o => o.ShutdownFlushMilliseconds = 100);
        try
        {
            var logger = provider.CreateLogger(Category);
            logger.LogInformation("e0");
            Assert.True(disk.WriteEntered.Wait(TimeSpan.FromSeconds(10)));
            logger.LogInformation("e1");
            logger.LogInformation("e2");
            logger.LogInformation("e3");

            var stopwatch = Stopwatch.StartNew();
            provider.Dispose();

            // Bounded for the caller even though the operating-system write never returned.
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Equal(FileLogHealth.ShutdownTimedOut, _status.Health);
            Assert.Contains("shutdown timed out", _status.Describe());
            Assert.Equal(4, _status.AcceptedEntries);
            Assert.Equal(0, _status.WrittenEntries);
            Assert.Equal(1, _status.UncertainEntries);
            Assert.Equal(3, _status.DroppedAtShutdown);
            AssertBalanced();

            // Repeated Dispose changes nothing and does not wait again.
            stopwatch.Restart();
            provider.Dispose();
            provider.Dispose();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
            Assert.Equal(3, _status.DroppedAtShutdown);
            Assert.Equal(1, _status.UncertainEntries);

            // New entries are refused, not queued.
            logger.LogInformation("late");
            Assert.Equal(1, _status.RejectedAfterShutdown);
            Assert.Equal(4, _status.AcceptedEntries);
        }
        finally
        {
            disk.Release.Set();
            await provider.WriterCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // The blocked write completed; nothing that was queued behind it was written.
        Assert.Equal(1, _status.WrittenEntries);
        Assert.Equal(0, _status.UncertainEntries);
        Assert.Equal(3, _status.DroppedAtShutdown);
        Assert.Equal(0, _status.EntriesLostToWriteFailures);
        AssertBalanced();
        Assert.Equal(1, disk.Opens);
        Assert.Equal(1, disk.Writes);
        Assert.EndsWith(": e0", Assert.Single(ReadLines()));
    }

    [Fact]
    public async Task Uncertain_entry_becomes_lost_when_the_blocked_write_finally_fails()
    {
        using var disk = new GatedDisk { FailWhenReleased = true };
        var provider = CreateGated(disk, o => o.ShutdownFlushMilliseconds = 100);
        try
        {
            var logger = provider.CreateLogger(Category);
            logger.LogInformation("e0");
            Assert.True(disk.WriteEntered.Wait(TimeSpan.FromSeconds(10)));
            logger.LogInformation("e1");
            provider.Dispose();

            Assert.Equal(1, _status.UncertainEntries);
            Assert.Equal(1, _status.DroppedAtShutdown);
        }
        finally
        {
            disk.Release.Set();
            await provider.WriterCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(0, _status.UncertainEntries);
        Assert.Equal(0, _status.WrittenEntries);
        Assert.Equal(1, _status.EntriesLostToWriteFailures);
        Assert.Equal(1, _status.DroppedAtShutdown);
        AssertBalanced();
        Assert.Empty(ReadLines());
    }

    [Fact]
    public async Task No_write_starts_once_shutdown_has_timed_out()
    {
        // Twenty entries are accepted while the disk is stuck: some already taken from
        // the queue by the writer, the rest still queued. Only the first may be written.
        using var disk = new GatedDisk();
        var provider = CreateGated(disk, o => o.ShutdownFlushMilliseconds = 100, startBlocked: true);
        try
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 20; i++)
            {
                logger.LogInformation("batched {Index}", i);
            }

            disk.OpenRelease.Set();
            Assert.True(disk.WriteEntered.Wait(TimeSpan.FromSeconds(10)));
            provider.Dispose();

            Assert.Equal(1, _status.UncertainEntries);
            Assert.Equal(19, _status.DroppedAtShutdown);
        }
        finally
        {
            disk.Release.Set();
            await provider.WriterCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, disk.Writes);
        Assert.Equal(1, _status.WrittenEntries);
        Assert.Equal(19, _status.DroppedAtShutdown);
        AssertBalanced();
        Assert.Single(ReadLines());
    }

    [Fact]
    public async Task Zero_flush_time_abandons_immediately_and_still_accounts_for_every_entry()
    {
        using var disk = new GatedDisk();
        var provider = CreateGated(disk, o => o.ShutdownFlushMilliseconds = 0);
        try
        {
            var logger = provider.CreateLogger(Category);
            logger.LogInformation("e0");
            Assert.True(disk.WriteEntered.Wait(TimeSpan.FromSeconds(10)));
            logger.LogInformation("e1");
            provider.Dispose();
            AssertBalanced();
        }
        finally
        {
            disk.Release.Set();
            await provider.WriterCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        AssertBalanced();
        Assert.Equal(0, _status.UncertainEntries);
    }

    [Fact]
    public void Clean_shutdown_writes_everything_and_repeated_dispose_is_harmless()
    {
        var provider = CreateReal();
        var logger = provider.CreateLogger(Category);
        for (var i = 0; i < 500; i++)
        {
            logger.LogInformation("clean {Index}", i);
        }

        provider.Dispose();
        provider.Dispose();
        provider.Dispose();

        Assert.Equal(FileLogHealth.Healthy, _status.Health);
        Assert.False(_status.ShutdownTimedOut);
        Assert.Equal(500, _status.AcceptedEntries);
        Assert.Equal(500, _status.WrittenEntries);
        Assert.Equal(0, _status.DroppedEntries);
        Assert.Equal(0, _status.UncertainEntries);
        Assert.Equal(500, ReadLines().Count);
        Assert.True(provider.WriterCompletion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Logging_from_several_threads_while_shutting_down_never_throws_and_always_balances()
    {
        const int threads = 4;
        var provider = CreateReal(o => o.QueueCapacity = 4096);
        var logger = provider.CreateLogger(Category);
        long attempts = 0;
        var stop = 0;
        using var warmedUp = new CountdownEvent(threads);

        var producers = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (var n = 0; Volatile.Read(ref stop) == 0; n++)
            {
                logger.LogInformation("concurrent {Thread}-{Index}", t, n);
                Interlocked.Increment(ref attempts);
                if (n == 200)
                {
                    warmedUp.Signal();
                }
            }
        })).ToArray();

        Assert.True(warmedUp.Wait(TimeSpan.FromSeconds(10)));
        provider.Dispose();
        // Keep producing until logging has demonstrably been refused after shutdown.
        Assert.True(SpinWait.SpinUntil(() => _status.RejectedAfterShutdown > 0, TimeSpan.FromSeconds(10)));
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(producers);
        await provider.WriterCompletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            Interlocked.Read(ref attempts),
            _status.AcceptedEntries + _status.DroppedQueueFull + _status.RejectedAfterShutdown);
        AssertBalanced();
        Assert.Equal(0, _status.UncertainEntries);
        Assert.Equal(_status.WrittenEntries, ReadLines().Count(l => l.Contains(": concurrent ")));
    }

    // --- P1-B: retention ----------------------------------------------------

    [Fact]
    public void Retention_failure_is_reported_while_logging_continues_and_clears_on_recovery()
    {
        var old = SeedFile("client-20260101-0001.log");
        using var provider = CreateReal(o => o.RetainedFileCount = 1);
        var logger = provider.CreateLogger(Category);

        using (LockAgainstDeletion(old))
        {
            logger.LogInformation("first");
            WaitUntil(() => _status.WrittenEntries == 1);

            Assert.Equal(FileLogHealth.RetentionFailing, _status.Health);
            Assert.True(_status.IsRetentionFailing);
            Assert.False(_status.IsFailing);
            Assert.Equal("IOException", _status.LastRetentionFailureType);
            Assert.Equal(1, _status.FilesOverRetentionLimit);
            Assert.Contains("old log files cannot be deleted (IOException)", _status.Describe());
            Assert.NotEqual("OK", _status.Describe());
            Assert.True(File.Exists(old));
        }

        // The failure was transient: the next write retries the clean-up.
        logger.LogInformation("second");
        WaitUntil(() => _status.WrittenEntries == 2);

        Assert.Equal(FileLogHealth.Healthy, _status.Health);
        Assert.Equal(0, _status.FilesOverRetentionLimit);
        Assert.Equal("OK", _status.Describe());
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void Logging_stops_at_the_hard_file_limit_and_resumes_when_files_can_be_deleted()
    {
        var first = SeedFile("client-20260101-0001.log");
        var second = SeedFile("client-20260101-0002.log");
        var today = Path.Combine(_directory, "client-20260102-0001.log");
        var provider = CreateReal(o => o.RetainedFileCount = 1);
        var logger = provider.CreateLogger(Category);

        using (LockAgainstDeletion(first))
        using (LockAgainstDeletion(second))
        {
            // Two undeletable files already equal the hard limit (2 x RetainedFileCount).
            logger.LogInformation("refused");
            WaitUntil(() => _status.EntriesLostToWriteFailures == 1);

            Assert.Equal(FileLogHealth.WriteFailing, _status.Health);
            Assert.Equal("LogStorageLimit", _status.LastFailureType);
            Assert.True(_status.IsRetentionFailing);
            Assert.Contains("Not writing to the log file (LogStorageLimit)", _status.Describe());
            Assert.Contains("old log files cannot be deleted", _status.Describe());
            Assert.False(File.Exists(today));
            Assert.Equal(2, Directory.GetFiles(_directory).Length);
        }

        logger.LogInformation("resumed");
        provider.Dispose();

        Assert.Equal(FileLogHealth.Healthy, _status.Health);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        var lines = File.ReadAllLines(today);
        Assert.Equal(2, lines.Length);
        Assert.Contains("1 log entries were lost", lines[0]);
        Assert.EndsWith(": resumed", lines[1]);
    }

    [Fact]
    public void Retention_only_touches_files_this_logger_owns()
    {
        string[] unrelated =
        [
            SeedFile("notes.txt"),
            SeedFile("client-custom.log"),
            SeedFile("client-20260101.log"),
            SeedFile("client-20260101-0001.log.bak"),
            SeedFile("client-2026010-0001.log"),
            SeedFile("other-20260101-0001.log"),
        ];
        var owned = SeedFile("client-20260101-0001.log");

        using (var provider = CreateReal(o => { o.RetainedFileCount = 1; o.MaxFileSizeBytes = 1024; }))
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 60; i++)
            {
                logger.LogInformation("rolling {Index:000}", i);
            }
        }

        Assert.All(unrelated, path => Assert.True(File.Exists(path), path));
        Assert.False(File.Exists(owned));
        Assert.Single(Directory.GetFiles(_directory, "client-20260102-*.log"));
        Assert.Equal(FileLogHealth.Healthy, _status.Health);
    }

    // --- P2-A: oversized entries -------------------------------------------

    [Fact]
    public void Entry_that_exactly_fills_the_file_is_written_whole()
    {
        var message = new string('a', MessageBudget(1024));

        var bytes = LogOneAndReadBytes(message, maxFileSizeBytes: 1024);

        Assert.Equal(1024, bytes.Length);
        Assert.Equal(Prefix + message + Environment.NewLine, StrictUtf8.GetString(bytes));
        Assert.Equal(0, _status.TruncatedEntries);
    }

    [Fact]
    public void Entry_one_byte_too_long_is_truncated_with_a_marker()
    {
        var message = new string('a', MessageBudget(1024) + 1);

        var bytes = LogOneAndReadBytes(message, maxFileSizeBytes: 1024);

        Assert.True(bytes.Length <= 1024);
        Assert.EndsWith(FileLoggerProvider.TruncationMarker + Environment.NewLine, StrictUtf8.GetString(bytes));
        Assert.Equal(1, _status.TruncatedEntries);
        Assert.Equal(1, _status.WrittenEntries);
    }

    [Fact]
    public void Multibyte_entry_that_exactly_fills_the_file_is_written_whole()
    {
        // "好" is three bytes in UTF-8 but one char: a character count would get this wrong.
        var message = new string('a', MessageBudget(1024) - 3) + "好";

        var bytes = LogOneAndReadBytes(message, maxFileSizeBytes: 1024);

        Assert.Equal(1024, bytes.Length);
        Assert.EndsWith("好" + Environment.NewLine, StrictUtf8.GetString(bytes));
        Assert.Equal(0, _status.TruncatedEntries);
    }

    [Theory]
    [InlineData("好")]   // 3-byte character
    [InlineData("é")]    // 2-byte character
    [InlineData("😀")]   // 4-byte character, a surrogate pair in UTF-16
    public void Multibyte_entry_over_the_limit_is_cut_between_characters(string character)
    {
        var message = string.Concat(Enumerable.Repeat(character, 2000));

        var bytes = LogOneAndReadBytes(message, maxFileSizeBytes: 1024);

        Assert.True(bytes.Length <= 1024);
        // Strict decoding throws on a split sequence; U+FFFD would mean a split surrogate pair.
        var text = StrictUtf8.GetString(bytes);
        Assert.DoesNotContain('�', text);
        Assert.StartsWith(Prefix + character, text);
        Assert.EndsWith(character + FileLoggerProvider.TruncationMarker + Environment.NewLine, text);
        Assert.Equal(1, _status.TruncatedEntries);
    }

    [Fact]
    public void Truncation_keeps_the_exception_type()
    {
        using (var provider = CreateReal(o => o.MaxFileSizeBytes = 1024))
        {
            provider.CreateLogger(Category).LogError(
                new InvalidOperationException("SYNTHETIC_EXC_TEXT"), "{Text}", new string('x', 5000));
        }

        var line = Assert.Single(ReadLines());
        Assert.EndsWith(FileLoggerProvider.TruncationMarker + " | InvalidOperationException", line);
        Assert.True(Encoding.UTF8.GetByteCount(line) + NewLineBytes <= 1024);
        Assert.DoesNotContain("SYNTHETIC_EXC_TEXT", line);
    }

    [Fact]
    public void Oversized_component_name_cannot_push_an_entry_past_the_limit()
    {
        using (var provider = CreateReal(o => o.MaxFileSizeBytes = 1024))
        {
            provider.CreateLogger(new string('C', 3000)).LogInformation("message");
        }

        var line = Assert.Single(ReadLines());
        Assert.True(Encoding.UTF8.GetByteCount(line) + NewLineBytes <= 1024);
        Assert.EndsWith(FileLoggerProvider.TruncationMarker, line);
    }

    [Fact]
    public void With_default_limits_an_entry_is_capped_at_the_entry_size()
    {
        using (var provider = CreateReal())
        {
            provider.CreateLogger(Category).LogInformation("{Text}", new string('好', 20000));
        }

        var line = Assert.Single(ReadLines());
        var size = Encoding.UTF8.GetByteCount(line) + NewLineBytes;
        Assert.InRange(size, FileLoggerOptions.MaxEntryBytes - 3, FileLoggerOptions.MaxEntryBytes);
    }

    [Fact]
    public void Oversized_entries_roll_like_any_other_and_no_file_exceeds_the_limit()
    {
        using (var provider = CreateReal(o => { o.MaxFileSizeBytes = 1024; o.RetainedFileCount = 100; }))
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 20; i++)
            {
                logger.LogInformation("{Index:00} {Text}", i, new string('z', 4000));
            }
        }

        var files = Directory.GetFiles(_directory, "client-*.log");
        Assert.Equal(20, files.Length);
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, 1024));
        Assert.Equal(20, _status.TruncatedEntries);
        Assert.Equal(20, _status.WrittenEntries);
    }

    [Theory]
    [InlineData("abc", 3, "abc")]
    [InlineData("", 0, "")]
    [InlineData("好好好好好好好好好好", 30, "好好好好好好好好好好")]
    [InlineData("好好好好好好好好好好", 29, "好好好好好...[truncated]")]
    [InlineData("好好好好好好好好好好", 20, "好好...[truncated]")]
    [InlineData("😀😀😀😀😀😀", 20, "😀...[truncated]")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaa", 14, "...[truncated]")]
    public void TruncateUtf8_never_exceeds_the_byte_limit_or_splits_a_character(string text, int maxBytes, string expected)
    {
        var result = FileLoggerProvider.TruncateUtf8(text, maxBytes, out var truncated);

        Assert.Equal(expected, result);
        Assert.Equal(expected != text, truncated);
        Assert.True(Encoding.UTF8.GetByteCount(result) <= maxBytes);
    }

    // --- helpers ------------------------------------------------------------

    /// <summary>Every accepted entry is in exactly one final (or uncertain) state.</summary>
    private void AssertBalanced() =>
        Assert.Equal(
            _status.AcceptedEntries,
            _status.WrittenEntries + _status.EntriesLostToWriteFailures
                + _status.DroppedAtShutdown + _status.UncertainEntries);

    private FileLoggerOptions Options(Action<FileLoggerOptions>? configure)
    {
        var options = new FileLoggerOptions { Directory = _directory };
        configure?.Invoke(options);
        return options;
    }

    private FileLoggerProvider CreateReal(Action<FileLoggerOptions>? configure = null) =>
        new(Options(configure), _status, _clock, FileLoggerProvider.OpenAppend);

    private FileLoggerProvider CreateGated(
        GatedDisk disk, Action<FileLoggerOptions> configure, bool startBlocked = false)
    {
        if (!startBlocked)
        {
            disk.OpenRelease.Set();
        }

        return new FileLoggerProvider(Options(configure), _status, _clock, disk.Open);
    }

    private string SeedFile(string name)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, "seeded by the test" + Environment.NewLine);
        return path;
    }

    /// <summary>An open handle without delete sharing makes File.Delete fail, as a viewer would.</summary>
    private static FileStream LockAgainstDeletion(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private int MessageBudget(int maxFileSizeBytes) =>
        maxFileSizeBytes - NewLineBytes - Encoding.UTF8.GetByteCount(Prefix);

    private byte[] LogOneAndReadBytes(string message, long maxFileSizeBytes)
    {
        using (var provider = CreateReal(o => o.MaxFileSizeBytes = maxFileSizeBytes))
        {
            provider.CreateLogger(Category).LogInformation("{Message}", message);
        }

        return File.ReadAllBytes(Assert.Single(Directory.GetFiles(_directory, "client-*.log")));
    }

    private List<string> ReadLines()
    {
        var files = Directory.Exists(_directory) ? Directory.GetFiles(_directory, "client-2026*-*.log") : [];
        Array.Sort(files, StringComparer.Ordinal);
        return files.SelectMany(File.ReadAllLines).ToList();
    }

    private static void WaitUntil(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "condition was not reached in time");

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// A disk whose file open and first write block until the test releases them, so a
    /// "stuck operating-system call" can be staged exactly and without timing.
    /// </summary>
    private sealed class GatedDisk : IDisposable
    {
        private int _opens;
        private int _writes;

        public ManualResetEventSlim OpenRelease { get; } = new();

        public ManualResetEventSlim WriteEntered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public bool FailWhenReleased { get; init; }

        public int Opens => Volatile.Read(ref _opens);

        public int Writes => Volatile.Read(ref _writes);

        public Stream Open(string path)
        {
            OpenRelease.Wait();
            Interlocked.Increment(ref _opens);
            return new GatedStream(this, FileLoggerProvider.OpenAppend(path));
        }

        public void Dispose()
        {
            OpenRelease.Dispose();
            WriteEntered.Dispose();
            Release.Dispose();
        }

        private void BeforeWrite()
        {
            if (Interlocked.Increment(ref _writes) != 1)
            {
                return;
            }

            WriteEntered.Set();
            Release.Wait();
            if (FailWhenReleased)
            {
                throw new IOException("synthetic write failure");
            }
        }

        private sealed class GatedStream(GatedDisk disk, Stream inner) : Stream
        {
            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => inner.Length;

            public override long Position
            {
                get => inner.Position;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                disk.BeforeWrite();
                inner.Write(buffer, offset, count);
            }

            public override void Flush() => inner.Flush();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
