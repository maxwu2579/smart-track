using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Production;

/// <summary>What was found in the saved Camera settings.</summary>
public enum SavedCameraSettingsState
{
    /// <summary>Nothing saved yet: the startup configuration alone applies (FakeCamera by default).</summary>
    None,
    Loaded,

    /// <summary>The file exists but cannot be read or is not valid. Nothing is assumed from it.</summary>
    Unreadable,
}

public sealed record SavedCameraSettings(SavedCameraSettingsState State, CameraConnectionSettings? Settings, string? Problem)
{
    public static SavedCameraSettings Nothing { get; } = new(SavedCameraSettingsState.None, null, null);
}

/// <summary>
/// The Camera settings saved from the window, in the client's own state folder
/// (the folder owned by <see cref="StateDirectoryLock"/>, beside the record of
/// unsettled profile saves). Never in a tracked repository file.
///
/// The file holds the mode, the address and the port only. It can never hold the
/// real-device approval: a file with any other content, the approval included,
/// is unreadable and nothing in it is used. Written in one step (temporary file,
/// flushed, then replaced), like the profile-save record.
/// </summary>
public sealed class CameraSettingsStore
{
    public const string FileName = "camera-settings.json";
    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly IStateFileSystem _files;

    public CameraSettingsStore(StateDirectoryLock owner, IStateFileSystem? files = null)
        : this(Path.Combine(owner?.Directory ?? throw new ArgumentNullException(nameof(owner)), FileName), files)
    {
    }

    /// <summary>For tests: a store on a given file path.</summary>
    public CameraSettingsStore(string filePath, IStateFileSystem? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = filePath;
        _files = files ?? StateFileSystem.Instance;
    }

    public string FilePath { get; }

    public SavedCameraSettings Load()
    {
        string text;
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            _files.CreateDirectory(directory);
            _files.VerifyDirectory(directory);
            try
            {
                using var stream = _files.OpenRead(FilePath);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            catch (FileNotFoundException)
            {
                return SavedCameraSettings.Nothing;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return Unreadable(ex);
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoredFile>(text, Json);
            if (stored is not { Format: Format, Mode: not null, Host: not null })
            {
                throw new InvalidDataException("unknown format");
            }

            var portText = stored.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            if (CameraConnectionSettings.Validate(stored.Mode, stored.Host, portText, out var settings).Count > 0)
            {
                throw new InvalidDataException("invalid values");
            }

            return new SavedCameraSettings(SavedCameraSettingsState.Loaded, settings, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
        {
            return Unreadable(ex);
        }
    }

    /// <summary>Writes the settings. Returns null when they are on disk, otherwise why not.</summary>
    public string? Save(CameraConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            _files.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var stored = new StoredFile { Format = Format, Mode = settings.Mode, Host = settings.Host, Port = settings.Port };
            using (var stream = _files.CreateNew(temporary))
            {
                JsonSerializer.Serialize(stream, stored, Json);
                if (stream is FileStream file)
                {
                    file.Flush(flushToDisk: true);
                }
                else
                {
                    stream.Flush();
                }
            }

            _files.Replace(temporary, FilePath);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or System.Security.SecurityException)
        {
            try
            {
                _files.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException
                                                or System.Security.SecurityException)
            {
            }

            return ex.GetType().Name;
        }
    }

    private static SavedCameraSettings Unreadable(Exception ex) => new(
        SavedCameraSettingsState.Unreadable, null,
        $"The saved Camera settings ({FileName}) cannot be read ({ex.GetType().Name}). Nothing in them is used."
        + " Save the Camera settings again to replace the file.");

    private sealed class StoredFile
    {
        public int Format { get; set; }
        public string? Mode { get; set; }
        public string? Host { get; set; }
        public int? Port { get; set; }
    }
}

/// <summary>
/// Decides the Camera configuration in effect: the startup configuration
/// (settings files and environment variables, validated at startup) with the
/// values saved from the window in place of the ones the startup configuration
/// does not set explicitly. The real-device approval and the timing values always
/// come from the startup configuration.
/// </summary>
public sealed class CameraSourceConfiguration
{
    private readonly CameraSettingsStore? _store;
    private readonly object _gate = new();
    private SavedCameraSettings _saved;

    public CameraSourceConfiguration(IOptions<CameraOptions> startup, CameraStartupKeys keys, CameraSettingsStore? store)
    {
        Startup = startup.Value;
        Keys = keys;
        _store = store;
        _saved = store?.Load() ?? SavedCameraSettings.Nothing;
    }

    /// <summary>A configuration without saved settings, as the startup configuration alone gives it.</summary>
    public static CameraSourceConfiguration Fixed(CameraOptions startup) =>
        new(Options.Create(startup), CameraStartupKeys.None, store: null);

    public CameraOptions Startup { get; }

    public CameraStartupKeys Keys { get; }

    public bool CanSave => _store is not null;

    public SavedCameraSettings Saved { get { lock (_gate) { return _saved; } } }

    /// <summary>
    /// Why the effective configuration cannot be used, or null. Unreadable saved
    /// settings matter only for the values the startup configuration does not set.
    /// </summary>
    public string? Problem
    {
        get
        {
            var saved = Saved;
            return saved.State == SavedCameraSettingsState.Unreadable && !(Keys.Mode && Keys.Host && Keys.Port)
                ? saved.Problem
                : null;
        }
    }

    /// <summary>The options in effect: a new object each time, never the startup one.</summary>
    public CameraOptions Resolve()
    {
        var saved = Saved.Settings;
        return new CameraOptions
        {
            Mode = !Keys.Mode && saved is not null ? saved.Mode : Startup.Mode,
            Host = !Keys.Host && saved is not null ? saved.Host : Startup.Host,
            Port = !Keys.Port && saved is not null ? saved.Port ?? 0 : Startup.Port,
            RealDeviceConnectionApproved = Startup.RealDeviceConnectionApproved,
            ConnectTimeoutSeconds = Startup.ConnectTimeoutSeconds,
            ReconnectDelayMilliseconds = Startup.ReconnectDelayMilliseconds,
            MaxReconnectDelayMilliseconds = Startup.MaxReconnectDelayMilliseconds,
        };
    }

    /// <summary>Saves the settings; null when they are on disk, otherwise why not (nothing changes then).</summary>
    public string? Save(CameraConnectionSettings settings)
    {
        if (_store is null)
        {
            return "no settings file is available in this configuration";
        }

        var problem = _store.Save(settings);
        if (problem is null)
        {
            lock (_gate)
            {
                _saved = new SavedCameraSettings(SavedCameraSettingsState.Loaded, settings, null);
            }
        }

        return problem;
    }
}
