using System.Globalization;

namespace SmartTrack.ClientCore.Machine;

/// <summary>One automatic axis as the HMI shows it: name, position in mm, state.</summary>
public sealed record MachineAxis(string Name, double PositionMm, int State)
{
    public string StateText => State >= 0 && State < FukaMc3.AxisStates.Count ? FukaMc3.AxisStates[State] : $"State {State}";
}

/// <summary>One lamp: a PLC bit with its name, on or off.</summary>
public sealed record MachineLamp(string Device, string Name, bool On);

/// <summary>The HMI main screen's switches as the PLC holds them.</summary>
public sealed record MachineSwitches(bool Label, bool Reject, bool RejectForced, bool Btjd, bool BtjdForced, bool NgStopsMachine);

/// <summary>
/// One operation of the Machine page: either a press (<see cref="PressDevice"/>: 1, held, then 0, like the HMI's
/// momentary button) or the <see cref="Writes"/> in one call. <see cref="Code"/> is the fixed name in the audit log;
/// <see cref="Expect"/>, when set, is checked on a read after the write.
/// </summary>
public sealed record MachineCommand(
    string Code, string Text, string? PressDevice, IReadOnlyList<(string Device, short Value)> Writes, Func<MachineStatus, bool>? Expect);

/// <summary>What happened, in one sentence for the operator.</summary>
public sealed record MachineCommandResult(MachineCommand Command, bool Ok, string Message);

