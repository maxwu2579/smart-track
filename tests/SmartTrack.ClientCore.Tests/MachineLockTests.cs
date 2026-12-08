using SmartTrack.ClientCore.Machine;
using Xunit;

namespace SmartTrack.ClientCore.Tests;

public sealed class MachineLockTests
{
    // Made by tools/machine_lock_tool.py with a test key (seed 00 01 .. 1F), not the Owner's key.
    private static readonly byte[] TestKey = Convert.FromBase64String("A6EHv/POEL4dcN0Y50vAmWfk1jCbpQ1fHdyGZBJVMbg=");
    private const string Machine = "5D32-9052-C071-C968";
    private const string UntilJune = "STML-AFOTFECS-YBY4S2AB-AADX7JQC-EEFUC7SW-ES5C4HEZ-LS5RUKG3-2QTF6SK3-KZLCWJL6-VFENWHZZ-FQWM2OM7-"
        + "G2GGFIJV-BIVSPFEV-YYMZN2US-ERUOK36L-6OQEOCVS-2EMWJ5AF";
    private const string Forever = "STML-AFOTFECS-YBY4S2AC-AADYH7H7-74APLK27-QM3ECXF5-6KIPXLLR-3MCEUHBL-AMCPIALZ-MXU3X4SL-ICLQY2VP-"
        + "7CIOQIUA-O7D4WEH3-5HRUGBQ2-R2Q5WKLA-QJ3WYZSE-CLZCAPAM";

    private static MachineLockCode Code(string text) => MachineLock.Read(text, Machine, TestKey).Code!;

    private static Dictionary<string, short> Plc(int year, int month, int day, int d240 = 2030, int d241 = 0, int d242 = 0) => new()
    {
        ["SD8018"] = (short)year, ["SD8017"] = (short)month, ["SD8016"] = (short)day,
        ["D240"] = (short)d240, ["D241"] = (short)d241, ["D242"] = (short)d242,
    };

    private static short Day(int year, int month, int day) => (short)(new DateOnly(year, month, day).DayNumber - new DateOnly(2026, 1, 1).DayNumber);

    [Fact]
    public void The_suppliers_tool_and_Smart_Track_read_the_same_code()
    {
        var code = Code(UntilJune);
        Assert.Equal(MachineLockKind.Until, code.Kind);
        Assert.Equal(new DateOnly(2027, 6, 30), code.Until);
        Assert.Equal(new DateTime(2026, 12, 8, 6, 30, 0, DateTimeKind.Utc), code.IssuedUtc);
        Assert.Equal(UntilJune, code.Text);
        // Spaces, line breaks, lower case and missing dashes (a pasted message) are fine.
        Assert.NotNull(MachineLock.Read("  " + UntilJune.ToLowerInvariant().Replace("-", "\r\n", StringComparison.Ordinal) + " ", Machine, TestKey).Code);
        Assert.Equal(MachineLockKind.Permanent, Code(Forever).Kind);
        Assert.Equal("ED4C-6A5D-8079-23C3", MachineLock.MachineId("0B8E5A7C-1234-4ABC-9DEF-00112233AABB"));
    }

    [Fact]
    public void A_code_for_another_computer_a_wrong_character_or_another_key_is_refused()
    {
        Assert.Contains("another computer", MachineLock.Read(UntilJune, "ED4C-6A5D-8079-23C3", TestKey).Problem);
        var wrong = UntilJune[..20] + (UntilJune[20] == 'A' ? 'B' : 'A') + UntilJune[21..];
        Assert.Contains("not genuine", MachineLock.Read(wrong, Machine, TestKey).Problem);
        // Signed with the test key, so the Owner's key does not accept it.
        Assert.Contains("not genuine", MachineLock.Read(UntilJune, Machine).Problem);
        Assert.Contains("starts with STML", MachineLock.Read("hello", Machine, TestKey).Problem);
        Assert.Contains("starts with STML", MachineLock.Read(UntilJune[..^4], Machine, TestKey).Problem);
        Assert.Contains("no Machine ID", MachineLock.Read(UntilJune, null, TestKey).Problem);
    }

