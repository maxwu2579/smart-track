namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// The changes the Machine page's edit mode makes to a profile's rows: each takes the rows and returns new ones (the
/// rows themselves are records, never changed). A tab is a group (<see cref="MachineProfile.GroupOf"/>); its rows are
/// shown by kind (values, then switches and buttons, then alarms, then lamps), so moving a row up or down moves it among the rows of
/// its group shown the same way.
/// </summary>
public static class MachinePageEdit
{
    /// <summary>Where a row is shown in its section: 0 switches and buttons, 1 values, 2 alarms, 3 lamps.</summary>
    public static int Place(MachineItemKind kind) => kind switch
    {
        MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Hold => 0,
        MachineItemKind.Alarm => 2,
        MachineItemKind.Lamp => 3,
        _ => 1,
    };

    /// <summary>The groups in the order they are shown.</summary>
    public static IReadOnlyList<string> Groups(IReadOnlyList<MachineItem> items) =>
        items.Select(MachineProfile.GroupOf).Distinct(StringComparer.Ordinal).ToList();

    public static List<MachineItem> Replace(IReadOnlyList<MachineItem> items, MachineItem old, MachineItem replacement) =>
        items.Select(item => ReferenceEquals(item, old) ? replacement : item).ToList();

    /// <summary>
    /// A new row at the end of <paramref name="group"/>; for a new group, at the end of its tab (a new panel follows the
    /// tab's other panels), or of the list for a new tab.
    /// </summary>
    public static List<MachineItem> Add(IReadOnlyList<MachineItem> items, MachineItem added)
    {
        var list = items.ToList();
        var group = MachineProfile.GroupOf(added);
        var last = list.FindLastIndex(item => MachineProfile.GroupOf(item) == group);
        if (last < 0)
        {
            var tab = MachineProfile.TabOf(group);
            last = list.FindLastIndex(item => MachineProfile.TabOf(MachineProfile.GroupOf(item)) == tab);
        }

        list.Insert(last < 0 ? list.Count : last + 1, added);
        return list;
    }

    /// <summary>A copy of <paramref name="item"/> right after it.</summary>
    public static List<MachineItem> Duplicate(IReadOnlyList<MachineItem> items, MachineItem item, MachineItem copy)
    {
        var list = items.ToList();
        var index = list.FindIndex(other => ReferenceEquals(other, item));
        list.Insert(index < 0 ? list.Count : index + 1, copy);
        return list;
    }

    public static List<MachineItem> Remove(IReadOnlyList<MachineItem> items, MachineItem item) =>
        items.Where(other => !ReferenceEquals(other, item)).ToList();

    /// <summary>Swaps the row with the one shown before (-1) or after (+1) it in its section; unchanged at the end.</summary>
    public static List<MachineItem> Move(IReadOnlyList<MachineItem> items, MachineItem item, int direction)
    {
        var list = items.ToList();
        var index = list.FindIndex(other => ReferenceEquals(other, item));
        if (index < 0)
        {
            return list;
        }

        var group = MachineProfile.GroupOf(item);
        var place = Place(item.Kind);
        for (var other = index + Math.Sign(direction); other >= 0 && other < list.Count; other += Math.Sign(direction))
        {
            if (MachineProfile.GroupOf(list[other]) == group && Place(list[other].Kind) == place)
            {
                (list[index], list[other]) = (list[other], list[index]);
                break;
            }
        }

        return list;
    }

    public static bool CanMove(IReadOnlyList<MachineItem> items, MachineItem item, int direction) =>
        !Move(items, item, direction).SequenceEqual(items, ReferenceEqualityComparer.Instance);

    /// <summary>The row moved to the end of another group (a new one is added after the others).</summary>
    public static List<MachineItem> MoveTo(IReadOnlyList<MachineItem> items, MachineItem item, string group) =>
        Add(Remove(items, item), item with { Group = group });

    /// <summary>Every row of the group gets the new name.</summary>
    public static List<MachineItem> RenameGroup(IReadOnlyList<MachineItem> items, string group, string name) =>
        items.Select(item => MachineProfile.GroupOf(item) == group ? item with { Group = name } : item).ToList();

    public static List<MachineItem> RemoveGroup(IReadOnlyList<MachineItem> items, string group) =>
        items.Where(item => MachineProfile.GroupOf(item) != group).ToList();

    /// <summary>The group swapped with the one before (-1) or after (+1) it; the rows of each group keep their order.</summary>
    public static List<MachineItem> MoveGroup(IReadOnlyList<MachineItem> items, string group, int direction)
    {
        var groups = Groups(items).ToList();
        var index = groups.IndexOf(group);
        var other = index + Math.Sign(direction);
        if (index < 0 || other < 0 || other >= groups.Count)
        {
            return items.ToList();
        }

        (groups[index], groups[other]) = (groups[other], groups[index]);
        return groups.SelectMany(name => items.Where(item => MachineProfile.GroupOf(item) == name)).ToList();
    }

    /// <summary>Why a group name cannot be used, or null.</summary>
    public static string? GroupNameProblem(IReadOnlyList<MachineItem> items, string? name, string? renaming = null)
    {
        var trimmed = name?.Trim() ?? "";
        return trimmed.Length == 0 ? "The tab needs a name."
            : trimmed.Length > 64 || trimmed.Any(char.IsControl) ? "A tab name is at most 64 visible characters."
            : Groups(items).Any(group => group != renaming && string.Equals(group, trimmed, StringComparison.OrdinalIgnoreCase))
                ? $"There is already a tab \"{trimmed}\"."
            : null;
    }

    /// <summary>"name", or "name 2", "name 3"… when taken.</summary>
    public static string Unique(string name, IEnumerable<string> taken)
    {
        var used = new HashSet<string>(taken, StringComparer.CurrentCultureIgnoreCase);
        if (!used.Contains(name))
        {
            return name;
        }

        for (var i = 2; ; i++)
        {
            if (!used.Contains($"{name} {i}"))
            {
                return $"{name} {i}";
            }
        }
    }
}
