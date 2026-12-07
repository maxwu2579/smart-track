using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SmartTrack.ClientCore.Machine;

/// <summary>What one row of a machine profile is on the Machine page.</summary>
public enum MachineItemKind
{
    /// <summary>A number shown (D register).</summary>
    Value,

    /// <summary>A number shown and changed with "Change…" (D register), like an HMI numeric entry.</summary>
    Setting,

    /// <summary>A number shown with a "Reset" button that writes 0 (D register), like an HMI counter reset.</summary>
    Reset,

    /// <summary>An on/off switch (M bit), like an HMI maintained button.</summary>
    Switch,

    /// <summary>A press: 1, held, then 0 (M bit), like an HMI momentary button.</summary>
    Button,

    /// <summary>A red lamp listed only while on (M, X, Y bit or a bit of a D register).</summary>
    Alarm,

    /// <summary>A green lamp, on or off (M, X, Y bit or a bit of a D register).</summary>
    Lamp,

    /// <summary>
    /// The machine's recipe: a number written to a D register, then its <see cref="MachineItem.Trigger"/> pressed (the
    /// FUKA labeller: D251, then M231). Loaded with "Load…" on the Machine page, and offered when the console's product changes.
    /// </summary>
    Recipe,
}

/// <summary>How a D register's number is stored.</summary>
public enum MachineDataType
{
    /// <summary>One 16-bit word, signed.</summary>
    Int16,

    /// <summary>Two words, low word first (the FX "D" instructions), signed.</summary>
    Int32,

    /// <summary>Two words, low word first, IEEE single (the FX "E" instructions).</summary>
    Float,
}

/// <summary>
/// One row of a machine profile. <see cref="Scale"/> turns the PLC number into the shown one (shown = PLC × scale);
/// a setting is written back as shown ÷ scale, rounded. <see cref="Texts"/> names values ("0=Off;1=On"), for a value
/// or a switch. <see cref="Minimum"/> and <see cref="Maximum"/> bound a setting, in shown units.
/// </summary>
public sealed record MachineItem
{
    public string Group { get; init; } = "";
    public string Name { get; init; } = "";
    public MachineItemKind Kind { get; init; }
    public string Address { get; init; } = "";
    public MachineDataType Type { get; init; } = MachineDataType.Int16;
    public double Scale { get; init; } = 1;
    public int Decimals { get; init; }
    public string Unit { get; init; } = "";
    public string Texts { get; init; } = "";
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public bool Confirm { get; init; }

    /// <summary>An M bit pressed (1, held, then 0) after a Setting or a Recipe is written; empty for none.</summary>
    public string Trigger { get; init; } = "";

    [JsonIgnore]
    public bool IsBit => Kind is MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Alarm or MachineItemKind.Lamp;

    [JsonIgnore]
    public bool Writes => Kind is MachineItemKind.Setting or MachineItemKind.Reset or MachineItemKind.Switch or MachineItemKind.Button
        or MachineItemKind.Recipe;

    /// <summary>The <see cref="Texts"/> as value → text (empty when none or not valid).</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<long, string> TextMap => MachineProfile.ParseTexts(Texts) ?? new Dictionary<long, string>();
}

/// <summary>A named list of rows: what the Machine page shows and may operate for one kind of machine.</summary>
public sealed record MachineProfile
{
    public const int MaxItems = 400;
    public const int MaxNameLength = 64;

    /// <summary>Stable identity (file name); the built-in profile's is <see cref="BuiltInProfiles.FukaId"/>.</summary>
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool BuiltIn { get; init; }
    public IReadOnlyList<MachineItem> Items { get; init; } = [];

    /// <summary>Every problem, one line each for the person editing (row numbers from 1); empty when the profile can be used.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (NameProblem(Name) is { } name)
        {
            problems.Add("Profile name: " + name);
        }

        if (Items.Count > MaxItems)
        {
            problems.Add($"A profile has at most {MaxItems} rows.");
        }

        for (var i = 0; i < Items.Count; i++)
        {
            foreach (var problem in ItemProblems(Items[i]))
            {
                problems.Add($"Row {i + 1}: {problem}");
            }
        }