    [Fact]
    public void Without_a_code_and_on_a_PLC_not_kept_by_Smart_Track_nothing_is_written()
    {
        var plan = MachineLock.Plan(null, null, Plc(2026, 12, 8));
        Assert.Equal(MachineLockState.Off, plan.Status.State);
        Assert.Empty(plan.Writes);
        Assert.False(plan.Status.Shown);
    }

    [Fact]
    public void While_the_code_runs_D240_is_the_year_after_its_last_day()
    {
        var plan = MachineLock.Plan(Code(UntilJune), null, Plc(2026, 12, 8));
        Assert.Equal(MachineLockState.Ok, plan.Status.State);
        Assert.Equal(204, plan.Status.DaysLeft);
        Assert.Equal([("D241", MachineLock.Marker), ("D242", Day(2026, 12, 8)), ("D240", (short)2028)], plan.Writes);
        Assert.Equal(new DateOnly(2026, 12, 8), plan.Seen);
        // Written already: nothing more.
        Assert.Empty(MachineLock.Plan(Code(UntilJune), plan.Seen, Plc(2026, 12, 8, 2028, MachineLock.Marker, Day(2026, 12, 8))).Writes);
    }

    [Fact]
    public void Thirty_days_before_the_last_day_the_reminder_shows()
    {
        var plan = MachineLock.Plan(Code(UntilJune), null, Plc(2027, 6, 10, 2028, MachineLock.Marker, Day(2027, 6, 9)));
        Assert.Equal(MachineLockState.Reminder, plan.Status.State);
        Assert.Equal("Licence expires in 20 days. Please contact your supplier.", plan.Status.Message);
        Assert.True(plan.Status.Shown);
        Assert.False(plan.Status.Locked);
        Assert.Equal("Licence expires today. Please contact your supplier.",
            MachineLock.Plan(Code(UntilJune), null, Plc(2027, 6, 30, 2028, MachineLock.Marker)).Status.Message);
        Assert.Equal(MachineLockState.Ok, MachineLock.Plan(Code(UntilJune), null, Plc(2027, 5, 30, 2028, MachineLock.Marker)).Status.State);
    }

    [Fact]
    public void After_the_last_day_D240_becomes_this_year_and_the_PLC_stops_the_machine()
    {
        var plan = MachineLock.Plan(Code(UntilJune), null, Plc(2027, 7, 1, 2028, MachineLock.Marker));
        Assert.Equal(MachineLockState.Expired, plan.Status.State);
        Assert.True(plan.Status.Locked);
        Assert.Equal(MachineLock.LockedText, plan.Status.Message);
        Assert.Contains(("D240", (short)2027), plan.Writes);
    }

    [Fact]
    public void A_clock_set_back_locks_even_when_the_state_file_is_gone()
    {
        var code = Code(UntilJune);
        // Seen on this computer.
        var plan = MachineLock.Plan(code, new DateOnly(2027, 3, 1), Plc(2027, 1, 5, 2028, MachineLock.Marker));
        Assert.Equal(MachineLockState.ClockBack, plan.Status.State);
        Assert.Contains(("D240", (short)2027), plan.Writes);
        // Seen by the PLC itself (D242), the file forgotten.
        Assert.Equal(MachineLockState.ClockBack, MachineLock.Plan(code, null, Plc(2027, 1, 5, 2028, MachineLock.Marker, Day(2027, 3, 1))).Status.State);
        // Earlier than the code was made.
        Assert.Equal(MachineLockState.ClockBack, MachineLock.Plan(code, null, Plc(2026, 11, 1, 2028, MachineLock.Marker)).Status.State);
        // A PLC whose clock was never set (it reads 1980) locks too.
        var unset = MachineLock.Plan(code, null, Plc(1980, 2, 9));
        Assert.Equal(MachineLockState.ClockBack, unset.Status.State);
        Assert.Contains(("D240", (short)1980), unset.Writes);
        // Right after a new code the old dates do not count: the clock is checked from the code's day on.
        var fresh = MachineLock.Plan(code, null, Plc(2027, 1, 5, 2028, MachineLock.Marker, Day(2027, 3, 1)), trustSeen: false);
        Assert.Equal(MachineLockState.Ok, fresh.Status.State);
        Assert.Contains(("D242", Day(2027, 1, 5)), fresh.Writes);
    }

