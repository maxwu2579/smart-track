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

    /// <summary>
    /// On only while held (M bit), like an HMI momentary button kept pressed: a jog. 1 when pressed; 0 when released, when
    /// the pointer leaves it, when the page or the window is left, and after <see cref="MachineMonitor.MaxHold"/> at most.
    /// </summary>
    Hold,
}

/// <summary>Where a number is shown besides its group: in the bar above the tabs, on every tab (left or right).</summary>
public enum MachineBarPlace
{
    None,

    /// <summary>On the left of the top bar (FUKA: the recipe).</summary>
    Left,

    /// <summary>On the right of the top bar, large (FUKA: the speed in PPM, as the HMI's MAIN shows it top right).</summary>
    Right,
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

    /// <summary>
    /// For a Button: a bit read to show what the press started, like an HMI button that reads another bit than it
    /// writes (FUKA: HOME writes M200 and shows "HOMING..." while M50 is on). While it is on, the button is green and
    /// shows its text for 1 (<see cref="Texts"/> "1=HOMING..."). Empty: none.
    /// </summary>
    public string Status { get; init; } = "";

    /// <summary>
    /// The password level needed to operate the row (<see cref="MachineLevels"/>: 0 USER1, no password … 7 SYSADMIN), as
    /// the HMI element's level.
    /// </summary>
    public int Level { get; init; }

    /// <summary>Also shown in the bar above the tabs, on every tab (a number only); None: only in its group.</summary>
    public MachineBarPlace Bar { get; init; }

    /// <summary>
    /// A Setting kept in Smart Track's recipes (<see cref="MachineRecipes"/>): loaded with a recipe, kept by COPY. Only
    /// for a machine without its HMI, whose recipes the HMI kept in its own memory.
    /// </summary>
    public bool InRecipe { get; init; }

    /// <summary>
    /// Shows and changes the value kept in the selected Smart Track recipe for <see cref="Address"/>, not the machine's
    /// (the HMI's recipe screens, RCP words): changed without the machine, sent by LOAD TO MAIN. A Recipe row with it is
    /// the recipe page's head: the recipe chosen, the recipe list, LOAD TO MAIN and COPY PARAMETER.
    /// </summary>
    public bool RecipeValue { get; init; }

    [JsonIgnore]
    public bool IsBit => Kind is MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Hold or MachineItemKind.Alarm or MachineItemKind.Lamp;

    [JsonIgnore]
    public bool Writes => Kind is MachineItemKind.Setting or MachineItemKind.Reset or MachineItemKind.Switch or MachineItemKind.Button
        or MachineItemKind.Recipe or MachineItemKind.Hold;

    /// <summary>
    /// The name with its panel, for messages and questions where the name alone could be any axis's: "Vertical Axis ›
    /// HOME" for HOME in the group "Auto axis / Vertical Axis"; the name alone outside a panel.
    /// </summary>
    [JsonIgnore]
    public string Title => MachineProfile.PanelOf(MachineProfile.GroupOf(this)) is { Length: > 0 } panel ? $"{panel} › {Name}" : Name;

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