        return problems;
    }

    public static string? NameProblem(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "it is empty."
        : name.Length > MaxNameLength ? $"at most {MaxNameLength} characters."
        : name != name.Trim() ? "no spaces at the start or end."
        : name.Any(char.IsControl) ? "it has an invisible character."
        : null;

    public static IEnumerable<string> ItemProblems(MachineItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 64 || item.Name.Any(char.IsControl))
        {
            yield return "the name must be 1 to 64 visible characters.";
        }

        if (item.Group.Length > 64 || item.Group.Any(char.IsControl))
        {
            yield return "the group must be at most 64 visible characters.";
        }

        if (MachineAddress.Parse(item.Address) is not { } address)
        {
            yield return $"\"{item.Address}\" is not an address (D100, D100.3, M12, X10, Y5, SM400, SD210; X and Y are octal).";
            yield break;
        }

        switch (item.Kind)
        {
            case MachineItemKind.Value when !address.IsWord:
                yield return "a Value needs a register (like D100 or SD210).";
                break;
            case MachineItemKind.Setting or MachineItemKind.Reset or MachineItemKind.Recipe when !(address.IsWord && address.Device == "D"):
                yield return $"a {item.Kind} needs a D register (like D100): it is written, and SD registers are not.";
                break;
            case MachineItemKind.Switch or MachineItemKind.Button when address.Device != "M":
                yield return $"a {item.Kind} needs an M bit (like M12): X, Y and SM are not written, a bit of a register neither.";
                break;
            case MachineItemKind.Alarm or MachineItemKind.Lamp when address.IsWord:
                yield return $"an {item.Kind} needs a bit: M12, X10, Y5, SM400 or a bit of a register (D100.3).";
                break;
        }

        if (item.Trigger.Length > 0)
        {
            if (item.Kind is not (MachineItemKind.Setting or MachineItemKind.Recipe))
            {
                yield return "only a Setting or a Recipe has a trigger.";
            }
            else if (MachineAddress.Parse(item.Trigger) is not { Device: "M", Bit: null })
            {
                yield return $"the trigger \"{item.Trigger}\" must be an M bit (like M231).";
            }
        }

        if (!item.IsBit)
        {
            if (item.Scale == 0 || double.IsNaN(item.Scale) || double.IsInfinity(item.Scale))
            {
                yield return "the scale must be a number other than 0.";
            }

            if (item.Decimals is < 0 or > 6)
            {
                yield return "decimals must be 0 to 6.";
            }

            if (item.Minimum is { } minimum && item.Maximum is { } maximum && minimum > maximum)
            {
                yield return "the minimum is above the maximum.";
            }
        }

        if (item.Unit.Length > 16 || item.Unit.Any(char.IsControl))
        {
            yield return "the unit must be at most 16 visible characters.";
        }

        if (item.Texts.Length > 0 && ParseTexts(item.Texts) is null)
        {
            yield return "texts must look like 0=Off;1=On (a whole number, =, a text; separated by ;).";
        }
    }

    /// <summary>"0=Off;1=On" → {0: Off, 1: On}; null when not in that form.</summary>
    public static IReadOnlyDictionary<long, string>? ParseTexts(string texts)
    {
        var map = new Dictionary<long, string>();
        if (string.IsNullOrWhiteSpace(texts))
        {
            return map;
        }

        foreach (var part in texts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || !long.TryParse(part[..equals].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var key)
                || part[(equals + 1)..].Trim() is not { Length: > 0 and <= 64 } text || !map.TryAdd(key, text))
            {
                return null;
            }
        }

        return map;
    }

    /// <summary>The groups in the order their first row appears; rows without a group go to a group named after their kind.</summary>
    public IReadOnlyList<(string Group, IReadOnlyList<MachineItem> Items)> Groups() =>
        Items.GroupBy(GroupOf).Select(group => (group.Key, (IReadOnlyList<MachineItem>)group.ToList())).ToList();

    public static string GroupOf(MachineItem item) =>
        item.Group.Trim() is { Length: > 0 } group ? group
        : item.Kind switch
        {
            MachineItemKind.Alarm => "Alarms",
            MachineItemKind.Lamp => "Signals",
            MachineItemKind.Switch or MachineItemKind.Button => "Operate",
            MachineItemKind.Recipe => "Recipe",
            _ => "Values",
        };

    /// <summary>The 16-bit words one refresh reads: D registers (two for 32-bit values), bit devices as 16-bit blocks.</summary>
    public IReadOnlyList<string> Words()
    {
        var words = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string word)
        {
            if (seen.Add(word))
            {
                words.Add(word);
            }
        }

        foreach (var item in Items)
        {
            if (MachineAddress.Parse(item.Address) is not { } address)
            {
                continue;
            }

            if (address.IsWord || address.Bit is not null)
            {
                Add(address.WordName);
                if (!item.IsBit && item.Type != MachineDataType.Int16)
                {
                    Add(address.NextWordName);
                }
            }
            else
            {
                Add(address.BlockName);
            }
        }

        return words;
    }
}

