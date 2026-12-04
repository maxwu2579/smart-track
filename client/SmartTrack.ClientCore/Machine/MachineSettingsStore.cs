using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// The Machine connection saved from Settings (source and MX Component logical station), in the client state folder
/// as machine-settings.json. It replaces the "Machine" startup configuration when present. Holds no write permission:
/// the Machine page reads only.
/// </summary>
public sealed class MachineSettingsStore(string directory)
{
    public const string FileName = "machine-settings.json";
    public const int MaxLogicalStation = 1023;

    private sealed record Stored(int Format, string Source, int LogicalStationNumber);

    public string FilePath { get; } = Path.Combine(directory, FileName);

    /// <summary>The saved settings applied over <paramref name="startup"/>, or <paramref name="startup"/> when none are saved or readable.</summary>
    public MachineOptions Load(MachineOptions startup)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath));
            if (stored is { Format: 1 } && Problem(stored.Source, stored.LogicalStationNumber) is null)
            {
                return new MachineOptions
                {
                    Source = stored.Source, LogicalStationNumber = stored.LogicalStationNumber, RefreshMilliseconds = startup.RefreshMilliseconds,
                };
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }

        return startup;
    }

    /// <summary>Null when saved, otherwise why not (for the operator).</summary>
    public string? Save(MachineOptions options)
    {
        if (Problem(options.Source, options.LogicalStationNumber) is { } problem)
        {
            return problem;
        }

        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(1, options.Source, options.LogicalStationNumber),
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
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

            return "The machine connection could not be saved in the client state folder.";
        }
    }

    public static string? Problem(string? source, int logicalStation) =>
        source switch
        {
            MachineOptions.Simulated => null,
            MachineOptions.MxComponent when logicalStation is >= 0 and <= MaxLogicalStation => null,
            MachineOptions.MxComponent => $"The logical station must be 0 to {MaxLogicalStation}.",
            _ => "Choose Simulated or MX Component.",
        };
}
