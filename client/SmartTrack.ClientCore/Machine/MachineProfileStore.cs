using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// The machine profiles of this PC: the built-in ones, and those saved from Settings › Machine link, one JSON file
/// each in the client state folder (machine-profiles\&lt;id&gt;.json). Built-in profiles are never written or deleted.
/// </summary>
public sealed partial class MachineProfileStore(string directory)
{
    public const string FolderName = "machine-profiles";
    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Stored(int Format, string Name, IReadOnlyList<MachineItem> Items);

    public string Folder { get; } = Path.Combine(directory, FolderName);

    /// <summary>The built-in profiles first, then the saved ones by name. A file that cannot be read is left out.</summary>
    public IReadOnlyList<MachineProfile> List()
    {
        var saved = new List<MachineProfile>();
        try
        {
            if (Directory.Exists(Folder))
            {
                foreach (var file in Directory.EnumerateFiles(Folder, "*.json"))
                {
                    if (Load(Path.GetFileNameWithoutExtension(file)) is { } profile)
                    {
                        saved.Add(profile);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return [.. BuiltInProfiles.All, .. saved.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The profile with this id; none chosen yet, the general template Auraplex; one no longer there, FUKA.</summary>
    public MachineProfile Find(string? id) =>
        BuiltInProfiles.All.FirstOrDefault(profile => profile.Id == id) ?? (id is { Length: > 0 } ? Load(id) ?? BuiltInProfiles.Fuka : BuiltInProfiles.Auraplex);

    private MachineProfile? Load(string id)
    {
        if (!IdPattern().IsMatch(id))
        {
            return null;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(Path.Combine(Folder, id + ".json")), Json);
            return stored is { Format: Format, Name: not null, Items: not null }
                ? new MachineProfile { Id = id, Name = stored.Name, Items = stored.Items }
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Null when saved, otherwise why not (every problem of the profile, or the file).</summary>
    public string? Save(MachineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.BuiltIn || BuiltInProfiles.All.Any(builtIn => builtIn.Id == profile.Id))
        {
            return "A built-in profile cannot be changed. Copy it, then change the copy.";
        }

        if (!IdPattern().IsMatch(profile.Id))
        {
            return "The profile has no valid id.";
        }

        if (profile.Problems() is { Count: > 0 } problems)
        {
            return string.Join(Environment.NewLine, problems.Take(12)) + (problems.Count > 12 ? $"{Environment.NewLine}… {problems.Count - 12} more." : "");
        }

        if (List().Any(other => other.Id != profile.Id && string.Equals(other.Name, profile.Name, StringComparison.CurrentCultureIgnoreCase)))
        {
            return $"Another profile is already named \"{profile.Name}\".";
        }

        var path = Path.Combine(Folder, profile.Id + ".json");
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(Format, profile.Name, profile.Items), Json));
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

            return "The profile could not be saved in the client state folder.";
        }
    }

    /// <summary>Null when deleted, otherwise why not.</summary>
    public string? Delete(string id)
    {
        if (BuiltInProfiles.All.Any(profile => profile.Id == id))
        {
            return "A built-in profile cannot be deleted.";
        }

        if (!IdPattern().IsMatch(id))
        {
            return "The profile has no valid id.";
        }

        try
        {
            File.Delete(Path.Combine(Folder, id + ".json"));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "The profile file could not be deleted.";
        }
    }

    public static string NewId() => "p-" + Guid.NewGuid().ToString("N");

    [GeneratedRegex("^p-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