/// <summary>
/// A PLC address of a profile row: D (register, decimal), D100.3 (bit 3 of D100; bit 0..F), M (bit, decimal), X and Y
/// (bits, octal as on the FX5U), SM (special relay) and SD (special register, SD210.3 for a bit), read only. Bit devices
/// are read as the 16-bit block that holds them (M16..M31, X20..X37).
/// </summary>
public sealed partial record MachineAddress(string Device, int Number, int? Bit)
{
    public const int MaxNumber = 32767;
    public const int MaxIo = 1023;

    /// <summary>A whole register (D or SD), not one of its bits.</summary>
    public bool IsWord => Device is "D" or "SD" && Bit is null;

    /// <summary>A register (D or SD), whole or one of its bits.</summary>
    public bool IsRegister => Device is "D" or "SD";

    public string WordName => Device + Number.ToString(CultureInfo.InvariantCulture);

    public string NextWordName => Device + (Number + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>The address as written in the profile (X and Y octal).</summary>
    public string Text => Device switch
    {
        "X" or "Y" => Device + Convert.ToString(Number, 8),
        _ => Device + Number.ToString(CultureInfo.InvariantCulture) + (Bit is { } bit ? "." + bit.ToString("X", CultureInfo.InvariantCulture) : ""),
    };

    /// <summary>The 16-bit block read for a bit device: its first address.</summary>
    public string BlockName
    {
        get
        {
            var start = Number / 16 * 16;
            return Device is "X" or "Y" ? Device + Convert.ToString(start, 8) : Device + start.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The bit's position in the word it is read with.</summary>
    public int BitInWord => Bit ?? Number % 16;

    /// <summary>Whether a device name read from the PLC (as in <see cref="MachineProfile.Words"/>) is a register.</summary>
    public static bool IsRegisterName(string device) => device.StartsWith('D') || device.StartsWith("SD", StringComparison.Ordinal);

    public static MachineAddress? Parse(string? text)
    {
        var match = Pattern().Match(text?.Trim().ToUpperInvariant() ?? "");
        if (!match.Success)
        {
            return null;
        }

        var device = match.Groups["device"].Value;
        var digits = match.Groups["number"].Value;
        int number;
        if (device is "X" or "Y")
        {
            if (digits.Any(digit => digit > '7'))
            {
                return null;
            }

            number = Convert.ToInt32(digits, 8);
            if (number > MaxIo)
            {
                return null;
            }
        }
        else if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number > MaxNumber - 1)
        {
            return null;
        }

        int? bit = null;
        if (match.Groups["bit"].Success)
        {
            if (device is not ("D" or "SD"))
            {
                return null;
            }

            bit = Convert.ToInt32(match.Groups["bit"].Value, 16);
        }

        return new MachineAddress(device, number, bit);
    }

    [GeneratedRegex(@"^(?<device>SM|SD|[DMXY])(?<number>0|[1-9][0-9]{0,4})(\.(?<bit>[0-9A-F]))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

/// <summary>One row's state from one read.</summary>
public sealed record MachineItemValue(MachineItem Item, double? Number, bool? On)
{
    /// <summary>The value as the page shows it: its text when <see cref="MachineItem.Texts"/> names it, else the number and unit.</summary>
    public string Text
    {
        get
        {
            if (On is { } on)
            {
                return Item.TextMap.TryGetValue(on ? 1 : 0, out var named) ? named : on ? "ON" : "OFF";
            }

            if (Number is not { } number)
            {
                return "—";
            }

            if (Math.Abs(number - Math.Round(number)) < 1e-9 && Item.TextMap.TryGetValue((long)Math.Round(number), out var text))
            {
                return text;
            }

            var shown = number.ToString("N" + Item.Decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            return Item.Unit.Length > 0 ? $"{shown} {Item.Unit}" : shown;
        }
    }
}

/// <summary>Every row of the profile, decoded from one read.</summary>
public sealed record MachineReading(MachineProfile Profile, IReadOnlyList<MachineItemValue> Values)
{
    public IEnumerable<MachineItemValue> ActiveAlarms => Values.Where(value => value.Item.Kind == MachineItemKind.Alarm && value.On == true);

    public MachineItemValue? Of(MachineItem item) => Values.FirstOrDefault(value => ReferenceEquals(value.Item, item));

    public static MachineReading Decode(MachineProfile profile, IReadOnlyDictionary<string, short> words)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(words);
        ushort Word(string device) => words.TryGetValue(device, out var value) ? unchecked((ushort)value)
            : throw new KeyNotFoundException($"{device} was not read.");
        var values = new List<MachineItemValue>(profile.Items.Count);
        foreach (var item in profile.Items)
        {
            if (MachineAddress.Parse(item.Address) is not { } address)
            {
                values.Add(new(item, null, null));
                continue;
            }

            if (item.IsBit)
            {
                var word = address.Bit is not null ? Word(address.WordName) : Word(address.BlockName);
                values.Add(new(item, null, (word & (1 << address.BitInWord)) != 0));
                continue;
            }

            var low = Word(address.WordName);
            double raw = item.Type switch
            {
                MachineDataType.Int32 => unchecked((int)(low | ((uint)Word(address.NextWordName) << 16))),
                MachineDataType.Float => BitConverter.Int32BitsToSingle(unchecked((int)(low | ((uint)Word(address.NextWordName) << 16)))),
                _ => unchecked((short)low),
            };
            values.Add(new(item, Math.Round(raw * item.Scale, Math.Clamp(item.Decimals, 0, 6) + 3), null));
        }

        return new MachineReading(profile, values);
    }
}

/// <summary>
/// One operation of the Machine page: either a press (<see cref="PressDevice"/>: 1, held, then 0, like the HMI's
/// momentary button) or the <see cref="Writes"/> in one call, then a press of <see cref="Trigger"/> when set.
/// <see cref="Address"/> and <see cref="Operation"/> go to the audit log; <see cref="Expect"/>, when set, is checked on
/// a read after the write.
/// </summary>
public sealed record MachineCommand(
    string Text, string Address, string Operation, long? Value, string? PressDevice,
    IReadOnlyList<(string Device, short Value)> Writes, Func<IReadOnlyDictionary<string, short>, bool>? Expect, IReadOnlyList<string> CheckWords,
    string? Trigger = null)
{
    /// <summary>A press of an M bit: 1, held, then 0.</summary>
    public static MachineCommand Press(MachineItem item) =>
        new($"{item.Name} (press)", AddressOf(item).Text, "press", null, AddressOf(item).Text, [], null, []);

    /// <summary>Turns an M bit on or off; checked afterwards.</summary>
    public static MachineCommand Switch(MachineItem item, bool on)
    {
        var address = AddressOf(item);
        var label = item.TextMap.TryGetValue(on ? 1 : 0, out var named) ? named : on ? "ON" : "OFF";
        return new($"{item.Name}: {label}", address.Text, on ? "on" : "off", null, null, [(address.Text, on ? (short)1 : (short)0)],
            words => ((unchecked((ushort)words[address.BlockName]) >> address.BitInWord) & 1) == (on ? 1 : 0), [address.BlockName]);
    }

    /// <summary>
    /// Writes <paramref name="shown"/> (in shown units) to a setting, or 0 for a reset; checked afterwards. Null with
    /// the reason when the number does not fit the row (bounds, the register's range).
    /// </summary>
    public static (MachineCommand? Command, string? Problem) Set(MachineItem item, double shown)
    {
        var address = AddressOf(item);
        if (item.Kind is MachineItemKind.Setting or MachineItemKind.Recipe && (shown < item.Minimum || shown > item.Maximum))
        {
            return (null, $"{item.Name} must be between {item.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "…"} and "
                + $"{item.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "…"}.");
        }

        var plc = shown / item.Scale;
        short[] data;
        switch (item.Type)
        {
            case MachineDataType.Float:
                var bits = BitConverter.SingleToInt32Bits((float)plc);
                data = [unchecked((short)(bits & 0xFFFF)), unchecked((short)(bits >> 16))];
                break;
            case MachineDataType.Int32:
                var whole32 = Math.Round(plc);
                if (whole32 is < int.MinValue or > int.MaxValue)
                {
                    return (null, $"{shown.ToString(CultureInfo.InvariantCulture)} does not fit a 32-bit register.");
                }

                var value32 = (int)whole32;
                data = [unchecked((short)(value32 & 0xFFFF)), unchecked((short)(value32 >> 16))];
                break;
            default:
                var whole16 = Math.Round(plc);
                if (whole16 is < short.MinValue or > short.MaxValue)
                {
                    return (null, $"{shown.ToString(CultureInfo.InvariantCulture)} does not fit a 16-bit register (−32768…32767 before the scale).");
                }

                data = [(short)whole16];
                break;
        }

        var writes = new List<(string, short)> { (address.WordName, data[0]) };
        if (data.Length > 1)
        {
            writes.Add((address.NextWordName, data[1]));
        }

        var shownText = shown.ToString("0.######", CultureInfo.InvariantCulture);
        var check = writes.Select(write => write.Item1).ToList();
        var expected = writes.ToList();
        var (text, operation) = item.Kind switch
        {
            MachineItemKind.Reset => ($"Reset {item.Name}", "reset"),
            MachineItemKind.Recipe => ($"{item.Name}: load {shownText}", "recipe"),
            _ => ($"{item.Name} = {shownText}{(item.Unit.Length > 0 ? " " + item.Unit : "")}", "set"),
        };
        var trigger = item.Trigger.Length > 0 && MachineAddress.Parse(item.Trigger) is { } pressed ? pressed.Text : null;
        return (new MachineCommand(text, address.Text, operation, item.Type == MachineDataType.Float ? null : (long)Math.Round(plc), null, writes,
            words => expected.All(write => words[write.Item1] == write.Item2), check, trigger), null);
    }

    /// <summary>
    /// Settings › Machine link's write test: one D register (a 16-bit number) or one M bit (0 or 1); checked afterwards.
    /// Null with the reason for anything else (X and Y are not written, nor a bit of a register).
    /// </summary>
    public static (MachineCommand? Command, string? Problem) TestWrite(MachineAddress address, long value)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address is { IsWord: true, Device: "D" })
        {
            if (value is < short.MinValue or > short.MaxValue)
            {
                return (null, "A register takes a whole number from -32768 to 32767.");
            }

            var word = (short)value;
            return (new($"{address.Text} = {value}", address.Text, "test_write", value, null, [(address.WordName, word)],
                words => words[address.WordName] == word, [address.WordName]), null);
        }

        if (address.Device != "M")
        {
            return (null, "Only D registers and M bits can be written. X and Y are the machine's wiring, SM and SD belong to the PLC's "
                + "system, and a bit of a register is written through the register.");
        }

        if (value is not (0 or 1))
        {
            return (null, "An M bit takes 0 or 1.");
        }

        return (new($"{address.Text} = {value}", address.Text, "test_write", value, null, [(address.Text, (short)value)],
            words => ((unchecked((ushort)words[address.BlockName]) >> address.BitInWord) & 1) == value, [address.BlockName]), null);
    }

    /// <summary>Settings › Machine link's press test: an M bit 1, held, then 0.</summary>
    public static (MachineCommand? Command, string? Problem) TestPress(MachineAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Device == "M" && address.Bit is null
            ? (new($"{address.Text} (press)", address.Text, "test_press", null, address.Text, [], null, []), null)
            : (null, "Only an M bit can be pressed.");
    }

    private static MachineAddress AddressOf(MachineItem item) =>
        MachineAddress.Parse(item.Address) ?? throw new ArgumentException($"{item.Address} is not an address.", nameof(item));
}

/// <summary>Profiles that come with Smart Track; they cannot be changed, only copied.</summary>
public static class BuiltInProfiles
{
    public const string FukaId = "builtin-fuka-mc3";

    /// <summary>
    /// The FUKA MC3 labeller (PLC FX5U, HMI Delta DOP-107DV, programs of 2026-10-21), taken from the HMI screens and the
    /// PLC program: the main screen's operations (M300 ALARM RESET, M301 BUZZER RESET, M410 DISPENSE; M400 LABEL,
    /// M430 REJECT, M431 REJECT FORCED, M404 BTJD, M414 BTJD FORCED, M420 NG function), the counters and their reset
    /// macros (32-bit 0), the axes (pulses × 0.0781 mm), the 20 alarms (D100..D101, as the HMI) and the IO.
    /// Axes moving, parameters and recipes stay on the HMI.
    /// </summary>
    public static MachineProfile Fuka { get; } = new()
    {
        Id = FukaId,
        Name = "FUKA MC3 labeller (built in)",
        BuiltIn = true,
        Items = BuildFuka(),
    };

    public static IReadOnlyList<MachineProfile> All { get; } = [Fuka];

    private static List<MachineItem> BuildFuka()
    {
        var items = new List<MachineItem>
        {
            Item("Operate", "ALARM RESET", MachineItemKind.Button, "M300"),
            Item("Operate", "BUZZER RESET", MachineItemKind.Button, "M301"),
            Item("Operate", "DISPENSE", MachineItemKind.Button, "M410") with { Confirm = true },
            Item("Operate", "LABEL", MachineItemKind.Switch, "M400") with { Confirm = true },
            Item("Operate", "REJECT", MachineItemKind.Switch, "M430") with { Confirm = true },
            Item("Operate", "REJECT FORCED", MachineItemKind.Switch, "M431") with { Confirm = true },
            Item("Operate", "BTJD", MachineItemKind.Switch, "M404") with { Confirm = true },
            Item("Operate", "BTJD FORCED", MachineItemKind.Switch, "M414") with { Confirm = true },
            Item("Operate", "NG function", MachineItemKind.Switch, "M420") with { Confirm = true, Texts = "0=Reject product;1=Stop machine" },
            // HMI Setting1 "CHECK": Y16 triggers the camera once while M415 is on (PLC step 527).
            Item("Operate", "CAMERA CHECK", MachineItemKind.Button, "M415") with { Confirm = true },
            Item("Machine", "Running", MachineItemKind.Lamp, "M12"),
            Item("Machine", "Machine OK", MachineItemKind.Lamp, "M11"),
            Item("Machine", "Recipe no.", MachineItemKind.Value, "D250"),
            // Auto load Recipe (PLC step 1004): D251 differs from D250 and M231 rises, so M230 is set; the HMI's macro then
            // loads recipe D251 from its own recipe table, moves the axes and sets D250.
            Item("Machine", "Recipe to load", MachineItemKind.Recipe, "D251") with { Trigger = "M231", Minimum = 1, Confirm = true },
            Item("Machine", "Speed", MachineItemKind.Value, "D12") with { Unit = "PPM" },
            Item("Machine", "Weight", MachineItemKind.Value, "D236") with { Type = MachineDataType.Float, Decimals = 1 },
        };
        string[] counters = ["Product counter", "Label counter", "Total products", "Total labels", "System products", "System labels"];
        int[] counterWords = [130, 132, 140, 142, 150, 152];
        for (var i = 0; i < counters.Length; i++)
        {
            items.Add(Item("Counters", counters[i], MachineItemKind.Reset, $"D{counterWords[i]}") with { Type = MachineDataType.Int32, Confirm = true });
        }

        const string axisStates = "0=Position reached;1=Homed;2=Homing;3=Moving to position;4=Jogging;5=Stopped;6=Moving to offset;7=Offset reached";
        (string Name, int Position, int State)[] axes = [("Appc vertical", 20, 45), ("Appc horizontal", 30, 46), ("Centering horizontal", 50, 47)];
        foreach (var (name, position, state) in axes)
        {
            items.Add(Item("Auto axes", name + " position", MachineItemKind.Value, $"D{position}")
                with { Type = MachineDataType.Int32, Scale = 0.0781, Decimals = 2, Unit = "mm" });
            items.Add(Item("Auto axes", name + " state", MachineItemKind.Value, $"D{state}") with { Texts = axisStates });
        }

        items.Add(Item("Auto axes", "Axes not reached", MachineItemKind.Lamp, "M115"));
        items.Add(Item("Auto axes", "Axes homing", MachineItemKind.Lamp, "M116"));
        string[] alarms =
        [
            "Top Label Gap Missing Alarm", "Right Label Gap Missing Alarm", "Top Sensor Detect Gap Alarm", "Right Sensor Detect Gap",
            "Top Label Finish Alarm", "Right Label Finish Alarm", "Emergency Stop", "From Customer Alarm", "Batch Counter Alarm",
            "Top Label Low Alarm", "Right Label Low Alarm", "Inverter Fault Alarm", "Machine Error", "AutoAxis 1 Maximum Reached",
            "AutoAxis 2 Maximum Reached", "AutoAxis not Reached", "AutoAxis Homing", "AutoAxis 1 Move Position Error",
            "AutoAxis 2 Move Position Error", "Conveyor Stop",
        ];
        for (var i = 0; i < alarms.Length; i++)
        {
            items.Add(Item("Alarms", alarms[i], MachineItemKind.Alarm, i < 16 ? $"D100.{i:X}" : $"D101.{i - 16:X}"));
        }

        (string Address, string Name)[] inputs =
        [
            ("X0", "Pulse input (HSC235)"), ("X1", "HSC236"), ("X2", "HSC237"), ("X3", "HSC238"), ("X4", "Label product sensor"),
            ("X5", "Camera product sensor"), ("X6", "Reject sensor"), ("X7", "Label gap sensor"), ("X10", "Label end switch"),
            ("X11", "Start button"), ("X12", "Stop button"), ("X13", "Emergency stop"), ("X14", "Appc vertical home sensor"),
            ("X15", "Appc horizontal home sensor"), ("X16", "Centering horizontal home sensor"), ("X17", "Camera NG signal"),
            ("X20", "Camera OK signal"),
        ];
        items.AddRange(inputs.Select(input => Item("Inputs (X)", input.Name, MachineItemKind.Lamp, input.Address)));
        (string Address, string Name)[] outputs =
        [
            ("Y0", "Label dispense pulse"), ("Y1", "Appc vertical pulse"), ("Y2", "Appc horizontal pulse"), ("Y3", "Centering horizontal pulse"),
            ("Y4", "Appc vertical direction"), ("Y5", "Appc horizontal direction"), ("Y6", "Centering horizontal direction"),
            ("Y11", "Green tower light"), ("Y12", "Red tower light"), ("Y13", "Buzzer"), ("Y14", "Inverter run relay"),
            ("Y15", "Reject cylinder"), ("Y16", "Camera signal"),
        ];
        items.AddRange(outputs.Select(output => Item("Outputs (Y)", output.Name, MachineItemKind.Lamp, output.Address)));
        return items;
    }

    private static MachineItem Item(string group, string name, MachineItemKind kind, string address) =>
        new() { Group = group, Name = name, Kind = kind, Address = address };
}
