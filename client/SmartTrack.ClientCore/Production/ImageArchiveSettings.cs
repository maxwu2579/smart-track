using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartTrack.ClientCore.Production;

/// <summary>Which camera pictures the image archive keeps.</summary>
public enum ImageArchiveScope
{
    /// <summary>Every picture paired with a scan result.</summary>
    All,

    /// <summary>Only the pictures of RED and NO_READ results (and of results whose decision never arrived).</summary>
    RejectsOnly,
}

/// <summary>
/// The image archive: a copy of each camera picture, kept with its scan (by Source event ID) so that a result can be
/// opened later with its picture. The camera's preview folder is only a mailbox (Smart Track deletes each picture once
/// read); the archive is a separate folder, cleaned by age and by size.
/// </summary>
/// <param name="RetentionDays">Pictures older than this many days are removed; null keeps them (only the size limit applies).</param>
/// <param name="MaxGigabytes">The archive is kept under this size by removing the oldest pictures; null means no size limit.</param>
public sealed record ImageArchiveSettings(bool Enabled, string Folder, ImageArchiveScope Scope, int? RetentionDays, int? MaxGigabytes)
{
    /// <summary>The periods offered in Settings (a custom number of days is also accepted).</summary>
    public static IReadOnlyList<int> RetentionChoices { get; } = [1, 3, 7, 15, 30];

    public const int DefaultRetentionDays = 7;
    public const int DefaultMaxGigabytes = 50;
    public const int MaxRetentionDays = 3650;
    public const int MaxGigabytesLimit = 100_000;
    public const string FolderName = "SmartTrackImageArchive";

    public static ImageArchiveSettings Default { get; } =
        new(true, DefaultFolder(), ImageArchiveScope.All, DefaultRetentionDays, DefaultMaxGigabytes);

    /// <summary>D:\SmartTrackImageArchive when this PC has a fixed D: drive, otherwise C:\SmartTrackImageArchive.</summary>
    public static string DefaultFolder()
    {
        try
        {
            var d = new DriveInfo("D");
            if (d.IsReady && d.DriveType == DriveType.Fixed)
            {
                return Path.Combine(@"D:\", FolderName);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // No D: drive: the system drive.
        }

        return Path.Combine(@"C:\", FolderName);
    }

    /// <summary>Why these settings cannot be used, or null. A folder must be a full path below a drive's root.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Folder))
        {
            return "Choose a folder for the pictures.";
        }

        string full;
        try
        {
            full = Path.GetFullPath(Folder);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "The folder is not a valid path.";
        }

        if (!Path.IsPathFullyQualified(Folder) || full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return "The folder must be a full path on a drive of this PC, for example D:\\" + FolderName + ".";
        }

        if (string.Equals(full.TrimEnd('\\'), Path.GetPathRoot(full)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return "Choose a folder, not the root of a drive (for example D:\\" + FolderName + ").";
        }

        if (RetentionDays is < 1 or > MaxRetentionDays)
        {
            return $"Keep pictures for 1 to {MaxRetentionDays} days.";
        }

        if (MaxGigabytes is < 1 or > MaxGigabytesLimit)
        {
            return $"The size limit is 1 to {MaxGigabytesLimit} GB.";
        }

        return null;
    }

    public long? MaxBytes => MaxGigabytes is { } gb ? gb * 1024L * 1024 * 1024 : null;
}

/// <summary>What was found in the saved image archive settings.</summary>
public sealed record LoadedImageArchiveSettings(ImageArchiveSettings Settings, bool Saved, string? Problem);

/// <summary>
/// The image archive settings saved from the window (image-archive.json in the client state folder). Missing means
/// the defaults; an unreadable file means the defaults too, with the problem shown in Settings. Written in one step.
/// </summary>
public sealed class ImageArchiveSettingsStore(string directory)
{
    public const string FileName = "image-archive.json";
    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record Stored(int Format, bool Enabled, string Folder, ImageArchiveScope Scope, int? RetentionDays, int? MaxGigabytes);

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public LoadedImageArchiveSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new(ImageArchiveSettings.Default, false, null);
            }

            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath), Json);
            if (stored is not { Format: Format } || stored.Folder is null || !Enum.IsDefined(stored.Scope))
            {
                return new(ImageArchiveSettings.Default, false, "The saved image archive settings are not readable; the defaults apply.");
            }

            var settings = new ImageArchiveSettings(stored.Enabled, stored.Folder, stored.Scope, stored.RetentionDays, stored.MaxGigabytes);
            return settings.Problem() is { } problem
                ? new(ImageArchiveSettings.Default, false, "The saved image archive settings are not usable (" + problem + "); the defaults apply.")
                : new(settings, true, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(ImageArchiveSettings.Default, false, "The saved image archive settings are not readable; the defaults apply.");
        }
    }

    /// <summary>Saves valid settings; returns why not otherwise.</summary>
    public string? Save(ImageArchiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Problem() is { } problem)
        {
            return problem;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new Stored(Format, settings.Enabled, Path.GetFullPath(settings.Folder), settings.Scope, settings.RetentionDays, settings.MaxGigabytes), Json));
            File.Move(temporary, FilePath, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "The settings could not be saved: " + exception.Message;
        }
    }
}
