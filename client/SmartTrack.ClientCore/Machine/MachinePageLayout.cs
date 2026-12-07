using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// Which groups of a machine profile the Machine page shows where. A bar on the page names every group (and All): with
/// many groups the page would otherwise be screens long. Alarm groups (only alarms) are not in the bar: they are always
/// shown on the right, whatever is chosen, so an alarm is never out of sight.
/// </summary>
public static class MachinePageLayout
{
    /// <summary>The choice that shows every group, as before the bar.</summary>
    public const string All = "";

    public static bool AlarmsOnly(IReadOnlyList<MachineItem> items) => items.Count > 0 && items.All(item => item.Kind == MachineItemKind.Alarm);

    public static bool LampsOnly(IReadOnlyList<MachineItem> items) =>
        items.Count > 0 && items.All(item => item.Kind is MachineItemKind.Alarm or MachineItemKind.Lamp);

    /// <summary>The groups the bar offers, in profile order (the alarm groups are always shown).</summary>
    public static IReadOnlyList<string> Choices(MachineProfile profile) =>
        profile.Groups().Where(group => !AlarmsOnly(group.Items)).Select(group => group.Group).ToList();

    /// <summary>A saved choice that is still a group of the profile, otherwise <see cref="All"/>.</summary>
    public static string Normalize(MachineProfile profile, string? choice) =>
        choice is { Length: > 0 } && Choices(profile).Contains(choice, StringComparer.Ordinal) ? choice : All;

    /// <summary>
    /// The groups shown on the left and on the right. All: values, switches and buttons on the left, alarms and lamps on
    /// the right. One group: that group on the left, the alarm groups on the right.
    /// </summary>
    public static (IReadOnlyList<string> Left, IReadOnlyList<string> Right) Arrange(MachineProfile profile, string? choice)
    {
        var groups = profile.Groups();
        var chosen = Normalize(profile, choice);
        if (chosen == All)
        {
            return (groups.Where(group => !LampsOnly(group.Items)).Select(group => group.Group).ToList(),
                groups.Where(group => LampsOnly(group.Items)).Select(group => group.Group).ToList());
        }

        return ([chosen], groups.Where(group => AlarmsOnly(group.Items)).Select(group => group.Group).ToList());
    }
}

/// <summary>
/// The group last shown on the Machine page, per machine profile, on this computer (machine-page.json in the client
/// state folder). A view setting only: unreadable or missing means All, and a failed save is not an error.
/// </summary>
public sealed class MachinePageChoiceStore(string directory)
{
    public const string FileName = "machine-page.json";
    private const int MaxProfiles = 100;

    private sealed record Stored(int Format, Dictionary<string, string> Choices);

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public string Load(string profileId)
    {
        try
        {
            return File.Exists(FilePath) && JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) is { Format: 1, Choices: { } choices }
                   && choices.TryGetValue(profileId, out var choice) && choice is not null
                ? choice
                : MachinePageLayout.All;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return MachinePageLayout.All;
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
            if (choice == MachinePageLayout.All)
            {
                choices.Remove(profileId);
            }
            else
            {
                choices[profileId] = choice;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(1, choices)));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Only a view setting: the page shows All next time.
        }
    }
}
