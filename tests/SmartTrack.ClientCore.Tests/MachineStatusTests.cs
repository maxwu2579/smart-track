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
