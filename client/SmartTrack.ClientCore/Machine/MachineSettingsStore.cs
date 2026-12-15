using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// The Machine connection saved from Settings (source, MX Component logical station, the machine profile in use,
/// whether the Machine page may operate the machine, and the bottle counter that triggers the Camera), in the client state folder as machine-settings.json. It replaces the "Machine" startup
/// configuration when present. A file without the control setting (0.11.12/0.11.13) leaves operating off.
/// </summary>
public sealed class MachineSettingsStore(string directory)
{
    public const string FileName = "machine-settings.json";
    public const int MaxLogicalStation = 1023;

    private sealed record Stored(int Format, string Source, int LogicalStationNumber, bool ControlEnabled = false, string? ProfileId = null,
        bool RecipeFollowsProduct = false, string? RecipeDetail = null, string? BottleCounter = null, int? CameraAnswerMilliseconds = null,
        string? BottleNumber = null);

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
                    ControlEnabled = stored.ControlEnabled, ProfileId = stored.ProfileId ?? "",
                    RecipeFollowsProduct = stored.RecipeFollowsProduct,
                    RecipeDetail = stored.RecipeDetail is { Length: > 0 } detail ? detail : MachineOptions.DefaultRecipeDetail,
                    // A file from before the bottle counter (0.11.41 and older) keeps trigger mode off.
                    BottleCounter = stored.BottleCounter ?? "",
                    BottleCounterPollMilliseconds = startup.BottleCounterPollMilliseconds,
                    CameraAnswerMilliseconds = stored.CameraAnswerMilliseconds ?? startup.CameraAnswerMilliseconds,
                    BottleNumber = stored.BottleNumber ?? "",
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

        if (Production.BottleTriggerSettings.CounterProblem(options.BottleCounter) is { } counter)
        {
            return counter;
        }

        if (Production.BottleTriggerSettings.AnswerProblem(options.CameraAnswerMilliseconds) is { } answer)
        {
            return answer;
        }

        if (Production.BottleTriggerSettings.NumberProblem(options.BottleCounter, options.BottleNumber) is { } number)
        {
            return number;
        }

        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(1, options.Source, options.LogicalStationNumber, options.ControlEnabled, options.ProfileId,
                options.RecipeFollowsProduct, options.RecipeDetail,
                (options.BottleCounter ?? "").Trim().ToUpperInvariant(), options.CameraAnswerMilliseconds,
                (options.BottleNumber ?? "").Trim().ToUpperInvariant()),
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
