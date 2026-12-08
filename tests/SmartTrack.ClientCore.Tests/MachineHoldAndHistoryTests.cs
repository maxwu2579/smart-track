using SmartTrack.ClientCore.Machine;
using Xunit;

namespace SmartTrack.ClientCore.Tests;

/// <summary>Jogs (held buttons) and the alarm history of the Machine page.</summary>
public sealed class MachineHoldAndHistoryTests : IDisposable
{
    private sealed class Reader(bool simulated = false) : IMachineWordReader
    {
        private readonly Dictionary<string, short> _words = new(StringComparer.Ordinal);

        public List<string> Writes { get; } = [];

        // Writes of 0 that fail before one gets through (a lost connection for a moment).
        public int FailingReleases { get; set; }

        public int Reads { get; private set; }

        public string Source => "test";

        public bool IsSimulated => simulated;

        public void Set(string device, short value) => _words[device] = value;

        public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<string, short>>(devices.ToDictionary(device => device, device => _words.GetValueOrDefault(device)));
        }

        public Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken)
        {
            if (values.Any(value => value.Value == 0) && FailingReleases > 0)
            {
                FailingReleases--;
                throw new MachineReadException("No answer from the PLC.");
            }

            foreach (var (device, value) in values)
            {
                Writes.Add($"{device}={value}");
                _words[device] = value;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"machine-history-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static readonly MachineItem Jog = new() { Name = "JOG UP", Kind = MachineItemKind.Hold, Address = "M61" };

    private static MachineMonitor Monitor(Reader reader, bool control = true) =>
        new(reader, TimeProvider.System, new MachineOptions { ControlEnabled = control }, new MachineProfile { Name = "t", Items = [Jog] });

    [Fact]
    public void A_hold_needs_an_M_bit_and_is_operated()
    {
        Assert.Empty(MachineProfile.ItemProblems(Jog));
        Assert.NotEmpty(MachineProfile.ItemProblems(Jog with { Address = "D10" }));
        Assert.True(Jog.Writes);
        Assert.True(Jog.IsBit);
        Assert.Equal(0, MachinePageEdit.Place(MachineItemKind.Hold));
    }

    [Fact]
    public async Task A_hold_writes_1_then_0_once_and_blocks_other_operations_meanwhile()
    {
        var reader = new Reader();
        using var monitor = Monitor(reader);
        var (hold, started) = await monitor.HoldAsync(Jog, CancellationToken.None);
        Assert.True(started.Ok);
        Assert.NotNull(hold);
        Assert.Equal(["M61=1"], reader.Writes);

        var other = await monitor.SendAsync(MachineCommand.Press(Jog with { Kind = MachineItemKind.Button }), CancellationToken.None);
        Assert.False(other.Ok);
        var second = await monitor.HoldAsync(Jog, CancellationToken.None);
        Assert.Null(second.Hold);

        var released = await hold.ReleaseAsync();
        Assert.True(released.Ok);
        Assert.Same(hold.ReleaseAsync(), hold.ReleaseAsync());
        Assert.True((await hold.ReleaseAsync()).Ok);
        Assert.Equal(["M61=1", "M61=0"], reader.Writes);
        Assert.True((await monitor.SendAsync(MachineCommand.Press(Jog with { Kind = MachineItemKind.Button }), CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task A_release_is_tried_again_when_the_PLC_does_not_answer()
    {
        var reader = new Reader { FailingReleases = 2 };
        using var monitor = Monitor(reader);
        var (hold, _) = await monitor.HoldAsync(Jog, CancellationToken.None);
        Assert.True((await hold!.ReleaseAsync()).Ok);
        Assert.Equal(["M61=1", "M61=0"], reader.Writes);

        reader.FailingReleases = 10;
        (hold, _) = await monitor.HoldAsync(Jog, CancellationToken.None);
        var failed = await hold!.ReleaseAsync();
        Assert.False(failed.Ok);
        Assert.Contains("could NOT be released", failed.Message, StringComparison.Ordinal);
        // The gate is free again: the operator can try once more.
        reader.FailingReleases = 0;
        Assert.NotNull((await monitor.HoldAsync(Jog, CancellationToken.None)).Hold);
    }

    [Fact]
    public async Task A_hold_is_refused_when_operating_is_off_or_the_row_is_not_a_hold()
    {
        var reader = new Reader();
        using var off = Monitor(reader, control: false);
        Assert.Null((await off.HoldAsync(Jog, CancellationToken.None)).Hold);
        using var on = Monitor(reader);
        Assert.Null((await on.HoldAsync(Jog with { Kind = MachineItemKind.Button }, CancellationToken.None)).Hold);
        Assert.Empty(reader.Writes);
    }

    [Fact]
    public void The_FUKA_profile_has_the_HMI_jogs_and_Y10()
    {
        var jogs = BuiltInProfiles.Fuka.Items.Where(item => item.Kind == MachineItemKind.Hold).Select(item => item.Address).Order().ToList();
        Assert.Equal(["M60", "M61", "M62", "M63", "M64", "M65"], jogs);
        Assert.All(BuiltInProfiles.Fuka.Items.Where(item => item.Kind == MachineItemKind.Hold), item => Assert.Equal("Auto axis", MachineProfile.TabOf(item.Group)));
        Assert.Contains(BuiltInProfiles.Fuka.Items, item => item.Address == "Y10" && item.Kind == MachineItemKind.Lamp);
        Assert.Empty(BuiltInProfiles.Fuka.Problems());
    }

    [Fact]
    public void A_button_shows_its_status_bit_as_the_HMI_does()
    {
        var home = BuiltInProfiles.Fuka.Items.First(item => item.Name == "HOME" && item.Address == "M200");
        Assert.Equal("M50", home.Status);
        var profile = new MachineProfile { Name = "t", Items = [home] };
        Assert.Contains("M48", profile.Words());
        Assert.True(MachineReading.Decode(profile, new Dictionary<string, short> { ["M48"] = 1 << 2, ["M192"] = 0 }).Of(home)!.On);
        Assert.False(MachineReading.Decode(profile, new Dictionary<string, short> { ["M48"] = 0, ["M192"] = 1 << 8 }).Of(home)!.On);
        Assert.NotEmpty(MachineProfile.ItemProblems(home with { Status = "D50" }));
        Assert.NotEmpty(MachineProfile.ItemProblems(Jog with { Status = "M50" }));
        Assert.Equal(6, BuiltInProfiles.Fuka.Items.Count(item => item.Status.Length > 0 && MachineProfile.TabOf(item.Group) == "Auto axis") - 2);
    }

    private static readonly MachineItem Low = new() { Name = "Top Label Low Alarm", Kind = MachineItemKind.Alarm, Address = "D100.9" };
    private static readonly MachineItem Stop = new() { Name = "Emergency Stop", Kind = MachineItemKind.Alarm, Address = "D100.6" };
    private static readonly MachineProfile Alarms = new() { Name = "t", Items = [Low, Stop, Jog] };

    private static MachineReading Reading(bool low, bool stop) =>
        new(Alarms, [new(Low, null, low), new(Stop, null, stop)]);

    [Fact]
    public void The_history_keeps_when_each_alarm_came_on_and_went_off_across_restarts()
    {
        var start = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero);
        var history = new MachineAlarmHistory(_directory);
        var changes = 0;
        history.Changed += (_, _) => changes++;
        history.Observe(Reading(false, false), start);
        history.Observe(Reading(true, false), start.AddSeconds(2));
        history.Observe(Reading(true, true), start.AddSeconds(4));
        history.Observe(Reading(true, true), start.AddSeconds(6));
        history.Observe(Reading(false, true), start.AddSeconds(70));
        Assert.Equal(3, changes);

        // Read again from the file, as after a restart: the stop is still on, then goes off.
        var again = new MachineAlarmHistory(_directory);
        var entries = again.Entries();
        Assert.Equal(2, entries.Count);
        Assert.Equal(("D100.6", (DateTimeOffset?)null), (entries[0].Address, entries[0].End));
        Assert.Equal((start.AddSeconds(2), (DateTimeOffset?)start.AddSeconds(70)), (entries[1].Start, entries[1].End));
        again.Observe(Reading(false, false), start.AddSeconds(90));
        Assert.Equal(start.AddSeconds(90), again.Entries()[0].End);
        Assert.Contains("Top Label Low Alarm,D100.9,2026-12-08 09:00:02,2026-12-08 09:01:10,1 min 8 s", MachineAlarmHistory.Csv(again.Entries()),
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_history_keeps_the_newest_entries_only()
    {
        var history = new MachineAlarmHistory(_directory, keep: 20);
        var time = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 25; i++)
        {
            history.Observe(Reading(true, false), time = time.AddSeconds(1));
            history.Observe(Reading(false, false), time = time.AddSeconds(1));
        }

        var entries = new MachineAlarmHistory(_directory, keep: 20).Entries();
        Assert.Equal(20, entries.Count);
        Assert.Equal(time, entries[0].End);
    }

    [Fact]
    public async Task The_watch_records_real_readings_only_and_reads_the_alarms_alone()
    {
        var history = new MachineAlarmHistory(_directory);
        var reader = new Reader();
        reader.Set("D100", 1 << 9);
        using var monitorReal = new MachineMonitor(reader, TimeProvider.System, new MachineOptions(), Alarms);
        using var watchReal = new MachineAlarmWatch(monitorReal, history, TimeProvider.System);
        var reading = await monitorReal.ReadAlarmsAsync(CancellationToken.None);
        Assert.All(reading.Values, value => Assert.Equal(MachineItemKind.Alarm, value.Item.Kind));
        Assert.Equal("Top Label Low Alarm", Assert.Single(history.Entries()).Name);

        var simulated = new Reader(simulated: true);
        simulated.Set("D100", 1 << 6);
        using var monitorSimulated = new MachineMonitor(simulated, TimeProvider.System, new MachineOptions(), Alarms);
        using var watchSimulated = new MachineAlarmWatch(monitorSimulated, history, TimeProvider.System);
        await monitorSimulated.ReadAsync(CancellationToken.None);
        Assert.Single(history.Entries());
    }
}
