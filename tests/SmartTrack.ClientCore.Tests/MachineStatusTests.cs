using SmartTrack.ClientCore.Machine;
using Xunit;

namespace SmartTrack.ClientCore.Tests;

public sealed class MachineStatusTests
{
    private static Dictionary<string, short> Words(params (string Device, int Value)[] values)
    {
        var words = FukaMc3.Words.ToDictionary(device => device, _ => (short)0, StringComparer.Ordinal);
        foreach (var (device, value) in values)
        {
            words[device] = unchecked((short)value);
        }

        return words;
    }

    [Fact]
    public void Alarms_are_the_bits_of_D100_and_D101_in_HMI_order()
    {
        var status = FukaMc3.Decode(Words(("D100", 1 << 9), ("D101", 1 << 3)));

        Assert.Equal(["Top Label Low Alarm", "Conveyor Stop"], status.ActiveAlarms.Select(alarm => alarm.Name));
    }

    [Fact]
    public void Counters_and_positions_are_32_bit_low_word_first()
    {
        var status = FukaMc3.Decode(Words(("D130", 0x86A0), ("D131", 0x0001), ("D20", 1000), ("D45", 2)));

        Assert.Equal(100_000, status.ProductCounter);
        Assert.Equal(78.1, status.Axes[0].PositionMm);
        Assert.Equal("Homing", status.Axes[0].StateText);
    }

    [Fact]
    public void Inputs_use_octal_numbers_and_running_is_M12()
    {
        var status = FukaMc3.Decode(Words(("X0", 1 << 8), ("X20", 1), ("M0", 1 << 12), ("D236", 0), ("D237", 0x437A)));

        Assert.Equal(["X10", "X20"], status.Inputs.Where(input => input.On).Select(input => input.Device));
        Assert.True(status.Running);
        Assert.False(status.MachineOk);
        Assert.Equal(250.0, status.Weight);
    }

    [Fact]
    public async Task Simulated_values_decode()
    {
        using var monitor = new MachineMonitor(new SimulatedMachineReader(TimeProvider.System));

        var status = await monitor.ReadAsync(CancellationToken.None);

        Assert.True(monitor.IsSimulated);
        Assert.True(status.Running);
        Assert.Equal(3, status.RecipeNumber);
        Assert.Equal(20, status.Alarms.Count);
    }
}

public sealed class MachineCommandTests
{
    private static MachineMonitor Simulated(bool control) =>
        new(new SimulatedMachineReader(TimeProvider.System), TimeProvider.System, new MachineOptions { ControlEnabled = control });

    [Fact]
    public async Task Operating_is_refused_unless_allowed()
    {
        using var monitor = Simulated(control: false);

        var result = await monitor.SendAsync(FukaMc3.Label(false), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True((await monitor.ReadAsync(CancellationToken.None)).Switches.Label);
    }

    [Fact]
    public async Task A_switch_is_written_and_checked()
    {
        using var monitor = Simulated(control: true);

        var result = await monitor.SendAsync(FukaMc3.Label(false), CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.False((await monitor.ReadAsync(CancellationToken.None)).Switches.Label);
    }

    [Fact]
    public async Task A_counter_reset_starts_the_counter_at_zero()
    {
        using var monitor = Simulated(control: true);

        var result = await monitor.SendAsync(FukaMc3.ResetCounter(0), CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.InRange((await monitor.ReadAsync(CancellationToken.None)).ProductCounter, 0, 2);
    }

    [Fact]
    public void Commands_write_the_HMI_addresses()
    {
        Assert.Equal("M300", FukaMc3.AlarmReset.PressDevice);
        Assert.Equal("M301", FukaMc3.BuzzerReset.PressDevice);
        Assert.Equal("M410", FukaMc3.Dispense.PressDevice);
        Assert.Equal([("M400", (short)1)], FukaMc3.Label(true).Writes);
        Assert.Equal([("M431", (short)0)], FukaMc3.RejectForced(false).Writes);
        Assert.Equal([("M420", (short)1)], FukaMc3.NgStopsMachine(true).Writes);
        Assert.Equal([("D152", (short)0), ("D153", (short)0)], FukaMc3.ResetCounter(5).Writes);
        Assert.Equal(21, FukaMc3.CommandCodes.Distinct().Count());
    }
}