        if (item.Level is < MachineLevels.Lowest or > MachineLevels.Top)
        {
            yield return $"the level must be 0 ({MachineLevels.Names[0]}) to 7 ({MachineLevels.Names[MachineLevels.Top]}).";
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
            case MachineItemKind.Setting or MachineItemKind.Reset or MachineItemKind.Recipe when !(address.IsWord && address.Device is "D" or "$M"):
                yield return $"a {item.Kind} needs a D register (like D100): it is written, and SD registers are not.";
                break;
            case MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Hold when address.Device != "M":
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

        if (item.Status.Length > 0)
        {
            if (item.Kind != MachineItemKind.Button)
            {
                yield return "only a Button has a status bit.";
            }
            else if (MachineAddress.Parse(item.Status) is not { } status || status.IsWord)
            {
                yield return $"the status \"{item.Status}\" must be a bit: M50, X10, Y5, SM400 or D100.3.";
            }
        }

        if (item.Bar != MachineBarPlace.None && (item.IsBit || !Enum.IsDefined(item.Bar)))
        {
            yield return "only a number (Value, Setting, Reset, Recipe) is shown in the top bar.";
        }

        if (item.InRecipe && item.Kind != MachineItemKind.Setting)
        {
            yield return "only a Setting is kept in a recipe.";
        }

        if (item.RecipeValue && item.Kind is not (MachineItemKind.Setting or MachineItemKind.Recipe))
        {
            yield return "only a Setting (a value of the recipe) or a Recipe row (the recipe page's head) shows the recipe.";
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

    /// <summary>Separates a tab from a panel in a group name: "Auto axis / Vertical Axis" is the panel Vertical Axis of the tab Auto axis.</summary>
    public const string PanelSeparator = " / ";

    /// <summary>The tab of a group: the part before " / ", or the whole name.</summary>
    public static string TabOf(string group)
    {
        var at = group.IndexOf(PanelSeparator, StringComparison.Ordinal);
        return at > 0 ? group[..at].Trim() : group;
    }

    /// <summary>The panel of a group inside its tab (a frame of its own, like a box on an HMI screen), or "" for none.</summary>
    public static string PanelOf(string group)
    {
        var at = group.IndexOf(PanelSeparator, StringComparison.Ordinal);
        return at > 0 ? group[(at + PanelSeparator.Length)..].Trim() : "";
    }

    public static string GroupOf(MachineItem item) =>
        item.Group.Trim() is { Length: > 0 } group ? group
        : item.Kind switch
        {
            MachineItemKind.Alarm => "Alarms",
            MachineItemKind.Lamp => "Signals",
            MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Hold => "Operate",
            MachineItemKind.Recipe => "Recipe",
            _ => "Values",
        };

    /// <summary>
    /// The 16-bit words one refresh reads: D registers (two for 32-bit values), bit devices as 16-bit blocks, and $M
    /// words (Smart Track's own memory, as the HMI's). Not the recipe's values.
    /// </summary>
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
            // A recipe's value is Smart Track's, not read from the PLC.
            if (item.RecipeValue)
            {
                continue;
            }

            if (item.Kind == MachineItemKind.Button && MachineAddress.Parse(item.Status) is { IsWord: false } status)
            {
                Add(status.Bit is not null ? status.WordName : status.BlockName);
            }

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
/// are read as the 16-bit block that holds them (M16..M31, X20..X37). $M400 is not in the PLC: a word of Smart Track's
/// own memory, like the HMI's $M (FUKA: Setting 3's MECHANICAL SETTINGS), kept on this computer.
/// </summary>
public sealed partial record MachineAddress(string Device, int Number, int? Bit)
{
    public const int MaxNumber = 32767;
    public const int MaxIo = 1023;

    /// <summary>A whole register (D or SD), not one of its bits.</summary>
    public bool IsWord => Device is "D" or "SD" or "$M" && Bit is null;

    /// <summary>A register (D or SD), whole or one of its bits.</summary>
    public bool IsRegister => Device is "D" or "SD" or "$M";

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
    public static bool IsRegisterName(string device) =>
        device.StartsWith('D') || device.StartsWith("SD", StringComparison.Ordinal) || device.StartsWith("$M", StringComparison.Ordinal);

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

    [GeneratedRegex(@"^(?<device>SM|SD|\$M|[DMXY])(?<number>0|[1-9][0-9]{0,4})(\.(?<bit>[0-9A-F]))?$", RegexOptions.CultureInvariant)]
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
            if (item.RecipeValue || MachineAddress.Parse(item.Address) is not { } address)
            {
                values.Add(new(item, null, null));
                continue;
            }

            if (item.IsBit)
            {
                // A button with a status bit shows that bit (HOMING...), not the bit it presses.
                if (item.Kind == MachineItemKind.Button && MachineAddress.Parse(item.Status) is { IsWord: false } status)
                {
                    address = status;
                }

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
    /// <summary>A hold of an M bit (a jog): 1 now, 0 when released (<see cref="MachineMonitor.HoldAsync"/>).</summary>
    public static MachineCommand Hold(MachineItem item) =>
        new($"{item.Title} (held)", AddressOf(item).Text, "hold", null, null, [(AddressOf(item).Text, 1)], null, []);

    /// <summary>A press of an M bit: 1, held, then 0.</summary>
    public static MachineCommand Press(MachineItem item) =>
        new($"{item.Title} (press)", AddressOf(item).Text, "press", null, AddressOf(item).Text, [], null, []);

    /// <summary>Turns an M bit on or off; checked afterwards.</summary>
    public static MachineCommand Switch(MachineItem item, bool on)
    {
        var address = AddressOf(item);
        var label = item.TextMap.TryGetValue(on ? 1 : 0, out var named) ? named : on ? "ON" : "OFF";
        return new($"{item.Title}: {label}", address.Text, on ? "on" : "off", null, null, [(address.Text, on ? (short)1 : (short)0)],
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
            return (null, $"{item.Title} must be between {item.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "…"} and "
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
            MachineItemKind.Reset => ($"Reset {item.Title}", "reset"),
            MachineItemKind.Recipe => ($"{item.Title}: load {shownText}", "recipe"),
            _ => ($"{item.Title} = {shownText}{(item.Unit.Length > 0 ? " " + item.Unit : "")}", "set"),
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
        if (MachineLock.Protected(address.WordName))
        {
            return (null, MachineLock.ProtectedProblem);
        }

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
    /// PLC program and laid out like the HMI's screens, the company's HMI template: a tab per screen (Main, Setting,
    /// Setting 2 for the customer's own weight check, Auto axis, Counters, IO list, System, Alarms with ALARM RESET and
    /// BUZZER RESET), each with the framed boxes of its screen side by side, titled like the screen (MAIN MENU, LABEL
    /// DISPENSE SETTING…). Scales are the HMI's: its gain, then its decimals as an implied decimal point (D164 shows
    /// raw × 0.558 / 10 mm). Motor speed, label length and label offset are kept by the HMI ($M210, $M220, $M200) and
    /// written by it to D160, D161 and D166: shown here, changed on the HMI (converted with the HMI's default roller,
    /// 207.4 mm and 3200 pulses). The machine lock date (D240..D242) is left out. The recipe table and the label length
    /// calibration stay on the HMI (in the HMI's own memory, which the PLC cannot read).
    /// </summary>
    public static MachineProfile Fuka { get; } = new()
    {
        Id = FukaId,
        Name = "FUKA MC3 labeller, with HMI (built in)",
        BuiltIn = true,
        Items = BuildFuka(hmi: true),
    };

    public const string FukaNoHmiId = "builtin-fuka-mc3-nohmi";

    /// <summary>
    /// The FUKA MC3 labeller run from Smart Track alone, without its HMI. Nothing then writes D160 and D161 but
    /// Smart Track, so the motor speed (m/min) and the label length (mm) are settings here, converted with the HMI's
    /// default roller (207.4 mm, 3200 pulses per turn). The label offset is left out: the HMI wrote it to D166, which
    /// the PLC program never reads. The HMI's recipe row (D251 and M231, loaded by the HMI's macro) is left out too.
    /// </summary>
    public static MachineProfile FukaNoHmi { get; } = new()
    {
        Id = FukaNoHmiId,
        Name = "FUKA MC3 labeller, no HMI (built in)",
        BuiltIn = true,
        Items = BuildFuka(hmi: false),
    };

    public const string AuraplexId = "builtin-auraplex";

    /// <summary>
    /// Auraplex: the company's general template for a labeller run from Smart Track alone, made from the FUKA MC3 without
    /// its HMI without Setting 2 (FUKA's own weight check): its tab and its values in the recipe are gone.
    /// </summary>
    public static MachineProfile Auraplex { get; } = new()
    {
        Id = AuraplexId,
        Name = "Auraplex (built in)",
        BuiltIn = true,
        Items = WithoutSetting2(BuildFuka(hmi: false)),
    };

    public static IReadOnlyList<MachineProfile> All { get; } = [Auraplex, Fuka, FukaNoHmi];

    private static List<MachineItem> WithoutSetting2(List<MachineItem> items)
    {
        var weight = items.Where(item => MachineProfile.TabOf(item.Group) == "Setting 2").Select(item => item.Address).ToHashSet(StringComparer.Ordinal);
        return items.Where(item => MachineProfile.TabOf(item.Group) != "Setting 2" && !(item.RecipeValue && weight.Contains(item.Address))).ToList();
    }

    private static List<MachineItem> BuildFuka(bool hmi)
    {
        // Encoder pulses (X0) to mm, as the HMI shows D164, D170 and D174.
        const double encoderMm = 0.0558;
        // Dispenser roller (the HMI's defaults): 207.4 mm per 3200 pulses; D160 is pulses per second.
        const double rollerMm = 207.4 / 3200;
        const string sep = MachineProfile.PanelSeparator;
        // With the HMI: the number of the recipe the HMI loaded. Without: Smart Track's recipes (RECIPE on the page) are
        // loaded here: the recipe's settings and D250, then M207 (MOVE ALL), as the HMI's LOAD TO MAIN did.
        MachineItem Recipe(string group) => hmi
            ? Item(group, "Recipe no.", MachineItemKind.Value, "D250") with { Bar = MachineBarPlace.Left }
            : Item(group, "Recipe", MachineItemKind.Recipe, "D250")
                with { Bar = MachineBarPlace.Left, Trigger = "M207", Minimum = MachineRecipes.MinNumber, Maximum = MachineRecipes.MaxNumber, Confirm = true, Level = 3 };
        MachineItem Dispense(string group) => Item(group, "DISPENSE", MachineItemKind.Button, "M410") with { Confirm = true };
        MachineItem Label(string group) => Item(group, "LABEL", MachineItemKind.Switch, "M400") with { Confirm = true };
        MachineItem ProductOffset(string group) =>
            Item(group, "Product offset", MachineItemKind.Setting, "D164") with { Scale = encoderMm, Decimals = 1, Unit = "mm", Minimum = 0, Maximum = 1000 };
        // The HMI's label offset, written to D166 (the FUKA PLC program does not read D166). Without the HMI: set here and
        // kept in the recipe, as on the HMI's recipe screen.
        MachineItem LabelOffset(string group) => hmi
            ? Item(group, "Label offset, set on HMI", MachineItemKind.Value, "D166") with { Scale = rollerMm, Decimals = 1, Unit = "mm" }
            : Item(group, "Label offset", MachineItemKind.Setting, "D166") with { Scale = rollerMm, Decimals = 1, Unit = "mm", Minimum = 0, Maximum = 1000, Level = 3 };
        // With the HMI: shown only (the HMI writes its own values to D160 and D161 all the time). Without: changed here.
        // D160 is 16-bit pulses per second: at most 32767, about 127 m/min; D161 at most about 2123 mm.
        MachineItem MotorSpeed(string group) => hmi
            ? Item(group, "Motor speed, set on HMI", MachineItemKind.Value, "D160") with { Scale = rollerMm * 60 / 1000, Decimals = 1, Unit = "m/min" }
            : Item(group, "Motor speed", MachineItemKind.Setting, "D160")
                with { Scale = rollerMm * 60 / 1000, Decimals = 2, Unit = "m/min", Minimum = 0, Maximum = 100, Level = 3 };
        MachineItem LabelLength(string group, string name) => hmi
            ? Item(group, name + ", set on HMI", MachineItemKind.Value, "D161") with { Scale = rollerMm, Decimals = 1, Unit = "mm" }
            : Item(group, name, MachineItemKind.Setting, "D161") with { Scale = rollerMm, Decimals = 1, Unit = "mm", Minimum = 0, Maximum = 2000, Level = 3 };

        // MAIN (HMI screen 1): MAIN MENU with the recipe, counters and offsets, AUTO AXIS beside it, the switches under them.
        const string mainMenu = "Main" + sep + "Main menu";
        const string mainAxis = "Main" + sep + "Auto axis";
        const string mainSwitches = "Main" + sep + "Label, reject and BTJD";
        var items = new List<MachineItem>
        {
            Recipe(mainMenu),
            // Auto load Recipe (PLC step 1004): D251 differs from D250 and M231 rises, so M230 is set; the HMI's macro then
            // loads recipe D251 from its own recipe table, moves the axes and sets D250.
            Item(mainMenu, "Recipe to load", MachineItemKind.Recipe, "D251") with { Trigger = "M231", Minimum = 1, Confirm = true },
            Item(mainMenu, "Product counter", MachineItemKind.Reset, "D130") with { Type = MachineDataType.Int32, Confirm = true },
            Item(mainMenu, "Label counter", MachineItemKind.Reset, "D132") with { Type = MachineDataType.Int32, Confirm = true },
            ProductOffset(mainMenu),
            LabelOffset(mainMenu),
            // Products per minute (PLC step 402: 6000 ÷ the cycle time D10), top right on the HMI's MAIN: on every tab here.
            Item(mainMenu, "Speed", MachineItemKind.Value, "D12") with { Unit = "PPM", Bar = MachineBarPlace.Right },
            // NG Function: on a camera NG, reject the product (M420 off) or stop the machine (on; PLC step 343).
            Item(mainMenu, "NG function", MachineItemKind.Switch, "M420") with { Confirm = true, Texts = "0=Reject product;1=Stop machine" },
            Item(mainMenu, "Running", MachineItemKind.Lamp, "M12"),
            Item(mainMenu, "Machine OK", MachineItemKind.Lamp, "M11"),

            // HOME ALL / MOVE ALL: rising edge of M208 / M207 (PLC steps 953 and 974), while the machine is OK.
            // The HMI buttons show HOMING... / MOVING... while the PLC does it (M70 / M71).
            Item(mainAxis, "HOME ALL", MachineItemKind.Button, "M208") with { Confirm = true, Status = "M70", Texts = "1=HOMING..." },
            Item(mainAxis, "MOVE ALL", MachineItemKind.Button, "M207") with { Confirm = true, Status = "M71", Texts = "1=MOVING..." },
            Item(mainAxis, "Axes homing", MachineItemKind.Lamp, "M116"),
            Item(mainAxis, "Axes not reached", MachineItemKind.Lamp, "M115"),

            // LABEL: dispense a label at each product (X4) while on, and count (PLC steps 144..369); DISPENSE one by hand.
            // REJECT: the reject cylinder Y15 at a camera NG or a weight NG (steps 549..677); FORCED ON pushes it out.
            // BTJD: the centering belt's inverter Y14 while the machine runs (step 349); FORCED ON runs it anyway.
            Dispense(mainSwitches),
            Label(mainSwitches),
            Item(mainSwitches, "REJECT FORCED ON", MachineItemKind.Switch, "M431") with { Confirm = true },
            Item(mainSwitches, "REJECT", MachineItemKind.Switch, "M430") with { Confirm = true },
            Item(mainSwitches, "BTJD FORCED ON", MachineItemKind.Switch, "M414") with { Confirm = true },
            Item(mainSwitches, "BTJD", MachineItemKind.Switch, "M404") with { Confirm = true },
        };

        // SETTING (HMI screen 6, LABEL DISPENSE SETTING): the dispense values on the left, reject and camera on the right.
        const string dispense = "Setting" + sep + "Label dispense setting";
        const string reject = "Setting" + sep + "Reject and camera";
        items.AddRange(
        [
            ProductOffset(dispense),
            LabelOffset(dispense),
            MotorSpeed(dispense),
            LabelLength(dispense, "Label length"),
            Item(dispense, "Acceleration", MachineItemKind.Setting, "D134") with { Scale = 0.001, Decimals = 3, Unit = "s", Minimum = 0, Maximum = 10 },
            Item(dispense, "Next cycle delay", MachineItemKind.Setting, "D168") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 100 },
            Item(reject, "Reject delay on", MachineItemKind.Setting, "D170") with { Scale = encoderMm, Decimals = 1, Unit = "mm", Minimum = 0, Maximum = 1000 },
            Item(reject, "Reject delay off", MachineItemKind.Setting, "D172") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 300 },
            Item(reject, "Camera delay on", MachineItemKind.Setting, "D174") with { Scale = encoderMm, Decimals = 1, Unit = "mm", Minimum = 0, Maximum = 1000 },
            // HMI Setting1 "CHECK": Y16 triggers the camera once while M415 is on (PLC step 527).
            Item(reject, "CAMERA CHECK", MachineItemKind.Button, "M415") with { Confirm = true },
            Dispense(reject),
            Label(reject),
        ]);

        // SETTING 2 (HMI screen 7, WEIGHT SETTING): this customer's own weight check (PLC steps 1008..1056).
        const string weightSetting = "Setting 2" + sep + "Weight setting";
        const string weight = "Setting 2" + sep + "Weight";
        items.AddRange(
        [
            Item(weightSetting, "Weight target", MachineItemKind.Setting, "D234") with { Type = MachineDataType.Float, Decimals = 1, Minimum = 0, Maximum = 100 },
            Item(weightSetting, "Weight offset", MachineItemKind.Setting, "D232") with { Type = MachineDataType.Float, Decimals = 1, Minimum = 0, Maximum = 100 },
            Item(weightSetting, "Weight detection time", MachineItemKind.Setting, "D238") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 600 },
            Item(weightSetting, "Cylinder delay off", MachineItemKind.Setting, "D239") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 600 },
            Item(weight, "Weight", MachineItemKind.Value, "D236") with { Type = MachineDataType.Float, Decimals = 1 },
            Item(weight, "ZERO", MachineItemKind.Button, "M416") with { Confirm = true },
            Item(weight, "Cylinder", MachineItemKind.Switch, "M412") with { Confirm = true },
        ]);

        // AUTO AXIS (HMI screens 40..43), laid out as the HMI: a framed panel per axis (its state, HOME, MOVE TO POS., the
        // two jogs, MOVE SPEED, MOVE DISTANCE, and the position between the home sensor and the at-maximum lamps), two side
        // by side, the MAX AXIS SETTING screen, and HOME ALL, MOVE ALL, SAVE AXIS TO RECIPE, HOMING SPEED and JOG SPEED
        // in the bar along the bottom.
        // Pulses as the HMI shows them, raw × 0.0781 / 100 (mm, mm/s), all 32-bit. HOME and MOVE TO POS. are rising edges
        // of M200/M201/M205 and M202/M203/M204 (PLC steps 680..901: DSZR at the homing speed, DRVA to the move distance at
        // the move speed). The jogs are held (HMI momentary buttons): DRVI at the jog speed D268 while the bit is on (PLC
        // steps 699..711, 786..798, 874..886), only while the axis is not homing or moving; toward home (vertical up,
        // horizontal front, centering open) it stops at the home sensor (X14..X16), away from it at the maximum (M30..M32).
        const double axisMm = 0.000781;
        MachineItem Axis(string group, string name, string address, double maximum, string unit) =>
            Item(group, name, MachineItemKind.Setting, address)
                with { Type = MachineDataType.Int32, Scale = axisMm, Decimals = 2, Unit = unit, Minimum = 0, Maximum = maximum };
        const string axisStates = "0=Axis position reached;1=Axis homed;2=Axis homing;3=Axis moving to position;4=Axis jogging;5=Axis stopped;"
            + "6=Axis moving to offset;7=Axis offset reached";
        (string Panel, int Position, int State, string Home, string Move, string Toward, string TowardBit, string Away, string AwayBit,
            int Speed, int Distance, string Sensor, string Limit, string Homing, string Moving)[] axes =
        [
            ("Vertical Axis", 20, 45, "M200", "M202", "Jog Up", "M61", "Jog Down", "M60", 260, 262, "X14", "M30", "M50", "M55"),
            ("Horizontal Axis", 30, 46, "M201", "M203", "Jog Back", "M63", "Jog Front", "M62", 270, 272, "X15", "M31", "M51", "M56"),
            ("Centering Horizontal Axis", 50, 47, "M205", "M204", "Jog Open", "M65", "Jog Close", "M64", 280, 282, "X16", "M32", "M52", "M57"),
        ];
        foreach (var axis in axes)
        {
            var group = "Auto axis" + sep + axis.Panel;
            // HOMING... / MOVING... while the PLC does it, as the HMI buttons (they read M50..M52 / M55..M57).
            items.Add(Item(group, "HOME", MachineItemKind.Button, axis.Home) with { Confirm = true, Status = axis.Homing, Texts = "1=HOMING..." });
            items.Add(Item(group, "MOVE TO POS.", MachineItemKind.Button, axis.Move)
                with { Confirm = true, Status = axis.Moving, Texts = "1=MOVING..." });
            items.Add(Item(group, axis.Toward, MachineItemKind.Hold, axis.TowardBit));
            items.Add(Item(group, axis.Away, MachineItemKind.Hold, axis.AwayBit));
            items.Add(Item(group, "State", MachineItemKind.Value, $"D{axis.State}") with { Texts = axisStates });
            items.Add(Axis(group, "MOVE SPEED", $"D{axis.Speed}", 10, "mm/s"));
            items.Add(Axis(group, "MOVE DISTANCE", $"D{axis.Distance}", 400, "mm"));
            items.Add(Item(group, "Position", MachineItemKind.Value, $"D{axis.Position}")
                with { Type = MachineDataType.Int32, Scale = axisMm, Decimals = 2, Unit = "mm" });
            // The lamps at the two ends of the HMI's position bar: the home sensor, and at or beyond the maximum (M30..M32,
            // PLC steps 43..56: the axis then only moves back).
            items.Add(Item(group, "Home sensor", MachineItemKind.Lamp, axis.Sensor));
            items.Add(Item(group, "At maximum", MachineItemKind.Lamp, axis.Limit));
        }

        // MAX AXIS SETTING (screen 42): beyond it, alarms "AutoAxis 1/2 Maximum Reached" (PLC steps 43..55).
        const string maximums = "Auto axis" + sep + "Max axis setting";
        const string allAxes = "Auto axis" + sep + "All axes";
        items.Add(Axis(maximums, "Appc Vert Max Move", "D200", 500, "mm"));
        items.Add(Axis(maximums, "Appc Horiz Max Move", "D202", 500, "mm"));
        items.Add(Axis(maximums, "Centering Horiz Max Move", "D204", 500, "mm"));
        items.Add(Item(allAxes, "HOME ALL", MachineItemKind.Button, "M208") with { Confirm = true, Status = "M70", Texts = "1=HOMING..." });
        items.Add(Item(allAxes, "MOVE ALL", MachineItemKind.Button, "M207") with { Confirm = true, Status = "M71", Texts = "1=MOVING..." });
        // "SAVE AXIS TO RECIPE" (PLC step 941): copies the three positions into the move distances (D262, D272, D282);
        // the recipe itself is then saved on the HMI.
        items.Add(Item(allAxes, "SAVE AXIS TO RECIPE", MachineItemKind.Button, "M206") with { Confirm = true });
        items.Add(Axis(allAxes, "HOMING SPEED", "D266", 10, "mm/s"));
        items.Add(Axis(allAxes, "JOG SPEED", "D268", 10, "mm/s"));

        // COUNTERS (HMI screen 34, TOTAL COUNTER DATA & INVERTER SETTING): the totals (32-bit; the HMI's reset macros write
        // 0 to both words) and the inverter analog output (0-10 V, SD6180 = D221 at PLC step 1003), raw × 0.0782 / 10.
        const string totals = "Counters" + sep + "Total counter data & inverter setting";
        items.Add(Item(totals, "Total products", MachineItemKind.Reset, "D140") with { Type = MachineDataType.Int32, Confirm = true });
        items.Add(Item(totals, "Total labels", MachineItemKind.Reset, "D142") with { Type = MachineDataType.Int32, Confirm = true });
        items.Add(Item(totals, "BTJD speed", MachineItemKind.Setting, "D221") with { Scale = 0.00782, Decimals = 1, Minimum = 0, Maximum = 30 });

        // IO LIST (HMI screen 32): the inputs beside the outputs.
        const string ioInputs = "IO list" + sep + "Inputs (X)";
        const string ioOutputs = "IO list" + sep + "Outputs (Y)";
        (string Address, string Name)[] inputs =
        [
            ("X0", "Pulse input (HSC235)"), ("X1", "HSC236"), ("X2", "HSC237"), ("X3", "HSC238"), ("X4", "Label product sensor"),
            ("X5", "Camera product sensor"), ("X6", "Reject sensor"), ("X7", "Label gap sensor"), ("X10", "Label end switch"),
            ("X11", "Start button"), ("X12", "Stop button"), ("X13", "Emergency stop"), ("X14", "Appc vertical home sensor"),
            ("X15", "Appc horizontal home sensor"), ("X16", "Centering horizontal home sensor"), ("X17", "Camera NG signal"),
            ("X20", "Camera OK signal"),
        ];
        items.AddRange(inputs.Select(input => Item(ioInputs, input.Name, MachineItemKind.Lamp, input.Address)));
        (string Address, string Name)[] outputs =
        [
            ("Y0", "Label dispense pulse"), ("Y1", "Appc vertical pulse"), ("Y2", "Appc horizontal pulse"), ("Y3", "Centering horizontal pulse"),
            ("Y4", "Appc vertical direction"), ("Y5", "Appc horizontal direction"), ("Y6", "Centering horizontal direction"),
            ("Y7", "Weight check cylinder"), ("Y10", "Spare output"), ("Y11", "Green tower light"), ("Y12", "Red tower light"),
            ("Y13", "Buzzer"), ("Y14", "Inverter run relay"), ("Y15", "Reject cylinder"), ("Y16", "Camera signal"),
        ];
        items.AddRange(outputs.Select(output => Item(ioOutputs, output.Name, MachineItemKind.Lamp, output.Address)));

        // SYSTEM (HMI screens 36, 37 and 39): SYSTEM SETTING with the system counters (32-bit) and the delays, beside
        // DISPENSER ROLLER SETTING (the values the HMI sent, and the load cell's factor). The machine lock date is not shown.
        const string system = "System" + sep + "System setting";
        const string roller = "System" + sep + "Dispenser roller setting";
        items.Add(Item(system, "System products", MachineItemKind.Reset, "D150") with { Type = MachineDataType.Int32, Confirm = true });
        items.Add(Item(system, "System labels", MachineItemKind.Reset, "D152") with { Type = MachineDataType.Int32, Confirm = true });
        items.Add(Item(system, "Buzzer delay off", MachineItemKind.Setting, "D192") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 300 });
        items.Add(Item(system, "Gap detect alarm delay on", MachineItemKind.Setting, "D190") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 600 });
        items.Add(Item(system, "Camera delay off", MachineItemKind.Setting, "D355") with { Scale = 0.01, Decimals = 2, Unit = "s", Minimum = 0, Maximum = 600 });
        items.Add(LabelOffset(roller));
        items.Add(MotorSpeed(roller));
        items.Add(LabelLength(roller, "Max label length"));
        // DISPENSER ROLLER SETTING's "Weight Adjust": the load cell's factor (PLC step 1031, D227 = input × D400).
        items.Add(Item(roller, "Weight adjust", MachineItemKind.Setting, "D400") with { Type = MachineDataType.Float, Decimals = 0, Minimum = 0, Maximum = 200 });

        // ALARMS, with the HMI's bottom-bar ALARM RESET and BUZZER RESET: always shown beside the chosen screen.
        items.Add(Item("Alarms", "ALARM RESET", MachineItemKind.Button, "M300"));
        items.Add(Item("Alarms", "BUZZER RESET", MachineItemKind.Button, "M301"));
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

        // The HMI's password levels (each element's level, or the level of the button leading to its screen): the axis
        // speeds and distances USER2; Setting, Setting 2 and loading a recipe SUPERVISOR; the total counters' reset and
        // the axis maximums ADMIN; the system screens and the system counters' reset SYSADMIN. The rest USER1.
        var levels = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["D260"] = 1, ["D262"] = 1, ["D270"] = 1, ["D272"] = 1, ["D280"] = 1, ["D282"] = 1, ["D266"] = 1, ["D268"] = 1,
            ["D134"] = 3, ["D168"] = 3, ["D170"] = 3, ["D172"] = 3, ["D174"] = 3,
            ["D232"] = 3, ["D234"] = 3, ["D238"] = 3, ["D239"] = 3, ["D251"] = 3,
            ["D140"] = 5, ["D142"] = 5, ["D200"] = 5, ["D202"] = 5, ["D204"] = 5,
            ["D150"] = 7, ["D152"] = 7, ["D190"] = 7, ["D192"] = 7, ["D355"] = 7, ["D400"] = 7,
        };
        // Without the HMI, the HMI's screens that lived in its own memory come here too:
        // - SETTING 3, MECHANICAL SETTINGS (HMI screen 8): 1A..5F in $M400..$M429, kept by Smart Track ($M) like the HMI,
        //   five columns of six as on the screen;
        // - the recipe screens LABEL DISPENSER and CATCHER DEVICE (HMI screens 11 and 12): the values kept in the chosen
        //   recipe, changed without the machine, with RECIPE, the recipe list, LOAD TO MAIN and COPY PARAMETER (the
        //   HMI's RECIPE LIST, screen 10, and its two buttons).
        // The HMI's LOAD TO MAIN wrote both screens' settings and Setting 3 ($M400..), then pressed MOVE ALL; COPY
        // PARAMETER kept them in the recipe: they are the settings "In recipe".
        if (!hmi)
        {
            items.RemoveAll(item => item.Address is "D251");
            // Every yellow box of the machine is kept in a recipe (the whole setting of the machine), not only the HMI's
            // two recipe screens.
            items = items.Select(item => item.Kind == MachineItemKind.Setting && MachineAddress.Parse(item.Address) is { } address
                                         && !MachineLock.Protected(address.WordName) ? item with { InRecipe = true } : item)
                .ToList();
            const string mechanical = "Setting 3" + sep + "Mechanical settings";
            var setting3 = (from column in Enumerable.Range(0, 5)
                            from row in Enumerable.Range(0, 6)
                            select Item(mechanical, $"{column + 1}{(char)('A' + row)}", MachineItemKind.Setting, $"$M{400 + column * 6 + row}")
                                with { Minimum = -9999, Maximum = 9999, InRecipe = true, Level = 3 }).ToList();
            const string page1 = "Recipe" + sep + "Label dispenser";
            const string page2 = "Recipe" + sep + "Catcher device";
            var live = items.Concat(setting3).Where(item => item.InRecipe).DistinctBy(item => item.Address).ToDictionary(item => item.Address, StringComparer.Ordinal);
            const string page3 = "Recipe" + sep + "Auto axis";
            const string page4 = "Recipe" + sep + "System";
            const string page5 = "Recipe" + sep + "Mechanical settings";
            MachineItem Kept(string group, string name, string address) =>
                live[address] with { Group = group, Name = name, RecipeValue = true, InRecipe = false, Bar = MachineBarPlace.None, Trigger = "", Level = 3 };
            var recipe = new List<MachineItem>
            {
                Item("Recipe" + sep + "Recipe list", "Recipe", MachineItemKind.Recipe, "D250")
                    with { RecipeValue = true, Minimum = MachineRecipes.MinNumber, Maximum = MachineRecipes.MaxNumber, Level = 3 },
                Kept(page1, "Product offset", "D164"),
                Kept(page1, "Label offset", "D166"),
                Kept(page1, "Motor speed", "D160"),
                Kept(page1, "Label length", "D161"),
                Kept(page1, "Acceleration", "D134"),
                Kept(page1, "Next cycle delay", "D168"),
                Kept(page1, "Reject delay on", "D170"),
                Kept(page1, "Reject delay off", "D172"),
                Kept(page1, "Camera delay on", "D174"),
                Kept(page2, "Appc vertical position", "D262"),
                Kept(page2, "Appc horizontal position", "D272"),
                Kept(page2, "Centering horizontal position", "D282"),
                Kept(page2, "Weight target", "D234"),
                Kept(page2, "Weight offset", "D232"),
                Kept(page2, "Weight detection time", "D238"),
                Kept(page2, "Cylinder delay off", "D239"),
                Kept(page3, "Appc vertical move speed", "D260"),
                Kept(page3, "Appc horizontal move speed", "D270"),
                Kept(page3, "Centering horizontal move speed", "D280"),
                Kept(page3, "Appc vertical max move", "D200"),
                Kept(page3, "Appc horizontal max move", "D202"),
                Kept(page3, "Centering horizontal max move", "D204"),
                Kept(page3, "Homing speed", "D266"),
                Kept(page3, "Jog speed", "D268"),
                Kept(page4, "Buzzer delay off", "D192"),
                Kept(page4, "Gap detect alarm delay on", "D190"),
                Kept(page4, "Camera delay off", "D355"),
                Kept(page4, "Weight adjust", "D400"),
                Kept(page4, "BTJD speed", "D221"),
            };
            recipe.AddRange(setting3.Select(item => Kept(page5, item.Name, item.Address)));
            var after = items.FindLastIndex(item => MachineProfile.TabOf(item.Group) == "Setting 2") + 1;
            items.InsertRange(after, [.. setting3, .. recipe]);
        }

        return items.Select(item => item.Writes && levels.TryGetValue(item.Address, out var level) ? item with { Level = level } : item).ToList();
    }

