using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Logging;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Exercises the real provider against a throw-away temp directory. Only the tests
/// that need a stalled or failing disk replace the file-open call.
/// </summary>
public sealed partial class FileLoggerProviderTests : IDisposable
{
    private const string Category = "Synthetic.Component";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "SmartTrackV2.Tests", Guid.NewGuid().ToString("N"));

    private readonly FileLogStatus _status = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // --- basic behaviour ----------------------------------------------------

    [Fact]
    public void Entry_has_timestamp_level_and_component()
    {
        using (var provider = Create())
        {
            provider.CreateLogger(Category).LogWarning("Synthetic message {Number}", 7);
        }

        var line = Assert.Single(ReadAllLines());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[Warning\] Synthetic\.Component: Synthetic message 7$", line);
    }

    [Fact]
    public void Multi_line_message_is_written_as_one_line()
    {
        using (var provider = Create())
        {
            provider.CreateLogger(Category).LogInformation("first\r\nsecond\nthird");
        }

        Assert.EndsWith("first second third", Assert.Single(ReadAllLines()));
    }

    // --- concurrency --------------------------------------------------------

    [Fact]
    public void Concurrent_writers_lose_nothing_and_never_interleave_lines()
    {
        const int threads = 8, perThread = 500;
        using (var provider = Create(o => o.QueueCapacity = threads * perThread))
        {
            var logger = provider.CreateLogger(Category);
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    logger.LogInformation("entry {Thread}-{Index}", t, i);
                }
            });
        }

        var lines = ReadAllLines();
        Assert.Equal(threads * perThread, lines.Count);
        Assert.All(lines, line => Assert.Matches(EntryLine(), line));
        Assert.Equal(threads * perThread, lines.Select(l => l[l.LastIndexOf(' ')..]).Distinct().Count());
        Assert.Equal(0, _status.DroppedEntries);
        Assert.False(_status.IsFailing);
    }

    // --- rolling and retention ---------------------------------------------

    [Fact]
    public void File_rolls_before_exceeding_the_size_limit()
    {
        using (var provider = Create(o => { o.MaxFileSizeBytes = 1024; o.RetainedFileCount = 100; }))
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 100; i++)
            {
                logger.LogInformation("rolling entry {Index:000}", i);
            }
        }

        var files = LogFiles();
        Assert.True(files.Length > 1);
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, 1024));
        // Read back in file-name order: nothing lost, nothing reordered.
        var indexes = ReadAllLines().Select(l => int.Parse(l[^3..])).ToArray();
        Assert.Equal(Enumerable.Range(0, 100), indexes);
    }

    [Fact]
    public void Old_files_are_deleted_so_disk_use_stays_bounded()
    {
        using (var provider = Create(o => { o.MaxFileSizeBytes = 1024; o.RetainedFileCount = 3; }))
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 300; i++)
            {
                logger.LogInformation("retention entry {Index:000}", i);
            }
        }

        var files = LogFiles();
        Assert.Equal(3, files.Length);
        Assert.True(files.Sum(f => new FileInfo(f).Length) <= 3 * 1024);
        var lines = ReadAllLines();
        Assert.EndsWith("retention entry 299", lines[^1]);
        Assert.DoesNotContain(lines, l => l.EndsWith("retention entry 000"));
    }

    [Fact]
    public void Each_day_gets_its_own_file_and_a_restart_continues_the_latest_one()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 1, 1, 23, 0, 0, TimeSpan.Zero));
        LogOnce(clock, "day one");
        LogOnce(clock, "day one again");
        clock.Now = clock.Now.AddHours(2);
        LogOnce(clock, "day two");

        var files = LogFiles();
        Assert.Equal(
            ["client-20260101-0001.log", "client-20260102-0001.log"],
            files.Select(f => Path.GetFileName(f)!).ToArray());
        Assert.Equal(2, File.ReadAllLines(files[0]).Length);

        void LogOnce(TimeProvider time, string message)
        {
            using var provider = new FileLoggerProvider(Options(), _status, time, OpenReal);
            provider.CreateLogger(Category).LogInformation("{Message}", message);
        }
    }

    // --- queue limit --------------------------------------------------------

    [Fact]
    public void Full_queue_drops_new_entries_without_blocking_and_reports_the_loss()
    {
        using var writerStalled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Stream StallingOpen(string path)
        {
            writerStalled.Set();
            release.Wait();
            return OpenReal(path);
        }

        var provider = new FileLoggerProvider(Options(o => o.QueueCapacity = 4), _status, TimeProvider.System, StallingOpen);
        try
        {
            var logger = provider.CreateLogger(Category);
            logger.LogInformation("in flight");
            Assert.True(writerStalled.Wait(TimeSpan.FromSeconds(10)));

            // The disk is now "slow". Ten more entries: four fit in the queue, six do not.
            var stopwatch = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++)
            {
                logger.LogInformation("burst {Index}", i);
            }

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), "logging must not wait for the disk");
            Assert.Equal(6, _status.DroppedEntries);
        }
        finally
        {
            release.Set();
            provider.Dispose();
        }

        var lines = ReadAllLines();
        Assert.Equal(1 + 4, lines.Count(l => l.Contains("in flight") || l.Contains("burst")));
        Assert.Contains(lines, l => l.Contains("[Warning]") && l.Contains("6 log entries were lost"));
        Assert.Contains("6 entries were lost earlier", _status.Describe());
    }

    // --- write failure ------------------------------------------------------

    [Fact]
    public void Write_failure_is_observable_does_not_throw_and_recovers()
    {
        var failing = true;
        Stream FlakyOpen(string path) => Volatile.Read(ref failing)
            ? throw new IOException("synthetic failure at C:\\secret\\path with password=SYNTHETIC_IO_SECRET")
            : OpenReal(path);

        using (var provider = new FileLoggerProvider(Options(), _status, TimeProvider.System, FlakyOpen))
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 3; i++)
            {
                logger.LogInformation("lost {Index}", i);
            }

            WaitUntil(() => _status.EntriesLostToWriteFailures == 3);
            Assert.True(_status.IsFailing);
            Assert.Equal("IOException", _status.LastFailureType);
            Assert.Contains("IOException", _status.Describe());
            Assert.Contains("3 entries lost", _status.Describe());
            Assert.DoesNotContain("SYNTHETIC_IO_SECRET", _status.Describe());

            Volatile.Write(ref failing, false);
            logger.LogInformation("after recovery");
        }

        Assert.False(_status.IsFailing);
        var lines = ReadAllLines();
        Assert.Equal(2, lines.Count);
        Assert.Contains("3 log entries were lost", lines[0]);
        Assert.EndsWith("after recovery", lines[1]);
        Assert.DoesNotContain(lines, l => l.Contains("SYNTHETIC_IO_SECRET"));
    }

    [Fact]
    public void Locked_log_file_is_reported_as_a_failure()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, $"client-{DateTime.UtcNow:yyyyMMdd}-0001.log");
        using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var provider = Create())
        {
            provider.CreateLogger(Category).LogInformation("cannot be written");
            WaitUntil(() => _status.IsFailing);
        }

        Assert.Equal(1, _status.EntriesLostToWriteFailures);
    }

    // --- shutdown -----------------------------------------------------------

    [Fact]
    public void Dispose_flushes_everything_that_was_queued()
    {
        using (var provider = Create())
        {
            var logger = provider.CreateLogger(Category);
            for (var i = 0; i < 1000; i++)
            {
                logger.LogInformation("flush {Index}", i);
            }
        }

        Assert.Equal(1000, ReadAllLines().Count);
    }

    [Fact]
    public async Task Dispose_gives_up_after_the_configured_wait_when_the_disk_is_stalled()
    {
        using var writerStalled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Stream StallingOpen(string path)
        {
            writerStalled.Set();
            release.Wait();
            return OpenReal(path);
        }

        var provider = new FileLoggerProvider(
            Options(o => o.ShutdownFlushMilliseconds = 200), _status, TimeProvider.System, StallingOpen);
        try
        {
            var logger = provider.CreateLogger(Category);
            logger.LogInformation("in flight");
            Assert.True(writerStalled.Wait(TimeSpan.FromSeconds(10)));
            logger.LogInformation("still queued");

            var stopwatch = Stopwatch.StartNew();
            provider.Dispose();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
            Assert.True(_status.ShutdownTimedOut);
            // M0.2: "in flight" is blocked opening its file, so its outcome is not yet
            // known; only the entry still in the queue is definitely dropped. (M0.1
            // reported 1 dropped here but then wrote both entries once the disk recovered.)
            Assert.Equal(1, _status.UncertainEntries);
            Assert.Equal(1, _status.DroppedAtShutdown);

            // Logging after shutdown is counted, never thrown.
            logger.LogInformation("after dispose");
            Assert.Equal(1, _status.RejectedAfterShutdown);
            Assert.Equal(2, _status.DroppedEntries);
            provider.Dispose();
        }
        finally
        {
            // Let the abandoned writer finish before the temp directory is removed.
            release.Set();
            await provider.WriterCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // The file opened after shutdown had given up, so the write was never started.
        Assert.Equal(0, _status.UncertainEntries);
        Assert.Equal(0, _status.WrittenEntries);
        Assert.Equal(2, _status.DroppedAtShutdown);
        Assert.Empty(ReadAllLines());
    }

    // --- sensitive data -----------------------------------------------------

    [Fact]
    public void Sensitive_values_and_exception_messages_do_not_reach_the_file()
    {
        using (var provider = Create())
        {
            var logger = provider.CreateLogger(Category);
            logger.LogInformation("Login for {User} with {Password}", "synthetic-user", "SYNTHETIC_PW_1");
            logger.LogError(new InvalidOperationException("SYNTHETIC_EXC_2"), "Operation failed");
            logger.LogWarning("Request had Authorization: Bearer SYNTHETIC_TOKEN_3");
            logger.LogWarning("Could not open Server=db.invalid;User=synthetic;Password=SYNTHETIC_PW_4;");
            logger.LogWarning("Refreshing with {AccessToken}", "SYNTHETIC_TOKEN_5");
        }

        var text = string.Join('\n', ReadAllLines());
        Assert.DoesNotContain("SYNTHETIC_PW_1", text);
        Assert.DoesNotContain("SYNTHETIC_EXC_2", text);
        Assert.DoesNotContain("SYNTHETIC_TOKEN_3", text);
        Assert.DoesNotContain("SYNTHETIC_PW_4", text);
        Assert.DoesNotContain("SYNTHETIC_TOKEN_5", text);
        // What is useful for diagnosis is still there.
        Assert.Contains("Login for synthetic-user with [REDACTED]", text);
        Assert.Contains("Operation failed | InvalidOperationException", text);
        Assert.Contains("Server=db.invalid", text);
    }

    [Theory]
    [InlineData("password=SYNTHETIC", "password=[REDACTED]")]
    [InlineData("Password: \"SYNTHETIC VALUE\" next", "Password: [REDACTED] next")]
    [InlineData("db_pwd=SYNTHETIC;timeout=5", "db_pwd=[REDACTED];timeout=5")]
    [InlineData("api-key = SYNTHETIC", "api-key = [REDACTED]")]
    [InlineData("client_secret=SYNTHETIC&x=1", "client_secret=[REDACTED]")]
    [InlineData("Authorization: Basic SYNTHETIC", "Authorization: [REDACTED]")]
    [InlineData("sent Bearer SYNTHETIC.abc-123", "sent Bearer [REDACTED]")]
    [InlineData("ConnectionString=SYNTHETIC", "ConnectionString=[REDACTED]")]
    public void Labelled_secrets_are_masked(string input, string expected)
    {
        Assert.Equal(expected, LogRedactor.Redact(input, null));
    }

    [Theory]
    [InlineData("Backend health check OK. CorrelationId=8ca9744b-c98a-4455-b19c-f8db1b8d4b91")]
    [InlineData("Client starting. Environment=Development")]
    [InlineData("Backend health check returned HTTP 503.")]
    public void Ordinary_messages_are_left_alone(string input)
    {
        Assert.Equal(input, LogRedactor.Redact(input, null));
    }

    // --- options and status -------------------------------------------------

    [Fact]
    public void Default_options_are_valid_and_bounded()
    {
        var options = new FileLoggerOptions { Directory = _directory };

        Assert.Empty(options.Validate());
        Assert.True(options.MaxFileSizeBytes * options.RetainedFileCount <= 100L * 1024 * 1024);
    }

    [Theory]
    [InlineData(0, 10, 2048, 2000)]
    [InlineData(long.MaxValue, 10, 2048, 2000)]
    [InlineData(5_000_000, 0, 2048, 2000)]
    [InlineData(5_000_000, 101, 2048, 2000)]
    [InlineData(5_000_000, 10, 0, 2000)]
    [InlineData(5_000_000, 10, 2048, -1)]
    public void Unbounded_or_nonsensical_limits_are_rejected(long maxBytes, int files, int queue, int flushMs)
    {
        var options = new FileLoggerOptions
        {
            Directory = _directory,
            MaxFileSizeBytes = maxBytes,
            RetainedFileCount = files,
            QueueCapacity = queue,
            ShutdownFlushMilliseconds = flushMs,
        };

        Assert.NotEmpty(options.Validate());
        Assert.Throws<ArgumentException>(() => new FileLoggerProvider(options, _status));
    }

    [Fact]
    public void Healthy_status_reads_OK()
    {
        Assert.Equal("OK", new FileLogStatus().Describe());
    }

    // --- helpers ------------------------------------------------------------

    private FileLoggerOptions Options(Action<FileLoggerOptions>? configure = null)
    {
        var options = new FileLoggerOptions { Directory = _directory };
        configure?.Invoke(options);
        return options;
    }

    private FileLoggerProvider Create(Action<FileLoggerOptions>? configure = null) =>
        new(Options(configure), _status);

    private static Stream OpenReal(string path) => FileLoggerProvider.OpenAppend(path);

    private string[] LogFiles()
    {
        var files = Directory.Exists(_directory) ? Directory.GetFiles(_directory, "client-*.log") : [];
        Array.Sort(files, StringComparer.Ordinal);
        return files;
    }

    private List<string> ReadAllLines() => LogFiles().SelectMany(File.ReadAllLines).ToList();

    private static void WaitUntil(Func<bool> condition)
    {
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "condition was not reached in time");
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[Information\] Synthetic\.Component: entry \d+-\d+$")]
    private static partial Regex EntryLine();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
