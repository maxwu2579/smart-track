using System.Globalization;
using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>One recipe kept by Smart Track: its number, its name and a value (in shown units) per recipe field, by address.</summary>
public sealed record MachineRecipeEntry(int Number, string Name, IReadOnlyDictionary<string, double> Values)
{
    public string Title => $"{Number.ToString(CultureInfo.InvariantCulture)} · {Name}";
}

/// <summary>
/// Smart Track's own recipe table, for a machine run without its HMI (the HMI kept the recipes in its own memory). A
/// profile uses it when it has a Recipe row (the recipe number, FUKA D250) and Setting rows marked "In recipe": loading
/// a recipe writes those settings and the number in one go, then presses the Recipe row's trigger (FUKA: M207, MOVE ALL,
/// as the HMI's LOAD TO MAIN did, so the axes go to the recipe's positions). COPY keeps the machine's current values in
/// a recipe.
/// </summary>
public static class MachineRecipes
{
    public const int MinNumber = 1;
    public const int MaxNumber = 100;
    public const int MaxNameLength = 32;

    /// <summary>The recipe fields: the profile's Setting rows marked In recipe, one per address, in the profile's order.</summary>
    public static IReadOnlyList<MachineItem> Fields(MachineProfile profile) =>
        profile.Items.Where(item => item.InRecipe && !item.RecipeValue && item.Kind == MachineItemKind.Setting && MachineAddress.Parse(item.Address) is not null)
            .DistinctBy(item => MachineAddress.Parse(item.Address)!.Text).ToList();

    /// <summary>The row holding the recipe number (the profile's first Recipe row), or null.</summary>
    public static MachineItem? NumberRow(MachineProfile profile) => profile.Items.FirstOrDefault(item => item.Kind == MachineItemKind.Recipe && !item.RecipeValue);

    /// <summary>Whether recipes are Smart Track's (fields and a number row) rather than the HMI's (a number only).</summary>
    public static bool Kept(MachineProfile profile) => NumberRow(profile) is not null && Fields(profile).Count > 0;

    public static string? NameProblem(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "The name is empty."
        : name.Trim().Length > MaxNameLength ? $"The name has at most {MaxNameLength} characters."
        : name.Any(char.IsControl) ? "The name has an invisible character."
        : null;

    public static string? NumberProblem(int number) =>
        number is < MinNumber or > MaxNumber ? $"A recipe number is {MinNumber} to {MaxNumber}." : null;

    /// <summary>
    /// Writes the recipe to the machine: every field, the number, then the number row's trigger. Null with the reason when
    /// a value is missing or does not fit its row.
    /// </summary>
    public static (MachineCommand? Command, string? Problem) Load(MachineProfile profile, MachineRecipeEntry recipe)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(recipe);
        if (NumberRow(profile) is not { } numberRow || Fields(profile) is not { Count: > 0 } fields)
        {
            return (null, $"The profile \"{profile.Name}\" keeps no recipes in Smart Track.");
        }

        // A value the recipe does not have (a recipe made before it was kept) is left as it is on the machine.
        var writes = new List<(string Device, short Value)>();
        var missing = 0;
        foreach (var field in fields)
        {
            if (!recipe.Values.TryGetValue(Key(field), out var value))
            {
                missing++;
                continue;
            }

            var (command, problem) = MachineCommand.Set(field, value);
            if (command is null)
            {
                return (null, $"Recipe {recipe.Title}: {problem}");
            }

            writes.AddRange(command.Writes);
        }

        // The number as a plain register (no trigger, no bounds): the trigger is pressed once, after everything.
        var (number, numberProblem) = MachineCommand.Set(numberRow with { Trigger = "", Minimum = null, Maximum = null, Kind = MachineItemKind.Setting },
            recipe.Number);
        if (number is null)
        {
            return (null, numberProblem);
        }

        writes.AddRange(number.Writes);
        var expected = writes.ToList();
        var trigger = numberRow.Trigger.Length > 0 && MachineAddress.Parse(numberRow.Trigger) is { } pressed ? pressed.Text : null;
        var text = missing == 0 ? $"Load recipe {recipe.Title}" : $"Load recipe {recipe.Title} ({missing} values it does not keep left as they are)";
        return (new MachineCommand(text, MachineAddress.Parse(numberRow.Address)!.Text, "recipe", recipe.Number, null,
            writes, words => expected.All(write => words.TryGetValue(write.Device, out var read) && read == write.Value),
            writes.Select(write => write.Device).Distinct().ToList(), trigger), null);
    }

    /// <summary>The machine's current value of each field (shown units), as COPY keeps them; null when one was not read.</summary>
    public static IReadOnlyDictionary<string, double>? Current(MachineProfile profile, MachineReading reading)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var field in Fields(profile))
        {
            if (reading.Values.FirstOrDefault(value => value.Item.InRecipe && Key(value.Item) == Key(field))?.Number is not { } number)
            {
                return null;
            }

            values[Key(field)] = number;
        }

        return values;
    }

    /// <summary>The fields whose value on the machine is not the recipe's (to the row's decimals): changed since LOAD or COPY.</summary>
    public static IReadOnlyList<MachineItem> Changed(MachineProfile profile, MachineRecipeEntry recipe, MachineReading reading)
    {
        var changed = new List<MachineItem>();
        foreach (var field in Fields(profile))
        {
            var now = reading.Values.FirstOrDefault(value => value.Item.InRecipe && Key(value.Item) == Key(field))?.Number;
            if (now is null || !recipe.Values.TryGetValue(Key(field), out var kept))
            {
                continue;
            }

            // Within one step of the register (the scale) or half the last shown decimal: the same value.
            var tolerance = Math.Max(Math.Abs(field.Scale), 0.5 * Math.Pow(10, -field.Decimals)) * 1.01;
            if (Math.Abs(now.Value - kept) > tolerance)
            {
                changed.Add(field);
            }
        }

        return changed;
    }

    /// <summary>The key of a field's value in a recipe: its address as the profile writes it (D160).</summary>
    public static string Key(MachineItem field) => MachineAddress.Parse(field.Address)?.Text ?? field.Address.Trim().ToUpperInvariant();
}