    [Fact]
    public void Another_computer_without_a_code_does_not_unlock_a_PLC_kept_by_Smart_Track()
    {
        var plan = MachineLock.Plan(null, null, Plc(2026, 12, 8, 2028, MachineLock.Marker, Day(2026, 12, 8)));
        Assert.Equal(MachineLockState.NoCode, plan.Status.State);
        Assert.Equal([("D240", (short)2026)], plan.Writes);
        // Unlocked for good stays so.
        var forever = MachineLock.Plan(null, null, Plc(2026, 12, 8, MachineLock.PermanentYear, MachineLock.Marker));
        Assert.Equal(MachineLockState.Permanent, forever.Status.State);
        Assert.Empty(forever.Writes);
    }

    [Fact]
    public void A_permanent_code_makes_D240_9999()
    {
        var plan = MachineLock.Plan(Code(Forever), null, Plc(2031, 1, 1));
        Assert.Equal(MachineLockState.Permanent, plan.Status.State);
        Assert.Contains(("D240", MachineLock.PermanentYear), plan.Writes);
        Assert.False(plan.Status.Shown);
    }

    [Fact]
    public void Nothing_but_the_lock_writes_D240_to_D242()
    {
        Assert.Equal(MachineLock.ProtectedProblem, MachineCommand.TestWrite(MachineAddress.Parse("D240")!, 2099).Problem);
        Assert.Equal(MachineLock.ProtectedProblem, MachineCommand.TestWrite(MachineAddress.Parse("d242")!, 0).Problem);
        Assert.Null(MachineCommand.TestWrite(MachineAddress.Parse("D243")!, 1).Problem);
    }

    [Fact]
    public async Task A_setting_on_D240_is_refused_even_with_operating_allowed()
    {
        using var monitor = new MachineMonitor(new SimulatedMachineReader(TimeProvider.System), TimeProvider.System,
            new MachineOptions { ControlEnabled = true });
        var item = new MachineItem { Group = "G", Name = "Lock year", Kind = MachineItemKind.Setting, Address = "D240", Minimum = 0, Maximum = 9999 };
        var (command, problem) = MachineCommand.Set(item, 2099);
        Assert.Null(problem);
        var result = await monitor.SendAsync(command!, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Contains("only the licence code", result.Message);
        Assert.False((await monitor.WriteLockAsync([("D240", 2099)], CancellationToken.None)).Ok);
        Assert.False((await monitor.WriteLockAsync([("D100", 1)], CancellationToken.None)).Ok);
    }

    [Fact]
    public void A_newer_code_replaces_the_one_in_use_an_older_one_does_not()
    {
        var folder = Path.Combine(Path.GetTempPath(), "st-lock-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var monitor = new MachineMonitor(new SimulatedMachineReader(TimeProvider.System));
            var store = new MachineLockStore(folder);
            using var watch = new MachineLockWatch(monitor, store, TimeProvider.System, Machine, TestKey);
            Assert.Contains("another computer", new MachineLockWatch(monitor, store, TimeProvider.System, "ED4C-6A5D-8079-23C3", TestKey).Enter(UntilJune));
            Assert.Null(watch.Enter(Forever));
            Assert.True(store.Load().Fresh);
            Assert.Equal(MachineLockKind.Permanent, watch.Code!.Kind);
            Assert.Contains("older", watch.Enter(UntilJune));
            Assert.Contains("already in use", watch.Enter(Forever));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}
