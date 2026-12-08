using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// Which groups of a machine profile the Machine page shows where. A bar on the page names every group, like the
/// screens of an HMI (MAIN, SETTING, SETTING 2, ALARMS…), then All; one group chosen takes the whole width. The page
/// opens on the first group until another is chosen. The active alarms and the buttons of the alarm groups (such as
/// ALARM RESET) are also in a strip under the bar, whatever is chosen, so an alarm is never out of sight.
/// </summary>
public static class MachinePageLayout
{
    /// <summary>The choice that shows every group.</summary>
    public const string All = "";

    /// <summary>Alarms, possibly with buttons (ALARM RESET, BUZZER RESET): their buttons are also in the alarm strip.</summary>
    public static bool AlarmPanel(IReadOnlyList<MachineItem> items) =>
        items.Any(item => item.Kind == MachineItemKind.Alarm) && items.All(item => item.Kind is MachineItemKind.Alarm or MachineItemKind.Button);

    public static bool LampsOnly(IReadOnlyList<MachineItem> items) =>
        items.Count > 0 && items.All(item => item.Kind is MachineItemKind.Alarm or MachineItemKind.Lamp);

    /// <summary>
    /// The tabs the bar offers, in profile order: a group, or the groups of one tab with their panels ("Auto axis /
    /// Vertical Axis", "Auto axis / Horizontal Axis" make the tab Auto axis). While editing, every group is a tab of its own.
    /// </summary>
    public static IReadOnlyList<string> Choices(MachineProfile profile, bool editing = false) =>
        profile.Groups().Select(group => editing ? group.Group : MachineProfile.TabOf(group.Group)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The groups a tab shows, in profile order (every group while editing: one).</summary>
    public static IReadOnlyList<string> GroupsOf(MachineProfile profile, string choice, bool editing = false) =>
        editing ? [choice] : profile.Groups().Select(group => group.Group).Where(group => MachineProfile.TabOf(group) == choice).ToList();

    /// <summary>The buttons of the alarm groups (ALARM RESET, BUZZER RESET), shown in the alarm strip.</summary>
    public static IReadOnlyList<MachineItem> AlarmButtons(MachineProfile profile) =>
        profile.Groups().Where(group => AlarmPanel(group.Items)).SelectMany(group => group.Items)
            .Where(item => item.Kind == MachineItemKind.Button).ToList();

    /// <summary>
    /// The group to show: a saved choice that is still a group of the profile, or All when All was chosen; otherwise
    /// (never chosen, or a group no longer in the profile) the first group, as an HMI opens on its main screen. All
    /// when the profile has fewer than two groups to choose from (the bar is hidden then).
    /// </summary>
    public static string Normalize(MachineProfile profile, string? choice, bool editing = false)
    {
        var choices = Choices(profile, editing);
        if (choices.Count < 2 || choice == All)
        {
            return All;
        }

        if (choice is null)
        {
            return choices[0];
        }

        if (choices.Contains(choice, StringComparer.Ordinal))
        {
            return choice;
        }

        // A group chosen while editing shows its tab; a tab chosen before editing, its first group.
        var tab = MachineProfile.TabOf(choice);
        return editing
            ? choices.FirstOrDefault(group => MachineProfile.TabOf(group) == tab) ?? choices[0]
            : choices.Contains(tab, StringComparer.Ordinal) ? tab : choices[0];
    }

    /// <summary>
    /// The groups shown on the left and on the right. All: values, switches and buttons on the left, alarms and lamps on
    /// the right. One tab: its groups (its panels, each framed), on the whole width.
    /// </summary>
    public static (IReadOnlyList<string> Left, IReadOnlyList<string> Right) Arrange(MachineProfile profile, string? choice, bool editing = false)
    {
        var groups = profile.Groups();
        var chosen = Normalize(profile, choice, editing);
        if (chosen == All)
        {
            bool Right(IReadOnlyList<MachineItem> items) => LampsOnly(items) || AlarmPanel(items);
            return (groups.Where(group => !Right(group.Items)).Select(group => group.Group).ToList(),
                groups.Where(group => Right(group.Items)).Select(group => group.Group).ToList());
        }

        return (GroupsOf(profile, chosen, editing), []);
    }

    /// <summary>
    /// The panels of one tab in rows: two side by side, like the framed boxes beside each other on an HMI screen
    /// (FUKA Main: MAIN MENU beside AUTO AXIS, the switches under them), in profile order; an odd last one alone, on the
    /// whole width. One per row when <paramref name="twoColumns"/> is false (a narrow window, All, or editing).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> Rows(IReadOnlyList<string> groups, bool twoColumns) =>
        twoColumns && groups.Count > 1
            ? groups.Chunk(2).Select(row => (IReadOnlyList<string>)row).ToList()
            : groups.Select(group => (IReadOnlyList<string>)[group]).ToList();

    /// <summary>Whether <paramref name="group"/> shares its row with another panel of its tab (it then has half the width).</summary>
    public static bool Paired(MachineProfile profile, string group, bool twoColumns) =>
        Rows(GroupsOf(profile, MachineProfile.TabOf(group)), twoColumns).Any(row => row.Count == 2 && row.Contains(group, StringComparer.Ordinal));
}

/// <summary>
/// The group last shown on the Machine page, per machine profile, on this computer (machine-page.json in the client
/// state folder; All is kept as ""). A view setting only: unreadable or missing means never chosen (null), and a
/// failed save is not an error.
/// </summary>
public sealed class MachinePageChoiceStore(string directory)
{
    public const string FileName = "machine-page.json";
    private const int MaxProfiles = 100;

    private sealed record Stored(int Format, Dictionary<string, string> Choices);

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public string? Load(string profileId)
    {
        try
        {
            return File.Exists(FilePath) && JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) is { Format: 1, Choices: { } choices }
                   && choices.TryGetValue(profileId, out var choice) && choice is not null
                ? choice
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(string profileId, string choice)
    {
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) is { Format: 1, Choices: { } saved })
            {
                foreach (var (key, value) in saved.Where(pair => pair.Value is not null).Take(MaxProfiles))
                {
                    choices[key] = value;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged file is written again with this choice only.
        }

        try
        {
            choices.Remove(profileId);
            if (choices.Count >= MaxProfiles)
            {
                choices.Remove(choices.Keys.First());
            }

            choices[profileId] = choice;

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(1, choices)));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Only a view setting: the page opens on the first group next time.
        }
    }
}
