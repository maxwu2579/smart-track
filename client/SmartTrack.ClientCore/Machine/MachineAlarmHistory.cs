using System.Text;
using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>One alarm as Smart Track saw it: on from <see cref="Start"/> to <see cref="End"/> (null: still on).</summary>
public sealed record MachineAlarmEntry(string Address, string Name, DateTimeOffset Start, DateTimeOffset? End);

/// <summary>
/// The Machine page's alarm history, like the HMI's: each alarm of the profile in use with the time it came on and went
/// off, as seen by the readings (<see cref="MachineAlarmWatch"/> reads every few seconds while Smart Track runs, also
/// when the page is not shown). Kept in the client state folder as machine-alarm-history.json, the newest
/// <see cref="MaxEntries"/>. Simulated readings are not recorded. An alarm still on when Smart Track stops is closed at
/// the first reading afterwards that no longer shows it.
/// </summary>
public sealed class MachineAlarmHistory(string directory, int keep = MachineAlarmHistory.MaxEntries)
{
    public const string FileName = "machine-alarm-history.json";
    public const int MaxEntries = 2000;

    private sealed record Stored(int Format, List<MachineAlarmEntry> Entries);

    private readonly object _gate = new();
    private List<MachineAlarmEntry>? _entries;

    public string FilePath { get; } = Path.Combine(directory, FileName);

    /// <summary>An alarm came on or went off (raised on the reading's thread).</summary>
    public event EventHandler? Changed;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<MachineAlarmEntry> Entries()
    {
        lock (_gate)
        {
            return Load().AsEnumerable().Reverse().ToList();
        }
    }

    /// <summary>Records the alarms of <paramref name="reading"/> that came on or went off since the last one.</summary>
    public void Observe(MachineReading reading, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(reading);
        var on = reading.Values.Where(value => value.Item.Kind == MachineItemKind.Alarm && value.On == true)
            .Select(value => (value.Item.Address, value.Item.Name)).Distinct().ToList();
        // Alarms of this profile that the reading shows off; alarms of another profile are closed too.
        bool changed = false;
        lock (_gate)
        {
            var entries = Load();
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].End is null && !on.Contains((entries[i].Address, entries[i].Name)))
                {
                    entries[i] = entries[i] with { End = now };
                    changed = true;
                }
            }

            foreach (var (address, name) in on)
            {
                if (!entries.Any(entry => entry.End is null && entry.Address == address && entry.Name == name))
                {
                    entries.Add(new MachineAlarmEntry(address, name, now, null));
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }

            if (entries.Count > keep)
            {
                entries.RemoveRange(0, entries.Count - keep);
            }

            Save(entries);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The history as CSV (UTF-8, opens in Excel), oldest first, times in site time.</summary>
    public static string Csv(IEnumerable<MachineAlarmEntry> entries)
    {
        static string Cell(string text) => text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : text;
        var csv = new StringBuilder();
        csv.AppendLine($"Alarm,Address,On ({History.SiteTime.Label}),Off ({History.SiteTime.Label}),Duration");
        foreach (var entry in entries.OrderBy(entry => entry.Start))
        {
            csv.Append(Cell(SafeText(entry.Name))).Append(',').Append(Cell(entry.Address)).Append(',')
                .Append(History.SiteTime.Text(entry.Start, "yyyy-MM-dd HH:mm:ss")).Append(',')
                .Append(entry.End is { } end ? History.SiteTime.Text(end, "yyyy-MM-dd HH:mm:ss") : "still on").Append(',')
                .Append(entry.End is { } stop ? Duration(stop - entry.Start) : "").AppendLine();
        }

        return csv.ToString();
    }

    /// <summary>"45 s", "12 min 5 s", "3 h 20 min".</summary>
    public static string Duration(TimeSpan span) =>
        span < TimeSpan.Zero ? "0 s"
        : span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds} s"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s"
        : $"{(int)span.TotalHours} h {span.Minutes} min";

    // A name starting with = + - @ would be a formula in Excel.
    private static string SafeText(string text) => text.Length > 0 && "=+-@".Contains(text[0], StringComparison.Ordinal) ? "'" + text : text;

    private List<MachineAlarmEntry> Load()
    {
        if (_entries is not null)
        {
            return _entries;
        }

        try
        {
            if (JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) is { Format: 1, Entries: not null } stored)
            {
                return _entries = stored.Entries.Where(entry => entry is { Address: not null, Name: not null }).TakeLast(keep).ToList();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }

        return _entries = [];
    }

    // Kept in memory when the file cannot be written; tried again at the next change.
    private void Save(List<MachineAlarmEntry> entries)
    {
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(1, entries)));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

/// <summary>
/// Feeds <see cref="MachineAlarmHistory"/>: every reading of the Machine page, and while the page does not read (it
/// reads only while shown), a reading of the alarms alone every <see cref="Interval"/>. Nothing is recorded from simulated
/// data, and nothing is read for the history then.
/// </summary>
public sealed class MachineAlarmWatch : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly MachineMonitor _monitor;
    private readonly MachineAlarmHistory _history;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private long _lastTicks;
    private Task? _loop;

    public MachineAlarmWatch(MachineMonitor monitor, MachineAlarmHistory history, TimeProvider time)
    {
        _monitor = monitor;
        _history = history;
        _time = time;
        monitor.Read += Observe;
    }

    public MachineAlarmHistory History => _history;

    /// <summary>Starts the reading of the alarms in the background (once).</summary>
    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    private void Observe(object? sender, MachineReadEventArgs e)
    {
        Interlocked.Exchange(ref _lastTicks, _time.GetUtcNow().UtcTicks);
        if (!e.Simulated)
        {
            _history.Observe(e.Reading, _time.GetUtcNow());
        }
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, _time, stop).ConfigureAwait(false);
                var since = _time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastTicks);
                if (!_monitor.IsSimulated && since >= Interval.Ticks)
                {
                    await _monitor.ReadAlarmsAsync(stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (MachineReadException)
            {
                // Not connected: the alarms stay as last seen, and the next try is in a moment.
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    public void Dispose()
    {
        _monitor.Read -= Observe;
        _stop.Cancel();
        _stop.Dispose();
    }
}