/// <summary>
/// The recipes of each profile, in the client state folder (machine-recipes\&lt;profile id&gt;.json). A profile without a
/// file starts with its built-in recipes (FUKA without HMI: recipe 1 "FUKA" with the HMI's default values).
/// </summary>
public sealed class MachineRecipeStore(string directory)
{
    public const string FolderName = "machine-recipes";
    // 2 since 0.11.37: a recipe of format 1 (0.11.36) was given 0 for the values with no known default (axis speeds and
    // travels, system delays); those zeros are dropped when it is read, so LOAD TO MAIN does not write them.
    private const int Format = 2;

    private sealed record StoredRecipe(int Number, string Name, Dictionary<string, double> Values);

    private sealed record Stored(int Format, List<StoredRecipe> Recipes);

    public string Folder { get; } = Path.Combine(directory, FolderName);

    /// <summary>The recipes, by number. A file that cannot be read gives the built-in ones (and is not overwritten until a save).</summary>
    public IReadOnlyList<MachineRecipeEntry> List(MachineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        try
        {
            var path = PathOf(profile);
            if (path is not null && File.Exists(path))
            {
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path));
                if (stored is { Format: 1 or Format, Recipes: not null })
                {
                    var old = stored.Format == 1;
                    return stored.Recipes
                        .Where(recipe => MachineRecipes.NumberProblem(recipe.Number) is null && MachineRecipes.NameProblem(recipe.Name) is null)
                        .DistinctBy(recipe => recipe.Number).OrderBy(recipe => recipe.Number)
                        .Select(recipe => new MachineRecipeEntry(recipe.Number, recipe.Name.Trim(),
                            WithDefaults(profile, old ? WithoutGivenZeros(profile, recipe.Values) : recipe.Values)))
                        .ToList();
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }

        return BuiltInProfiles.Recipes(profile);
    }

    // The zeros 0.11.36 gave the values with no known default (not in the built-in recipe).
    private static Dictionary<string, double>? WithoutGivenZeros(MachineProfile profile, Dictionary<string, double>? values)
    {
        if (values is null || BuiltInProfiles.Recipes(profile).FirstOrDefault() is not { } builtIn)
        {
            return values;
        }

        return values.Where(pair => pair.Value != 0 || builtIn.Values.ContainsKey(pair.Key)).ToDictionary(StringComparer.Ordinal);
    }

    // A value the profile gained after the recipe was saved (FUKA without HMI: the label offset and Setting 3's
    // MECHANICAL SETTINGS, added in 0.11.34) starts at the built-in recipe's.
    private static Dictionary<string, double> WithDefaults(MachineProfile profile, Dictionary<string, double>? values)
    {
        var all = new Dictionary<string, double>(values ?? [], StringComparer.Ordinal);
        if (BuiltInProfiles.Recipes(profile).FirstOrDefault() is { } builtIn)
        {
            foreach (var (key, value) in builtIn.Values)
            {
                all.TryAdd(key, value);
            }
        }

        return all;
    }

    /// <summary>
    /// A copy of a profile (Copy, or the MACHINE page saved as a profile of your own) takes the recipes of the profile it
    /// came from, when it has none of its own yet.
    /// </summary>
    public void CopyTo(MachineProfile from, MachineProfile to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (PathOf(to) is { } path && !File.Exists(path) && List(from) is { Count: > 0 } recipes)
        {
            Save(to, recipes);
        }
    }

    /// <summary>Null when saved, otherwise why not.</summary>
    public string? Save(MachineProfile profile, IReadOnlyList<MachineRecipeEntry> recipes)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(recipes);
        if (recipes.Select(recipe => MachineRecipes.NumberProblem(recipe.Number) ?? MachineRecipes.NameProblem(recipe.Name)).FirstOrDefault(problem => problem is not null)
            is { } problem)
        {
            return problem;
        }

        if (recipes.Select(recipe => recipe.Number).Distinct().Count() != recipes.Count)
        {
            return "Two recipes have the same number.";
        }

        if (PathOf(profile) is not { } path)
        {
            return "This profile's recipes cannot be kept (its id is not a file name).";
        }

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Folder);
            var stored = new Stored(Format, recipes.OrderBy(recipe => recipe.Number)
                .Select(recipe => new StoredRecipe(recipe.Number, recipe.Name.Trim(), new Dictionary<string, double>(recipe.Values, StringComparer.Ordinal)))
                .ToList());
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            return "The recipes could not be saved in the client state folder.";
        }
    }

    private string? PathOf(MachineProfile profile) =>
        profile.Id.Length is > 0 and <= 80 && profile.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? Path.Combine(Folder, profile.Id + ".json")
            : null;
}