/// <summary>What the Machine page shows, decoded from one read of the PLC.</summary>
public sealed record MachineStatus(
    bool Running,
    bool MachineOk,
    int RecipeNumber,
    int PartsPerMinute,
    double Weight,
    long ProductCounter,
    long LabelCounter,
    long TotalProductCounter,
    long TotalLabelCounter,
    long SystemProductCounter,
    long SystemLabelCounter,
    bool AxesReached,
    bool AxesHoming,
    IReadOnlyList<MachineAxis> Axes,
    IReadOnlyList<MachineLamp> Alarms,
    IReadOnlyList<MachineLamp> Inputs,
    IReadOnlyList<MachineLamp> Outputs,
    MachineSwitches Switches)
{
    public IEnumerable<MachineLamp> ActiveAlarms => Alarms.Where(alarm => alarm.On);

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>
/// The FUKA MC3 labeller (PLC FX5U, HMI Delta DOP-107DV, programs of 2026-10-21): which PLC words the Machine page
/// reads and how they become <see cref="MachineStatus"/>, taken from the HMI screens (formats, gains) and the PLC
/// program (alarm word, IO names), and the operations the Machine page may send. Every device is read as one 16-bit word; a bit device is read as the 16 bits from
/// that address (X0 = X0..X17 octal).
/// </summary>
public static class FukaMc3
{
    public const string MachineName = "FUKA MC3 labeller";

    // The HMI shows axis positions as the 32-bit pulse count times 0.0781 (mm, two decimals).
    public const double PulsesToMm = 0.0781;

    /// <summary>The HMI alarm list, in order: alarm n is bit n-1 of D100..D101 (the PLC copies M100..M119 there).</summary>
    public static readonly IReadOnlyList<string> AlarmTexts =
    [
        "Top Label Gap Missing Alarm", "Right Label Gap Missing Alarm", "Top Sensor Detect Gap Alarm", "Right Sensor Detect Gap",
        "Top Label Finish Alarm", "Right Label Finish Alarm", "Emergency Stop", "From Customer Alarm", "Batch Counter Alarm",
        "Top Label Low Alarm", "Right Label Low Alarm", "Inverter Fault Alarm", "Machine Error", "AutoAxis 1 Maximum Reached",
        "AutoAxis 2 Maximum Reached", "AutoAxis not Reached", "AutoAxis Homing", "AutoAxis 1 Move Position Error",
        "AutoAxis 2 Move Position Error", "Conveyor Stop",
    ];

    /// <summary>The axis state words D45..D47 (values 0..7), as the HMI names them.</summary>
    public static readonly IReadOnlyList<string> AxisStates =
    [
        "Position reached", "Homed", "Homing", "Moving to position", "Jogging", "Stopped", "Moving to offset", "Offset reached",
    ];

    /// <summary>The inputs (octal numbering), named after the PLC comments.</summary>
    public static readonly IReadOnlyList<(string Device, string Name)> InputNames =
    [
        ("X0", "Pulse input (HSC235)"), ("X1", "HSC236"), ("X2", "HSC237"), ("X3", "HSC238"), ("X4", "Label product sensor"),
        ("X5", "Camera product sensor"), ("X6", "Reject sensor"), ("X7", "Label gap sensor"), ("X10", "Label end switch"),
        ("X11", "Start button"), ("X12", "Stop button"), ("X13", "Emergency stop"), ("X14", "Appc vertical home sensor"),
        ("X15", "Appc horizontal home sensor"), ("X16", "Centering horizontal home sensor"), ("X17", "Camera NG signal"),
        ("X20", "Camera OK signal"),
    ];

    public static readonly IReadOnlyList<(string Device, string Name)> OutputNames =
    [
        ("Y0", "Label dispense pulse"), ("Y1", "Appc vertical pulse"), ("Y2", "Appc horizontal pulse"), ("Y3", "Centering horizontal pulse"),
        ("Y4", "Appc vertical direction"), ("Y5", "Appc horizontal direction"), ("Y6", "Centering horizontal direction"), ("Y7", "Spare"),
        ("Y10", "Spare"), ("Y11", "Green tower light"), ("Y12", "Red tower light"), ("Y13", "Buzzer"), ("Y14", "Inverter run relay"),
        ("Y15", "Reject cylinder"), ("Y16", "Camera signal"),
    ];

    /// <summary>The words one refresh reads, each one 16-bit word.</summary>
    public static readonly IReadOnlyList<string> Words =
    [
        "D100", "D101", "D12", "D130", "D131", "D132", "D133", "D140", "D141", "D142", "D143", "D150", "D151", "D152", "D153",
        "D236", "D237", "D250", "D20", "D21", "D30", "D31", "D50", "D51", "D45", "D46", "D47", "M0", "M112", "X0", "X20", "Y0",
        "M400", "M416",
    ];

    // --- operations (the HMI main screen and the counter reset screens) ---------------------------------------
    // Addresses from the HMI program: momentary buttons M300 ALARM RESET, M301 BUZZER RESET, M410 DISPENSE; maintained
    // switches M400 LABEL, M430 REJECT, M431 REJECT FORCED ON, M404 BTJD, M414 BTJD FORCED ON, M420 NG function
    // (on = the machine stops on a camera NG and REJECT is turned off; off = the product is rejected); the counter reset
    // screens' macros write the 32-bit counter 0. Axis homing and moving, parameters and recipes stay on the HMI.

    /// <summary>The low words of the six 32-bit counters, in the page's order.</summary>
    public static readonly IReadOnlyList<string> CounterLowWords = ["D130", "D132", "D140", "D142", "D150", "D152"];

    public static readonly IReadOnlyList<string> CounterNames =
        ["Product counter", "Label counter", "Total products", "Total labels", "System products", "System labels"];

    private static readonly string[] CounterCodes = ["product", "label", "total_product", "total_label", "system_product", "system_label"];

    public static MachineCommand AlarmReset { get; } = new("alarm_reset", "Alarm reset", "M300", [], null);

    public static MachineCommand BuzzerReset { get; } = new("buzzer_reset", "Buzzer reset", "M301", [], null);

    public static MachineCommand Dispense { get; } = new("dispense", "Dispense one label", "M410", [], null);

    public static MachineCommand Label(bool on) => Switch("label", "LABEL", "M400", on, status => status.Switches.Label == on);

    public static MachineCommand Reject(bool on) => Switch("reject", "REJECT", "M430", on, status => status.Switches.Reject == on);

    public static MachineCommand RejectForced(bool on) =>
        Switch("reject_forced", "REJECT FORCED", "M431", on, status => status.Switches.RejectForced == on);

    public static MachineCommand Btjd(bool on) => Switch("btjd", "BTJD", "M404", on, status => status.Switches.Btjd == on);

    public static MachineCommand BtjdForced(bool on) =>
        Switch("btjd_forced", "BTJD FORCED", "M414", on, status => status.Switches.BtjdForced == on);

    public static MachineCommand NgStopsMachine(bool stop) =>
        new(stop ? "ng_stop_machine" : "ng_reject_product", stop ? "NG function: stop the machine" : "NG function: reject the product",
            null, [("M420", stop ? (short)1 : (short)0)], status => status.Switches.NgStopsMachine == stop);

    /// <summary>Resets counter <paramref name="index"/> (0..5, as <see cref="CounterNames"/>) to 0, both words in one write.</summary>
    public static MachineCommand ResetCounter(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, CounterLowWords.Count);
        var low = CounterLowWords[index];
        var high = "D" + (int.Parse(low[1..], CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        return new($"reset_{CounterCodes[index]}_counter", $"Reset {CounterNames[index].ToLowerInvariant()}", null, [(low, 0), (high, 0)], null);
    }

    /// <summary>Every operation code the audit log may record.</summary>
    public static IEnumerable<string> CommandCodes =>
        new[] { "alarm_reset", "buzzer_reset", "dispense", "ng_stop_machine", "ng_reject_product" }
            .Concat(new[] { "label", "reject", "reject_forced", "btjd", "btjd_forced" }.SelectMany(name => new[] { name + "_on", name + "_off" }))
            .Concat(CounterCodes.Select(code => $"reset_{code}_counter"));

    private static MachineCommand Switch(string code, string name, string device, bool on, Func<MachineStatus, bool> expect) =>
        new($"{code}_{(on ? "on" : "off")}", $"{name}: {(on ? "ON" : "OFF")}", null, [(device, on ? (short)1 : (short)0)], expect);

    public static MachineStatus Decode(IReadOnlyDictionary<string, short> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        ushort Word(string device) => words.TryGetValue(device, out var value) ? unchecked((ushort)value)
            : throw new KeyNotFoundException($"{device} was not read.");
        int Double(string low, string high) => unchecked((int)(Word(low) | ((uint)Word(high) << 16)));
        bool Bit(string word, int bit) => (Word(word) & (1 << bit)) != 0;

        var alarms = AlarmTexts.Select((text, index) => new MachineLamp(
            index < 16 ? $"D100.{index:X}" : $"D101.{index - 16:X}", text, index < 16 ? Bit("D100", index) : Bit("D101", index - 16))).ToList();
        var inputs = InputNames.Select(input => new MachineLamp(input.Device, input.Name, BitOf(input.Device, "X", Bit))).ToList();
        var outputs = OutputNames.Select(output => new MachineLamp(output.Device, output.Name, BitOf(output.Device, "Y", Bit))).ToList();
        return new MachineStatus(
            Running: Bit("M0", 12),
            MachineOk: Bit("M0", 11),
            RecipeNumber: Word("D250"),
            PartsPerMinute: unchecked((short)Word("D12")),
            Weight: Math.Round(BitConverter.Int32BitsToSingle(Double("D236", "D237")), 1),
            ProductCounter: Double("D130", "D131"),
            LabelCounter: Double("D132", "D133"),
            TotalProductCounter: Double("D140", "D141"),
            TotalLabelCounter: Double("D142", "D143"),
            SystemProductCounter: Double("D150", "D151"),
            SystemLabelCounter: Double("D152", "D153"),
            AxesReached: !Bit("M112", 3),
            AxesHoming: Bit("M112", 4),
            Axes:
            [
                new("Appc vertical", Math.Round(Double("D20", "D21") * PulsesToMm, 2), unchecked((short)Word("D45"))),
                new("Appc horizontal", Math.Round(Double("D30", "D31") * PulsesToMm, 2), unchecked((short)Word("D46"))),
                new("Centering horizontal", Math.Round(Double("D50", "D51") * PulsesToMm, 2), unchecked((short)Word("D47"))),
            ],
            Alarms: alarms,
            Inputs: inputs,
            Outputs: outputs,
            Switches: new MachineSwitches(
                Label: Bit("M400", 0), Reject: Bit("M416", 14), RejectForced: Bit("M416", 15), Btjd: Bit("M400", 4),
                BtjdForced: Bit("M400", 14), NgStopsMachine: Bit("M416", 4)));
    }

    // X0..X17 are bits 0..15 of the word read at X0, X20.. of the word read at X20 (octal device numbers).
    private static bool BitOf(string device, string kind, Func<string, int, bool> bit)
    {
        var number = Convert.ToInt32(device[1..], 8);
        var start = number / 16 * 16;
        return bit(kind + Convert.ToString(start, 8), number % 16);
    }
}
