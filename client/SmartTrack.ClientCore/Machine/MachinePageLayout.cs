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

    /// <summary>The groups the bar offers, in profile order.</summary>
    public static IReadOnlyList<string> Choices(MachineProfile profile) => profile.Groups().Select(group => group.Group).ToList();

    /// <summary>The buttons of the alarm groups (ALARM RESET, BUZZER RESET), shown in the alarm strip.</summary>
    public static IReadOnlyList<MachineItem> AlarmButtons(MachineProfile profile) =>
        profile.Groups().Where(group => AlarmPanel(group.Items)).SelectMany(group => group.Items)
            .Where(item => item.Kind == MachineItemKind.Button).ToList();

    /// <summary>
    /// The group to show: a saved choice that is still a group of the profile, or All when All was chosen; otherwise
    /// (never chosen, or a group no longer in the profile) the first group, as an HMI opens on its main screen. All
    /// when the profile has fewer than two groups to choose from (the bar is hidden then).
    /// </summary>
    public static string Normalize(MachineProfile profile, string? choice)
    {
        var choices = Choices(profile);
        return choices.Count < 2 || choice == All ? All
            : choice is not null && choices.Contains(choice, StringComparer.Ordinal) ? choice
            : choices[0];
    }

    /// <summary>
    /// The groups shown on the left and on the right. All: values, switches and buttons on the left, alarms and lamps on
    /// the right. One group: that group alone, on the whole width.
    /// </summary>
    public static (IReadOnlyList<string> Left, IReadOnlyList<string> Right) Arrange(MachineProfile profile, string? choice)
    {
        var groups = profile.Groups();
        var chosen = Normalize(profile, choice);
        if (chosen == All)
        {
            bool Right(IReadOnlyList<MachineItem> items) => LampsOnly(items) || AlarmPanel(items);
            return (groups.Where(group => !Right(group.Items)).Select(group => group.Group).ToList(),
                groups.Where(group => Right(group.Items)).Select(group => group.Group).ToList());
        }

        return ([chosen], []);
    }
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
