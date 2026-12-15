using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Production;

/// <summary>
/// The times of one bottle in trigger mode, in milliseconds on the process's monotonic clock, for measuring the line
/// (owner request 2026-12-15). No Barcode and no camera text: only numbers, the result and the dispatch status.
/// </summary>
/// <param name="ReadMs">How long the counter read that saw the bottle took (MX Component).</param>
/// <param name="CameraMs">From the trigger being sent to the camera's answer arriving; null without an answer.</param>
/// <param name="ToRejectMs">From the answer (or the NO_READ) to the Reject write finishing; null when nothing was written.</param>
/// <param name="TotalMs">From the bottle being seen in the counter to the Reject write finishing, or to the scan being done
/// when nothing was written. The Reject time window runs from the same moment.</param>
public sealed record BottleTimingRow(
    DateTimeOffset At, long Seq, ushort Counter, string Result, string Answer, double ReadMs, double? CameraMs,
    double? ToRejectMs, double TotalMs, string Dispatch)
{
    public const string Header = "time_utc,seq,counter,result,answer,read_ms,camera_ms,to_reject_ms,total_ms,dispatch";

    public string Csv() => string.Join(',',
        At.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        Seq.ToString(CultureInfo.InvariantCulture), Counter.ToString(CultureInfo.InvariantCulture), Result, Answer,
        Ms(ReadMs), Ms(CameraMs), Ms(ToRejectMs), Ms(TotalMs), Dispatch);

    private static string Ms(double? value) => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "";
}

/// <summary>
/// Collects each bottle's moments while the feed handles it and makes its <see cref="BottleTimingRow"/>. Not
/// thread-safe: the feed's one reading loop uses it.
/// </summary>
public sealed class BottleTimingBook(TimeProvider time)
{
    public const int SummaryOf = 100;

    private sealed class Bottle(BottleArrivedEvent arrived)
    {
        public BottleArrivedEvent Arrived { get; } = arrived;
        public long? Sent { get; set; }
    }

    private readonly Dictionary<long, Bottle> _bottles = [];
    private readonly Queue<BottleTimingRow> _recent = new();

    public void Arrived(BottleArrivedEvent bottle) => _bottles[bottle.Seq] = new Bottle(bottle);

    public void Sent(BottleSentEvent sent)
    {
        if (_bottles.TryGetValue(sent.Seq, out var bottle))
        {
            bottle.Sent = sent.Timestamp;
        }
    }

    /// <summary>
    /// The row of a bottle whose scan is done. <paramref name="answeredAt"/> is when the camera's answer arrived (null for
    /// a NO_READ made by Smart Track); <paramref name="handledFrom"/> is when Smart Track began handling the result (the
    /// answer's arrival, or the moment the NO_READ was made); <paramref name="answer"/> is OK, NONE or NOT_SENT. Null for
    /// an unknown bottle.
    /// </summary>
    public BottleTimingRow? Done(long seq, long? answeredAt, long handledFrom, string answer, ConsoleScanResult? result)
    {
        if (!_bottles.Remove(seq, out var bottle))
        {
            return null;
        }

        var now = time.GetTimestamp();
        var seen = bottle.Arrived.Timestamp;
        var written = result?.Outcome.Dispatch.DriverFinishedTimestamp;
        var row = new BottleTimingRow(
            time.GetUtcNow(), seq, (ushort)bottle.Arrived.Counter,
            result is null ? "NOT_PROCESSED" : Text(result.Outcome.Status), answer,
            bottle.Arrived.ReadMilliseconds,
            answeredAt is { } a && bottle.Sent is { } s ? Ms(s, a) : null,
            written is { } w ? Ms(handledFrom, w) : null,
            Ms(seen, written ?? now),
            result?.Outcome.Dispatch.Status.ToString() ?? "");
        _recent.Enqueue(row);
        while (_recent.Count > SummaryOf)
        {
            _recent.Dequeue();
        }

        return row;
    }

    /// <summary>The last bottles' total times in a few words, or "" before the first.</summary>
    public string Summary()
    {
        if (_recent.Count == 0)
        {
            return "";
        }

        var totals = _recent.Select(r => r.TotalMs).Order().ToArray();
        var median = totals[totals.Length / 2];
        return $"last {totals.Length} bottles: median {median:0} ms, slowest {totals[^1]:0} ms from counter to Reject";
    }

    public void Clear()
    {
        _bottles.Clear();
        _recent.Clear();
    }

    private double Ms(long from, long to) => time.GetElapsedTime(from, to).TotalMilliseconds;

    private static string Text(ScanStatus status) => status switch
    {
        ScanStatus.Pass => "PASS",
        ScanStatus.Red => "RED",
        ScanStatus.NoRead => "NO_READ",
        _ => status.ToString().ToUpperInvariant(),
    };
}

/// <summary>
/// Writes the rows to <c>bottle-timing-yyyyMMdd.csv</c> (UTC date) in its folder, off the scan path: a full queue drops
/// rows (counted), never waits. Keeps <see cref="RetainedFiles"/> files and stops a file at <see cref="MaxFileBytes"/>.
/// </summary>
public sealed class BottleTimingLog : IAsyncDisposable
{
    public const string Prefix = "bottle-timing-";
    public const int RetainedFiles = 14;
    public const long MaxFileBytes = 50L * 1024 * 1024;

    private readonly Channel<BottleTimingRow> _rows = Channel.CreateBounded<BottleTimingRow>(
        new BoundedChannelOptions(4096) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ILogger _logger;
    private readonly Task _writer;
    private long _dropped;

    public BottleTimingLog(string directory, ILogger logger)
    {
        Directory = directory;
        _logger = logger;
        _writer = Task.Run(WriteAsync);
    }

    public string Directory { get; }

    public long Dropped => Interlocked.Read(ref _dropped);

    public void Add(BottleTimingRow row)
    {
        if (!_rows.Writer.TryWrite(row))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    public string PathFor(DateTimeOffset at) =>
        Path.Combine(Directory, Prefix + at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv");

    private async Task WriteAsync()
    {
        var warned = false;
        await foreach (var row in _rows.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                var path = PathFor(row.At);
                var exists = File.Exists(path);
                if (exists && new FileInfo(path).Length >= MaxFileBytes)
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }

                if (!exists)
                {
                    RemoveOld();
                }

                var text = (exists ? "" : BottleTimingRow.Header + "\r\n") + row.Csv() + "\r\n";
                await File.AppendAllTextAsync(path, text, Encoding.ASCII).ConfigureAwait(false);
                warned = false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref _dropped);
                if (!warned)
                {
                    warned = true;
                    _logger.LogWarning("The bottle timing file cannot be written ({ExceptionType}); timing rows are dropped until it can.",
                        exception.GetType().Name);
                }
            }
        }
    }

    private void RemoveOld()
    {
        var old = System.IO.Directory.EnumerateFiles(Directory, Prefix + "*.csv").Order(StringComparer.Ordinal).ToList();
        foreach (var path in old.Take(Math.Max(0, old.Count - (RetainedFiles - 1))))
        {
            File.Delete(path);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _rows.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }
}
