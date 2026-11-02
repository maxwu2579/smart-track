using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// The PLC field settings an operator may save in the window (System &amp; PLC), for this installation only: the
/// driver mode, the MX Component logical station, the Reject address (M, Y or D) and how the Reject signal is written:
/// <see cref="PlcOptions.SignalOnOnly"/> ("1": the PLC resets it) or <see cref="PlcOptions.SignalPulse"/> ("10": 1, then
/// 0 after the pulse time; Owner decision 2026-10-29). Deliberately without any approval or factory confirmation
/// (<see cref="PlcOptions.RealDeviceWriteApproved"/>, <see cref="PlcOptions.FieldInterfaceConfirmed"/>, the
/// Reject time window): those come from the client's startup configuration only.
/// </summary>
public sealed record PlcFieldSettings(
    string Mode, int? LogicalStationNumber, string RejectDevice,
    string RejectSignalBehaviour = PlcOptions.SignalOnOnly, int RejectPulseMilliseconds = 0)
{
    public bool SelectsMxComponent => string.Equals(Mode, PlcOptions.MxComponentMode, StringComparison.Ordinal);

    public bool UsesPulse => string.Equals(RejectSignalBehaviour, PlcOptions.SignalPulse, StringComparison.Ordinal);

    /// <summary>
    /// Checks what an operator entered. For MX Component the logical station and the Reject address are required; for
    /// the FakePLC they may stay empty, and when given they must still be valid, so a later switch never starts
    /// from a value that was never checked. <paramref name="behaviour"/> is OnOnly (default) or Pulse; Pulse needs a pulse
    /// time of 20-5000 ms. Messages never repeat the entered value.
    /// </summary>
    public static IReadOnlyList<string> Validate(
        string? mode, string? stationText, string? device, out PlcFieldSettings? settings, string? behaviour = null, string? pulseText = null)
    {
        settings = null;
        var failures = new List<string>();
        if (mode is not (PlcOptions.FakeMode or PlcOptions.MxComponentMode))
        {
            failures.Add("Driver: choose FakePLC or MX Component.");
        }

        var mx = mode == PlcOptions.MxComponentMode;
        int? station = null;
        var stationValue = (stationText ?? "").Trim();
        if (stationValue.Length == 0)
        {
            if (mx)
            {
                failures.Add("Logical Station Number: required for MX Component (as set in the Communication Setup Utility).");
            }
        }
        else if (stationValue.Length > 4 || stationValue.Any(c => c is < '0' or > '9')
                 || !int.TryParse(stationValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed > 1023)
        {
            failures.Add("Logical Station Number: enter a whole number from 0 to 1023.");
        }
        else
        {
            station = parsed;
        }

        var deviceValue = (device ?? "").Trim().ToUpperInvariant();
        if (deviceValue.Length == 0)
        {
            if (mx)
            {
                failures.Add("Reject address: required for MX Component, for example M420.");
            }
        }
        else if (!PlcOptions.IsValidRejectDevice(deviceValue))
        {
            failures.Add("Reject address: one M (M420), Y (octal: Y5, Y17; no Y8/Y9) or D (D1000) address.");
        }

        var signal = behaviour ?? PlcOptions.SignalOnOnly;
        var pulse = 0;
        if (signal is not (PlcOptions.SignalOnOnly or PlcOptions.SignalPulse))
        {
            failures.Add("Reject signal: choose 1 (write 1) or 10 (write 1, then 0).");
        }
        else if (signal == PlcOptions.SignalPulse)
        {
            var pulseValue = (pulseText ?? "").Trim();
            if (pulseValue.Length is 0 or > 4 || pulseValue.Any(c => c is < '0' or > '9')
                || !int.TryParse(pulseValue, NumberStyles.None, CultureInfo.InvariantCulture, out pulse)
                || pulse is < PlcOptions.MinPulseMilliseconds or > PlcOptions.MaxPulseMilliseconds)
            {
                failures.Add($"Pulse time: a whole number of milliseconds from {PlcOptions.MinPulseMilliseconds} to {PlcOptions.MaxPulseMilliseconds}.");
            }
        }

        if (failures.Count == 0)
        {
            settings = new PlcFieldSettings(mode!, station, deviceValue, signal, signal == PlcOptions.SignalPulse ? pulse : 0);
        }

        return failures;
    }
}

/// <summary>Which PLC values the startup configuration sets explicitly. Those win over the saved values.</summary>
public sealed record PlcStartupKeys(
    bool Mode, bool LogicalStationNumber, bool RejectDevice, bool RejectSignalBehaviour,
    bool FieldInterfaceConfirmed = false, bool RejectTimeWindowMilliseconds = false)
{
    public static PlcStartupKeys None { get; } = new(false, false, false, false);

    public bool Any => Mode || LogicalStationNumber || RejectDevice || RejectSignalBehaviour || FieldInterfaceConfirmed || RejectTimeWindowMilliseconds;
}

public enum SavedPlcSettingsState
{
    /// <summary>Nothing saved: the startup configuration alone applies (FakePLC by default).</summary>
    None,
    Loaded,

    /// <summary>The file exists but cannot be read or is not valid. Nothing in it is used.</summary>
    Unreadable,
}

public sealed record SavedPlcSettings(SavedPlcSettingsState State, PlcFieldSettings? Settings, string? Problem)
{
    public static SavedPlcSettings Nothing { get; } = new(SavedPlcSettingsState.None, null, null);
}

/// <summary>
/// The PLC field settings saved from the window, in this installation's client state folder
/// (<c>plc-settings.json</c>, beside the Camera settings). The file can hold the mode, the logical station, the
/// device and the fixed ON-only behaviour only: a file with any other member (an approval, for example) is
/// unreadable and nothing in it is used. Written in one step (temporary file, flushed, then replaced).
/// </summary>
public sealed class PlcSettingsStore
{
    public const string FileName = "plc-settings.json";
    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly IStateFileSystem _files;

    public PlcSettingsStore(string directory, IStateFileSystem? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        FilePath = Path.Combine(directory, FileName);
        _files = files ?? StateFileSystem.Instance;
    }

    public string FilePath { get; }

    public SavedPlcSettings Load()
    {
        string text;
        try
        {
            using var stream = _files.OpenRead(FilePath);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return SavedPlcSettings.Nothing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return Unreadable(ex);
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoredFile>(text, Json);
            if (stored is not { Format: Format, Mode: not null, RejectDevice: not null }
                || stored.RejectSignalBehaviour is not (PlcOptions.SignalOnOnly or PlcOptions.SignalPulse)
                || (stored.RejectSignalBehaviour == PlcOptions.SignalOnOnly && stored.RejectPulseMilliseconds is not null))
            {
                throw new InvalidDataException("unknown format");
            }

            var station = stored.LogicalStationNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            var pulse = stored.RejectPulseMilliseconds?.ToString(CultureInfo.InvariantCulture) ?? "";
            if (PlcFieldSettings.Validate(stored.Mode, station, stored.RejectDevice, out var settings, stored.RejectSignalBehaviour, pulse).Count > 0)
            {
                throw new InvalidDataException("invalid values");
            }

            return new SavedPlcSettings(SavedPlcSettingsState.Loaded, settings, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
        {
            return Unreadable(ex);
        }
    }

    /// <summary>Writes the settings. Returns null when they are on disk, otherwise why not.</summary>
    public string? Save(PlcFieldSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            _files.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var stored = new StoredFile
            {
                Format = Format, Mode = settings.Mode, LogicalStationNumber = settings.LogicalStationNumber,
                RejectDevice = settings.RejectDevice, RejectSignalBehaviour = settings.RejectSignalBehaviour,
                RejectPulseMilliseconds = settings.UsesPulse ? settings.RejectPulseMilliseconds : null,
            };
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

    private static SavedPlcSettings Unreadable(Exception ex) => new(
        SavedPlcSettingsState.Unreadable, null,
        $"The saved PLC settings ({FileName}) cannot be read ({ex.GetType().Name}). Nothing in them is used;"
        + " the FakePLC stays in effect unless the startup configuration selects otherwise. Save the PLC settings again.");

    private sealed class StoredFile
    {
        public int Format { get; set; }
        public string? Mode { get; set; }
        public int? LogicalStationNumber { get; set; }
        public string? RejectDevice { get; set; }
        public string? RejectSignalBehaviour { get; set; }

        // Only for Pulse; absent for OnOnly, so a "1" file stays exactly as before.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? RejectPulseMilliseconds { get; set; }
    }
}


/// <summary>
/// The PLC engineering record of this installation (<c>plc-engineering.json</c> in the client state folder), written
/// only by the management command <c>Manage-SmartTrack.ps1 plc-engineering</c> under the installing Windows account;
/// the window only shows it. It holds the two engineering values of the existing write gates and who set them:
/// <list type="bullet">
/// <item><see cref="FieldInterfaceConfirmed"/>: the PLC engineer's readiness confirmation for controlled real writes
/// (see <see cref="PlcOptions.FieldInterfaceConfirmed"/>). An engineering confirmation, never an acceptance result.</item>
/// <item><see cref="RejectTimeWindowMilliseconds"/>: the factory's Reject time window (capture to write), or 0 when not
/// provided. No example or default value exists.</item>
/// </list>
/// It can hold no approval: any other member makes the file unreadable and nothing in it is used.
/// </summary>
public sealed record PlcEngineeringSettings(bool FieldInterfaceConfirmed, int RejectTimeWindowMilliseconds, string ConfirmedBy, string SetAtUtc);

public sealed record SavedPlcEngineering(SavedPlcSettingsState State, PlcEngineeringSettings? Settings, string? Problem)
{
    public static SavedPlcEngineering Nothing { get; } = new(SavedPlcSettingsState.None, null, null);
}

/// <summary>Reads the PLC engineering record. The client never writes it.</summary>
public sealed class PlcEngineeringStore
{
    public const string FileName = "plc-engineering.json";
    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public PlcEngineeringStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        FilePath = Path.Combine(directory, FileName);
    }

    public string FilePath { get; }

    public SavedPlcEngineering Load()
    {
        string text;
        try
        {
            text = File.ReadAllText(FilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return SavedPlcEngineering.Nothing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Unreadable(ex);
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoredFile>(text, Json);
            if (stored is not { Format: Format, ConfirmedBy: not null, SetAtUtc: not null }
                || stored.RejectTimeWindowMilliseconds is < 0 or > 600000
                || stored.ConfirmedBy.Length is < 1 or > 80 || stored.ConfirmedBy.Any(char.IsControl))
            {
                throw new InvalidDataException("invalid values");
            }

            return new SavedPlcEngineering(
                SavedPlcSettingsState.Loaded,
                new PlcEngineeringSettings(stored.FieldInterfaceConfirmed, stored.RejectTimeWindowMilliseconds, stored.ConfirmedBy, stored.SetAtUtc),
                null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
        {
            return Unreadable(ex);
        }
    }

    private static SavedPlcEngineering Unreadable(Exception ex) => new(
        SavedPlcSettingsState.Unreadable, null,
        $"The PLC engineering record ({FileName}) cannot be read ({ex.GetType().Name}). Nothing in it is used, so real writes"
        + " stay blocked. Set it again with Manage-SmartTrack.ps1 plc-engineering.");

    private sealed class StoredFile
    {
        public int Format { get; set; }
        public bool FieldInterfaceConfirmed { get; set; }
        public int RejectTimeWindowMilliseconds { get; set; }
        public string? ConfirmedBy { get; set; }
        public string? SetAtUtc { get; set; }
    }
}

/// <summary>
/// The saved PLC field settings of this installation and how they entered the configuration in effect. Read once,
/// when the PLC options are first resolved (start-up); a save applies at the next start only. Saving never
/// connects to a PLC, writes to a device or gives any approval.
/// </summary>
public sealed class PlcFieldConfiguration
{
    private readonly PlcSettingsStore? _store;
    private readonly object _gate = new();
    private SavedPlcSettings _savedNow;

    public PlcFieldConfiguration(PlcStartupKeys keys, PlcSettingsStore? store, PlcEngineeringStore? engineering = null)
    {
        Keys = keys;
        _store = store;
        LoadedAtStart = store?.Load() ?? SavedPlcSettings.Nothing;
        _savedNow = LoadedAtStart;
        Engineering = engineering?.Load() ?? SavedPlcEngineering.Nothing;
    }

    /// <summary>The PLC engineering record read at start-up (shown in the window, never written by it).</summary>
    public SavedPlcEngineering Engineering { get; }

    public PlcStartupKeys Keys { get; }

    public bool CanSave => _store is not null;

    /// <summary>What was saved when the client started: the values in effect come from this.</summary>
    public SavedPlcSettings LoadedAtStart { get; }

    /// <summary>What is saved now (after a save in this session: applied at the next start).</summary>
    public SavedPlcSettings SavedNow { get { lock (_gate) { return _savedNow; } } }

    public bool RestartPending => !Equals(SavedNow.Settings, LoadedAtStart.Settings);

    /// <summary>
    /// Applies the settings and the engineering record read at start-up to the startup options (explicit startup
    /// values win). No approval is ever applied from a file.
    /// </summary>
    public void Apply(PlcOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Engineering.Settings is { } engineering)
        {
            if (!Keys.FieldInterfaceConfirmed)
            {
                options.FieldInterfaceConfirmed = engineering.FieldInterfaceConfirmed;
            }

            if (!Keys.RejectTimeWindowMilliseconds)
            {
                options.RejectTimeWindowMilliseconds = engineering.RejectTimeWindowMilliseconds;
            }
        }

        if (LoadedAtStart.Settings is not { } saved)
        {
            return;
        }

        if (!Keys.LogicalStationNumber && saved.LogicalStationNumber is { } station)
        {
            options.LogicalStationNumber = station;
        }

        if (!Keys.RejectDevice && saved.RejectDevice.Length > 0)
        {
            options.RejectDevice = saved.RejectDevice;
        }

        if (!Keys.RejectSignalBehaviour)
        {
            // The behaviour and its pulse time are one setting: a startup value for the behaviour keeps both.
            options.RejectSignalBehaviour = saved.RejectSignalBehaviour;
            options.RejectPulseMilliseconds = saved.RejectPulseMilliseconds;
        }

        if (!Keys.Mode)
        {
            // The saved mode as saved: MX Component stays MX Component without the startup approval (it then writes
            // nothing and the reason is shown); the FakePLC only when Fake is chosen.
            options.Mode = saved.Mode;
        }
    }

    /// <summary>Saves the settings for the next start; null when they are on disk, otherwise why not (nothing changes then).</summary>
    public string? Save(PlcFieldSettings settings)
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
                _savedNow = new SavedPlcSettings(SavedPlcSettingsState.Loaded, settings, null);
            }
        }

        return problem;
    }
}

/// <summary>Applies the saved PLC field settings before the PLC options are validated.</summary>
public sealed class PlcFieldSettingsPostConfigure(PlcFieldConfiguration configuration) : IPostConfigureOptions<PlcOptions>
{
    public void PostConfigure(string? name, PlcOptions options) => configuration.Apply(options);
}