    // The HMI's recipe screens: LABEL DISPENSER (product offset, label offset, motor speed, label length, acceleration,
    // next cycle delay, reject delays, camera delay) and CATCHER DEVICE (the three axis positions, the weight settings).
    // A property, not a field: the profiles above are built before the fields below them are set.
    private static HashSet<string> RecipeFields => new(StringComparer.Ordinal)
    {
        "D164", "D166", "D160", "D161", "D134", "D168", "D170", "D172", "D174", "D262", "D272", "D282", "D234", "D232", "D238", "D239",
    };

    /// <summary>
    /// A profile's recipes before any were saved: FUKA without HMI starts with recipe 1 "FUKA" holding the HMI's default
    /// values (its start-up macro: 1 mm label offset, 20 m/min, 100 mm labels, 0.030 s acceleration; the rest 0, the
    /// MECHANICAL SETTINGS of Setting 3 too), to be replaced by COPY at the machine. Other profiles start with none.
    /// </summary>
    public static IReadOnlyList<MachineRecipeEntry> Recipes(MachineProfile profile)
    {
        if (profile.Id is not (FukaNoHmiId or AuraplexId))
        {
            return [];
        }

        // Only values with a known default: the HMI's (its start macro: label offset 1.0 mm, 20 m/min, 100 mm, 30 ms),
        // 0 for the rest of its two recipe screens and Setting 3. The others (axis speeds and travels, system delays) are
        // left out: LOAD TO MAIN leaves them as they are on the machine until a recipe keeps them (SAVE TO RECIPE).
        var known = RecipeFields;
        var values = MachineRecipes.Fields(profile).Where(field => known.Contains(field.Address) || field.Address.StartsWith("$M", StringComparison.Ordinal))
            .ToDictionary(MachineRecipes.Key, field => field.Address switch
            {
                "D166" => 1.0,
                "D160" => 20.0,
                "D161" => 100.0,
                "D134" => 0.03,
                _ => 0.0,
            }, StringComparer.Ordinal);
        return [new MachineRecipeEntry(1, profile.Id == AuraplexId ? "AURAPLEX" : "FUKA", values)];
    }

    private static MachineItem Item(string group, string name, MachineItemKind kind, string address) =>
        new() { Group = group, Name = name, Kind = kind, Address = address };
}
