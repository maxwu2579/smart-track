using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.ClientCore.Machine;

/// <summary>Where the Machine page reads from (configuration section "Machine").</summary>
public sealed class MachineOptions
{
    public const string SectionName = "Machine";
    public const string Simulated = "Simulated";
    public const string MxComponent = "MxComponent";

    /// <summary>"Simulated" (default: invented values, nothing is connected) or "MxComponent".</summary>
    public string Source { get; set; } = Simulated;

    /// <summary>The MX Component logical station of the machine's PLC (Communication Setup Utility).</summary>
    public int LogicalStationNumber { get; set; }

    public int RefreshMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Whether the Machine page may operate the machine (the profile's switches, buttons, settings and resets, and the
    /// write test). Off by default: the page only reads. Set in Settings › Machine link.
    /// </summary>
    public bool ControlEnabled { get; set; }

    /// <summary>The machine profile in use (its id); the built-in FUKA profile when empty or not found.</summary>
    public string ProfileId { get; set; } = "";

    public const string DefaultRecipeDetail = "MachineRecipe";

    /// <summary>
    /// Whether a product change on the console offers to load the machine recipe: the number in the product's detail
    /// <see cref="RecipeDetail"/>, written to the profile's Recipe row. Needs <see cref="ControlEnabled"/>.
    /// </summary>
    public bool RecipeFollowsProduct { get; set; }

    /// <summary>The product detail (PROFILES page) that holds each product's machine recipe number.</summary>
    public string RecipeDetail { get; set; } = DefaultRecipeDetail;

    /// <summary>
    /// The PLC's bottle counter: a D register the PLC adds 1 to for each bottle that stops under the camera, for
    /// example D200. Set: the real Camera takes one picture per bottle (trigger mode, see BottleTriggerLoop). Empty
    /// (default): no trigger, the Camera sends results by itself as before. Needs <see cref="MxComponent"/>.
    /// </summary>
    public string BottleCounter { get; set; } = "";

    /// <summary>How often the bottle counter is read (its own MX Component control, not the page's).</summary>
    public int BottleCounterPollMilliseconds { get; set; } = 10;

    /// <summary>How long a bottle waits for the Camera's answer before it is a NO_READ (and rejected).</summary>
    public int CameraAnswerMilliseconds { get; set; } = 500;

    /// <summary>
    /// Trigger mode: the D register (for example D201) that receives the bottle's counter value just before its Reject,
    /// so the PLC knows which bottle to reject. Empty (default): only the Reject signal is written.
    /// </summary>
    public string BottleNumber { get; set; } = "";

    public bool UsesMxComponent => string.Equals(Source, MxComponent, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Reads and writes 16-bit words of the PLC. Writes are made only by <see cref="MachineMonitor.SendAsync"/>, which
/// checks <see cref="MachineOptions.ControlEnabled"/> first.
/// </summary>
public interface IMachineWordReader : IDisposable
{
    /// <summary>For the page: where the values come from.</summary>
    string Source { get; }

    bool IsSimulated { get; }

    /// <summary>Each device read as one 16-bit word. Throws <see cref="MachineReadException"/> when the PLC cannot be read.</summary>
    Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the values in one call: a bit device (M) takes 0 or 1, a word device (D) the 16-bit value. Throws
    /// <see cref="MachineReadException"/> when the PLC does not confirm the write.
    /// </summary>
    Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken);
}

/// <summary>
/// A hold in progress (<see cref="MachineMonitor.HoldAsync"/>). <see cref="ReleaseAsync"/> writes the 0 once, however
/// often it is called (button let go, then the page hidden), and every call gets the same result.
/// </summary>
public sealed class MachineHold(MachineCommand command, Func<Task<MachineCommandResult>> release)
{
    private Task<MachineCommandResult>? _released;

    public MachineCommand Command { get; } = command;

    public bool Released => _released is not null;

    public Task<MachineCommandResult> ReleaseAsync()
    {
        var started = new TaskCompletionSource<Task<MachineCommandResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _released, started.Task.Unwrap(), null) is { } earlier)
        {
            return earlier;
        }

        started.SetResult(Task.Run(release));
        return _released;
    }
}

/// <summary>A reading of the machine, and whether its values were simulated.</summary>
public sealed class MachineReadEventArgs(MachineReading reading, bool simulated) : EventArgs
{
    public MachineReading Reading { get; } = reading;

    public bool Simulated { get; } = simulated;
}

/// <summary>The PLC could not be read; the message is fixed text for the operator.</summary>
public sealed class MachineReadException(string message) : Exception(message);

/// <summary>What happened, in one sentence for the operator.</summary>
public sealed record MachineCommandResult(MachineCommand Command, bool Ok, string Message);

/// <summary>
/// Reads the machine through the profile in use and decodes it for the page. The source and the profile can be
/// changed while the program runs (Settings › Machine link): the next read uses the new ones; the old reader is closed
/// in the background, after a read it may still be doing.
/// </summary>
public sealed class MachineMonitor(IMachineWordReader reader, TimeProvider? time = null, MachineOptions? options = null, MachineProfile? profile = null,
    MachineMemory? memory = null)
    : IDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // One memory for the reader and the page (a test's monitor without one keeps its own, not saved).
    private readonly MachineMemory _memory = memory ??= new MachineMemory(null);
    private IMachineWordReader _reader = MachineMemory.Serve(reader, memory);

    /// <summary>Smart Track's own memory ($M words, like the HMI's).</summary>
    public MachineMemory Memory => _memory;

    /// <summary>
    /// The profile's $M rows alone, from Smart Track's memory: shown while the PLC is not read (they are not the machine's).
    /// </summary>
    public MachineReading ReadMemory() => ReadKnown().Reading;

    /// <summary>
    /// What can be shown while the PLC is not read, as the HMI keeps showing its numbers: Smart Track's own words ($M)
    /// and the numbers (settings and values) the PLC last gave, with when (null when none was read on this computer).
    /// Lamps, alarms and buttons are not: their state of then would be taken for the machine's now.
    /// </summary>
    public (MachineReading Reading, DateTimeOffset? At) ReadKnown()
    {
        var profile = Profile;
        var (last, at) = _memory.LastPlc();
        var words = new Dictionary<string, short>(last, StringComparer.Ordinal);
        var items = new List<MachineItem>();
        foreach (var item in profile.Items.Where(item => !item.RecipeValue && !item.IsBit))
        {
            var one = profile with { Items = [item] };
            var needed = one.Words();
            if (needed.All(MachineMemory.Holds))
            {
                foreach (var (device, value) in _memory.Read(needed))
                {
                    words[device] = value;
                }

                items.Add(item);
            }
            // Not a speed in the top bar: the machine's speed of then is not its speed now.
            else if ((item.Kind is MachineItemKind.Setting or MachineItemKind.Recipe
                      || item.Kind == MachineItemKind.Value && item.Bar == MachineBarPlace.None) && needed.All(words.ContainsKey))
            {
                items.Add(item);
            }
        }

        var known = profile with { Items = items };
        return (MachineReading.Decode(known, words), items.Any(item => !MachineMemory.Holds(item.Address)) ? at : null);
    }

    /// <summary>The source in use (for Settings).</summary>
    public MachineOptions Options { get; private set; } = options ?? new MachineOptions();

    /// <summary>The profile in use: what the page shows and may operate.</summary>
    public MachineProfile Profile { get; private set; } = profile ?? BuiltInProfiles.Fuka;

    /// <summary>Raised on the thread that changed the source or the profile.</summary>
    public event EventHandler? SourceChanged;

    public string Source => _reader.Source;

    public bool IsSimulated => _reader.IsSimulated;

    /// <summary>A reading was taken (the page's, or the alarms alone for the alarm history); raised on the reading's thread.</summary>
    public event EventHandler<MachineReadEventArgs>? Read;

    public async Task<MachineReading> ReadAsync(CancellationToken cancellationToken)
    {
        var profile = Profile;
        var reader = _reader;
        var reading = MachineReading.Decode(profile, await reader.ReadAsync(profile.Words(), cancellationToken).ConfigureAwait(false));
        Read?.Invoke(this, new MachineReadEventArgs(reading, reader.IsSimulated));
        return reading;
    }

    /// <summary>Reads only the profile's alarms (for the alarm history while the page does not read).</summary>
    public async Task<MachineReading> ReadAlarmsAsync(CancellationToken cancellationToken)
    {
        var profile = Profile;
        var alarms = profile with { Items = profile.Items.Where(item => item.Kind == MachineItemKind.Alarm).ToList() };
        var reader = _reader;
        var reading = alarms.Items.Count == 0 ? new MachineReading(alarms, [])
            : MachineReading.Decode(alarms, await reader.ReadAsync(alarms.Words(), cancellationToken).ConfigureAwait(false));
        Read?.Invoke(this, new MachineReadEventArgs(reading, reader.IsSimulated));
        return reading;
    }

    public void Use(MachineOptions options, MachineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Options = options;
        Profile = profile;
        var old = Interlocked.Exchange(ref _reader, MachineMemory.Serve(CreateReader(options, _time), _memory));
        _ = Task.Run(old.Dispose);
        SourceChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Connects with <paramref name="options"/> once (its own reader, closed afterwards), reads every address of
    /// <paramref name="profile"/>, and says what happened in one sentence for the operator. Reads only.
    /// </summary>
    public async Task<(bool Ok, string Message)> TestAsync(MachineOptions options, MachineProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        using var reader = MachineMemory.Serve(CreateReader(options, _time), _memory);
        try
        {
            var words = profile.Words();
            var read = await reader.ReadAsync(words.Count > 0 ? words : ["D0"], cancellationToken).ConfigureAwait(false);
            var prefix = reader.IsSimulated ? "Simulated data works" : "Connected to the PLC";
            var first = words.Count > 0 ? MachineReading.Decode(profile, read).Values.FirstOrDefault(value => !value.Item.IsBit) : null;
            return (true, $"{prefix}: {words.Count} words of \"{profile.Name}\" read"
                          + (first is null ? "." : $"; {first.Item.Name} = {first.Text}.")
                          + " Compare the MACHINE page with the HMI.");
        }
        catch (MachineReadException exception)
        {
            return (false, exception.Message);
        }
    }

    /// <summary>
    /// Carries out one operation and says what happened in one sentence for the operator. Refused unless
    /// <see cref="MachineOptions.ControlEnabled"/>. One operation at a time. A press is written as 1, held
    /// <see cref="PressMilliseconds"/> (the HMI's momentary button), then 0; the 0 is written even when the 1 failed or
    /// the page closed. Afterwards the PLC is read again to check the result where one is expected.
    /// </summary>
    public async Task<MachineCommandResult> SendAsync(MachineCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        // Only Smart Track's own memory ($M, Setting 3): not an operation of the machine, as on the HMI.
        var local = command.PressDevice is null && command.Trigger is null && command.Writes.Count > 0
                    && command.Writes.All(write => MachineMemory.Holds(write.Device));
        if (!Options.ControlEnabled && !local)
        {
            return new(command, false, "Operating the machine is off. Turn it on in Settings › Machine link.");
        }

        if (command.Writes.Any(write => MachineLock.Protected(write.Device)) || (command.Trigger ?? command.PressDevice) is { } bit && MachineLock.Protected(bit))
        {
            return new(command, false, $"{command.Text} — not done. {MachineLock.ProtectedProblem}");
        }

        if (!await _commandGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new(command, false, "Another operation is still being sent. Try again in a moment.");
        }

        var reader = _reader;
        try
        {
            if (command.PressDevice is { } press)
            {
                try
                {
                    await reader.WriteAsync([(press, 1)], cancellationToken).ConfigureAwait(false);
                    await Task.Delay(PressTime, _time, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await reader.WriteAsync([(press, 0)], CancellationToken.None).ConfigureAwait(false);
                }
            }
            else
            {
                await reader.WriteAsync(command.Writes, cancellationToken).ConfigureAwait(false);
                // A trigger after the value (the HMI's "write, then apply"), held like a press; its 0 always follows.
                if (command.Trigger is { } trigger)
                {
                    try
                    {
                        await reader.WriteAsync([(trigger, 1)], cancellationToken).ConfigureAwait(false);
                        await Task.Delay(PressTime, _time, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        await reader.WriteAsync([(trigger, 0)], CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            if (command.Expect is { } expect && command.CheckWords.Count > 0)
            {
                await Task.Delay(CheckDelay, _time, cancellationToken).ConfigureAwait(false);
                if (!expect(await reader.ReadAsync(command.CheckWords, cancellationToken).ConfigureAwait(false)))
                {
                    return new(command, false, $"{command.Text} — sent, but the PLC does not show it. Its program may have changed it "
                        + "back at once (an interlock, or a value the program writes itself). Check on the machine.");
                }
            }

            return new(command, true, $"{command.Text} — done.");
        }
        catch (MachineReadException exception)
        {
            return new(command, false, $"{command.Text} — not done. {exception.Message}");
        }
        catch (OperationCanceledException)
        {
            return new(command, false, $"{command.Text} — cancelled.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>The longest a hold (a jog) lasts: then it is released, and the operator presses again to go on.</summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Starts a hold (a jog, <see cref="MachineItemKind.Hold"/>): writes 1 and keeps the operation gate until
    /// <see cref="MachineHold.ReleaseAsync"/>, so nothing else is sent meanwhile. Refused unless
    /// <see cref="MachineOptions.ControlEnabled"/>. When the 1 cannot be written, a 0 is still tried and no hold is returned.
    /// The page releases the hold when the button is let go, left, or hidden, and after <see cref="MaxHold"/>.
    /// </summary>
    public async Task<(MachineHold? Hold, MachineCommandResult Result)> HoldAsync(MachineItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        var command = MachineCommand.Hold(item);
        if (item.Kind != MachineItemKind.Hold)
        {
            return (null, new(command, false, $"{item.Name} is not held."));
        }

        if (!Options.ControlEnabled)
        {
            return (null, new(command, false, "Operating the machine is off. Turn it on in Settings › Machine link."));
        }

        if (!await _commandGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return (null, new(command, false, "Another operation is still being sent. Try again in a moment."));
        }

        var reader = _reader;
        var device = command.Address;
        try
        {
            await reader.WriteAsync([(device, 1)], cancellationToken).ConfigureAwait(false);
            return (new MachineHold(command, () => ReleaseAsync(reader, command)), new(command, true, $"{command.Text} — moving while held."));
        }
        catch (Exception exception) when (exception is MachineReadException or OperationCanceledException)
        {
            try
            {
                await reader.WriteAsync([(device, 0)], CancellationToken.None).ConfigureAwait(false);
            }
            catch (MachineReadException)
            {
            }

            _commandGate.Release();
            return (null, new(command, false, $"{command.Text} — not done. {(exception as MachineReadException)?.Message ?? "Cancelled."}"));
        }
    }

    // Writes the hold's 0, tried a few times (a lost write would leave the axis jogging), then frees the gate.
    private async Task<MachineCommandResult> ReleaseAsync(IMachineWordReader reader, MachineCommand command)
    {
        try
        {
            string problem = "";
            for (var attempt = 0; attempt < ReleaseAttempts; attempt++)
            {
                try
                {
                    await reader.WriteAsync([(command.Address, 0)], CancellationToken.None).ConfigureAwait(false);
                    return new(command, true, $"{command.Text[..^" (held)".Length]} — released.");
                }
                catch (MachineReadException exception)
                {
                    problem = exception.Message;
                }
                catch (ObjectDisposedException)
                {
                    problem = "The connection was closed.";
                }

                await Task.Delay(ReleaseRetry, _time, CancellationToken.None).ConfigureAwait(false);
            }

            return new(command, false, $"{command.Address} could NOT be released: the axis may still move. Stop it on the HMI or with "
                + $"the emergency stop. {problem}");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private const int ReleaseAttempts = 5;
    private static readonly TimeSpan ReleaseRetry = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Settings › Machine link's read test: one address read with the reader in use, shown every way it can be read
    /// (a bit: on/off; a register: 16-bit, and 32-bit and float with the next register). Reads only.
    /// </summary>
    public async Task<string> ReadAddressAsync(MachineAddress address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsWord)
        {
            var word = address.Bit is not null ? address.WordName : address.BlockName;
            var read = await _reader.ReadAsync([word], cancellationToken).ConfigureAwait(false);
            return $"{address.Text} = {(((unchecked((ushort)read[word]) >> address.BitInWord) & 1) == 1 ? "ON (1)" : "OFF (0)")}";
        }

        var words = await _reader.ReadAsync([address.WordName, address.NextWordName], cancellationToken).ConfigureAwait(false);
        var low = unchecked((ushort)words[address.WordName]);
        var both = unchecked((int)(low | ((uint)unchecked((ushort)words[address.NextWordName]) << 16)));
        var single = BitConverter.Int32BitsToSingle(both);
        return $"{address.Text} = {unchecked((short)low).ToString(System.Globalization.CultureInfo.InvariantCulture)} "
            + $"(with {address.NextWordName} as 32-bit: {both.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + (float.IsFinite(single) && Math.Abs(single) is > 1e-6f and < 1e9f
                ? $"; as float: {single.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)})" : ")");
    }

    /// <summary>Reads words with the reader in use (the machine lock reads the PLC clock and D240..D242).</summary>
    public Task<IReadOnlyDictionary<string, short>> ReadWordsAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken) =>
        _reader.ReadAsync(devices, cancellationToken);

    /// <summary>
    /// The machine lock's write of D240..D242 (<see cref="MachineLockWatch"/>), then read back. Not an operation of the
    /// page: it does not need operating allowed, but waits for an operation being sent to finish. Never with simulated data.
    /// </summary>
    public async Task<(bool Ok, string Message)> WriteLockAsync(IReadOnlyList<(string Device, short Value)> writes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (writes.Any(write => !MachineLock.Protected(write.Device)))
        {
            return (false, "The machine lock writes only D240 to D242.");
        }

        var reader = _reader;
        if (reader.IsSimulated)
        {
            return (false, "Simulated data: the machine lock is not written.");
        }

        if (!await _commandGate.WaitAsync(LockWait, cancellationToken).ConfigureAwait(false))
        {
            return (false, "An operation was being sent; the machine lock is written at the next check.");
        }

        try
        {
            await reader.WriteAsync(writes, cancellationToken).ConfigureAwait(false);
            var read = await reader.ReadAsync(writes.Select(write => write.Device).ToList(), cancellationToken).ConfigureAwait(false);
            return writes.All(write => read.TryGetValue(write.Device, out var value) && value == write.Value)
                ? (true, "Machine lock written.")
                : (false, "The machine lock was sent, but the PLC does not show it.");
        }
        catch (MachineReadException exception)
        {
            return (false, $"The machine lock was not written. {exception.Message}");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>How long a press is held: several PLC scans, like a finger on the HMI button.</summary>
    public const int PressMilliseconds = 300;

    private static readonly TimeSpan PressTime = TimeSpan.FromMilliseconds(PressMilliseconds);
    private static readonly TimeSpan CheckDelay = TimeSpan.FromMilliseconds(150);
    private readonly SemaphoreSlim _commandGate = new(1, 1);

    public void Dispose() => _reader.Dispose();

    public static IMachineWordReader CreateReader(MachineOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.UsesMxComponent && OperatingSystem.IsWindows())
        {
            return new MxComponentMachineReader(options.LogicalStationNumber);
        }

        return new SimulatedMachineReader(time);
    }
}

/// <summary>
/// Smart Track's own memory, like the HMI's ($M words: FUKA's Setting 3, MECHANICAL SETTINGS): kept on this computer in
/// machine-memory.json of the client state folder, never sent to the PLC. A reader is wrapped (<see cref="Serve"/>) so
/// that $M words are read and written here and the rest goes to the PLC; with only $M words the PLC is not used.
/// </summary>
public sealed class MachineMemory(string? directory)
{
    public const string FileName = "machine-memory.json";
    private readonly object _gate = new();
    private Dictionary<string, short>? _words;

    public const string LastFileName = "machine-last-values.json";
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(30);
    private Dictionary<string, short>? _plc;
    private DateTimeOffset? _plcAt;
    private DateTimeOffset _plcSaved = DateTimeOffset.MinValue;

    public static bool Holds(string device) => device.StartsWith("$M", StringComparison.OrdinalIgnoreCase);

    public const string PendingFileName = "machine-pending.json";
    private Dictionary<string, short>? _pending;
    private string _pendingProfile = "";

    /// <summary>
    /// Words typed while the PLC was not connected, for the profile <paramref name="profileId"/>: written to the PLC when it
    /// connects (kept across restarts). Another profile's are dropped.
    /// </summary>
    public IReadOnlyDictionary<string, short> Pending(string profileId)
    {
        lock (_gate)
        {
            LoadPending();
            return _pendingProfile == profileId ? new Dictionary<string, short>(_pending!, StringComparer.Ordinal) : new Dictionary<string, short>();
        }
    }

    public void AddPending(string profileId, IEnumerable<(string Device, short Value)> words)
    {
        lock (_gate)
        {
            LoadPending();
            if (_pendingProfile != profileId)
            {
                _pending!.Clear();
                _pendingProfile = profileId;
            }

            foreach (var (device, value) in words)
            {
                _pending![device.ToUpperInvariant()] = value;
            }

            SavePending();
        }
    }

    /// <summary>Forgets the words written (those not typed again meanwhile).</summary>
    public void ClearPending(string profileId, IEnumerable<(string Device, short Value)> written)
    {
        lock (_gate)
        {
            LoadPending();
            if (_pendingProfile != profileId)
            {
                return;
            }

            foreach (var (device, value) in written)
            {
                if (_pending!.TryGetValue(device, out var now) && now == value)
                {
                    _pending.Remove(device);
                }
            }

            SavePending();
        }
    }

    private void LoadPending()
    {
        if (_pending is not null)
        {
            return;
        }

        _pending = new Dictionary<string, short>(StringComparer.Ordinal);
        try
        {
            if (directory is not null && File.Exists(Path.Combine(directory, PendingFileName))
                && System.Text.Json.JsonSerializer.Deserialize<PendingWords>(File.ReadAllText(Path.Combine(directory, PendingFileName))) is { Words: { } kept } file)
            {
                _pending = new Dictionary<string, short>(kept, StringComparer.Ordinal);
                _pendingProfile = file.Profile ?? "";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
        }
    }

    private void SavePending()
    {
        if (directory is null)
        {
            return;
        }

        var path = Path.Combine(directory, PendingFileName);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(new PendingWords(_pendingProfile, _pending!)));
            File.Move(temporary, path, overwrite: true);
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
        }
    }

    private sealed record PendingWords(string? Profile, Dictionary<string, short> Words);

    /// <summary>The PLC's words of its last reading (kept across restarts), and when.</summary>
    public (IReadOnlyDictionary<string, short> Words, DateTimeOffset? At) LastPlc()
    {
        lock (_gate)
        {
            if (_plc is null)
            {
                _plc = new Dictionary<string, short>(StringComparer.Ordinal);
                try
                {
                    if (directory is not null && File.Exists(Path.Combine(directory, LastFileName))
                        && System.Text.Json.JsonSerializer.Deserialize<LastValues>(File.ReadAllText(Path.Combine(directory, LastFileName))) is { Words: { } kept } file)
                    {
                        _plc = new Dictionary<string, short>(kept, StringComparer.Ordinal);
                        _plcAt = file.At;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
                {
                }
            }

            return (new Dictionary<string, short>(_plc, StringComparer.Ordinal), _plcAt);
        }
    }

    // A reading of the real PLC: kept, written to the file at most every 30 seconds.
    private void RememberPlc(IReadOnlyDictionary<string, short> words)
    {
        lock (_gate)
        {
            LastPlc();
            foreach (var (device, value) in words)
            {
                _plc![device] = value;
            }

            var now = DateTimeOffset.Now;
            _plcAt = now;
            if (directory is null || now - _plcSaved < SaveEvery)
            {
                return;
            }

            _plcSaved = now;
            var path = Path.Combine(directory, LastFileName);
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(new LastValues(now, _plc!)));
                File.Move(temporary, path, overwrite: true);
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
            }
        }
    }

    private sealed record LastValues(DateTimeOffset At, Dictionary<string, short> Words);

    public IReadOnlyDictionary<string, short> Read(IEnumerable<string> devices)
    {
        lock (_gate)
        {
            var words = Load();
            return devices.Distinct(StringComparer.Ordinal).ToDictionary(device => device, device => words.TryGetValue(device, out var value) ? value : (short)0,
                StringComparer.Ordinal);
        }
    }

    /// <summary>Keeps the words; false when the file could not be written (they are kept until Smart Track closes).</summary>
    public bool Write(IEnumerable<(string Device, short Value)> values)
    {
        lock (_gate)
        {
            var words = Load();
            foreach (var (device, value) in values)
            {
                words[device.ToUpperInvariant()] = value;
            }

            if (directory is null)
            {
                return true;
            }

            var path = Path.Combine(directory, FileName);
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(words));
                File.Move(temporary, path, overwrite: true);
                return true;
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

                return false;
            }
        }
    }

    private Dictionary<string, short> Load()
    {
        if (_words is not null)
        {
            return _words;
        }

        _words = new Dictionary<string, short>(StringComparer.Ordinal);
        try
        {
            if (directory is not null && File.Exists(Path.Combine(directory, FileName))
                && System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, short>>(File.ReadAllText(Path.Combine(directory, FileName))) is { } kept)
            {
                foreach (var (device, value) in kept)
                {
                    if (Holds(device))
                    {
                        _words[device] = value;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
        }

        return _words;
    }

    /// <summary>The reader with $M words served from <paramref name="memory"/>.</summary>
    public static IMachineWordReader Serve(IMachineWordReader reader, MachineMemory memory) =>
        reader is Served served && ReferenceEquals(served.Memory, memory) ? reader : new Served(reader is Served other ? other.Inner : reader, memory);

    private sealed class Served(IMachineWordReader inner, MachineMemory memory) : IMachineWordReader
    {
        public IMachineWordReader Inner => inner;

        public MachineMemory Memory => memory;

        public string Source => inner.Source;

        public bool IsSimulated => inner.IsSimulated;

        public async Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken)
        {
            var plc = devices.Where(device => !Holds(device)).ToList();
            var words = new Dictionary<string, short>(StringComparer.Ordinal);
            if (plc.Count > 0)
            {
                var read = await inner.ReadAsync(plc, cancellationToken).ConfigureAwait(false);
                foreach (var (device, value) in read)
                {
                    words[device] = value;
                }

                if (!inner.IsSimulated)
                {
                    memory.RememberPlc(read);
                }
            }

            foreach (var (device, value) in memory.Read(devices.Where(Holds)))
            {
                words[device] = value;
            }

            return words;
        }

        public async Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken)
        {
            // The PLC first: when it fails, Smart Track's memory is not changed either.
            var plc = values.Where(value => !Holds(value.Device)).ToList();
            if (plc.Count > 0)
            {
                await inner.WriteAsync(plc, cancellationToken).ConfigureAwait(false);
            }

            var local = values.Where(value => Holds(value.Device)).ToList();
            if (local.Count > 0 && !memory.Write(local))
            {
                throw new MachineReadException("Smart Track's own values (Setting 3) could not be kept in the client state folder.");
            }
        }

        public void Dispose() => inner.Dispose();
    }
}

/// <summary>
/// Invented values, so the page can be seen and tried without a machine; never connects to anything. The FUKA
/// labeller's addresses change like a running machine (counters rising, sensors blinking, now and then a "Top Label
/// Low" alarm); every other address is 0 until written. Writes are kept: bits and registers then read as written.
/// </summary>
public sealed class SimulatedMachineReader(TimeProvider time) : IMachineWordReader
{
    private readonly DateTimeOffset _start = time.GetUtcNow();
    private readonly object _gate = new();
    // Bits as written (the FUKA labeller's LABEL, REJECT, BTJD start on), and registers as written.
    private readonly Dictionary<string, bool> _bits = new(StringComparer.Ordinal) { ["M400"] = true, ["M404"] = true, ["M430"] = true };
    private readonly Dictionary<string, short> _registers = new(StringComparer.Ordinal);
    private bool _alarmsCleared;

    public string Source => "Simulated data (not connected to the machine)";

    public bool IsSimulated => true;

    public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken)
    {
        var seconds = (time.GetUtcNow() - _start).TotalSeconds;
        var tick = (long)seconds;
        var invented = new Dictionary<string, short>(StringComparer.Ordinal);
        void Put(string device, int value) => invented[device] = unchecked((short)value);
        void PutDouble(int low, int value)
        {
            Put($"D{low}", value & 0xFFFF);
            Put($"D{low + 1}", (value >> 16) & 0xFFFF);
        }

        var products = 1250 + (int)(seconds * 32 / 60);
        bool lowLabel;
        lock (_gate)
        {
            if (tick % 40 < 30)
            {
                _alarmsCleared = false;
            }

            lowLabel = tick % 40 is >= 30 && !_alarmsCleared;
        }

        Put("D100", lowLabel ? 1 << 9 : 0); // alarm 10, Top Label Low
        Put("D101", 0);
        Put("D12", 31 + (int)(tick % 3));
        PutDouble(130, products);
        PutDouble(132, products + 3);
        PutDouble(140, 48_200 + products);
        PutDouble(142, 48_260 + products);
        PutDouble(150, 1_204_500 + products);
        PutDouble(152, 1_205_100 + products);
        PutDouble(236, BitConverter.SingleToInt32Bits((float)Math.Round(52.0 + Math.Sin(seconds) * 1.5, 1)));
        PutDouble(234, BitConverter.SingleToInt32Bits(52.0f));
        PutDouble(232, BitConverter.SingleToInt32Bits(3.0f));
        Put("D238", 50);
        Put("D239", 30);
        Put("D250", 1);
        PutDouble(20, (int)(42.50 / 0.000781));
        PutDouble(30, (int)(118.20 / 0.000781));
        PutDouble(50, (int)(86.00 / 0.000781));
        // The FUKA settings, as the HMI's defaults would leave them (raw: see BuiltInProfiles.Fuka).
        Put("D164", 179);    // product offset 10.0 mm
        Put("D134", 300);    // acceleration 0.300 s
        Put("D160", 5142);   // motor speed 20.0 m/min
        Put("D161", 1542);   // label length 99.9 mm
        Put("D168", 50);     // next cycle delay 0.50 s
        Put("D170", 1792);   // reject delay on 100.0 mm
        Put("D172", 20);     // reject delay off 0.20 s
        Put("D174", 896);    // camera delay on 50.0 mm
        Put("D221", 2558);   // BTJD speed 20.0
        Put("D190", 100);
        Put("D192", 300);
        Put("D355", 50);
        PutDouble(400, BitConverter.SingleToInt32Bits(100f));   // weight adjust
        // Auto axis: move speeds 5 mm/s, distances at the positions, homing 3 mm/s, jog 2 mm/s, maximum 300 mm.
        foreach (var (speed, distance, limit, mm) in new[] { (260, 262, 200, 42.50), (270, 272, 202, 118.20), (280, 282, 204, 86.00) })
        {
            PutDouble(speed, (int)(5 / 0.000781));
            PutDouble(distance, (int)(mm / 0.000781));
            PutDouble(limit, (int)(300 / 0.000781));
        }

        PutDouble(266, (int)(3 / 0.000781));
        PutDouble(268, (int)(2 / 0.000781));
        Put("M0", (1 << 11) | (1 << 12));   // machine OK, running
        var product = tick % 2 == 0;
        // X4 product sensor, X5 camera sensor, X7 label gap blinking; X12 stop and X13 E-stop are normally closed (on).
        Put("X0", (product ? (1 << 4) | (1 << 5) : 0) | (tick % 3 == 0 ? 1 << 7 : 0) | (1 << 10) | (1 << 11));
        Put("X20", product ? 1 : 0);
        // Y0 dispense pulse, Y11 green light, Y14 inverter run, Y16 camera signal.
        Put("Y0", (product ? 1 : 0) | (1 << 9) | (1 << 12) | (product ? 1 << 14 : 0) | (lowLabel ? 1 << 11 : 0));

        var words = new Dictionary<string, short>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var device in devices)
            {
                if (_registers.TryGetValue(device, out var written))
                {
                    words[device] = written;
                    continue;
                }

                var value = invented.GetValueOrDefault(device);
                if (device.StartsWith('M') && int.TryParse(device[1..], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var first))
                {
                    for (var bit = 0; bit < 16; bit++)
                    {
                        if (_bits.TryGetValue($"M{first + bit}", out var on))
                        {
                            var raw = value & 0xFFFF;
                            value = unchecked((short)(on ? raw | (1 << bit) : raw & ~(1 << bit)));
                        }
                    }
                }

                words[device] = value;
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, short>>(words);
    }

    /// <summary>Keeps a write: an M bit reads as written, a D register reads as written (a reset counter stays at 0).</summary>
    public Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            foreach (var (device, value) in values)
            {
                if (device == "M300")
                {
                    _alarmsCleared |= value == 1;
                }
                else if (device.StartsWith('M'))
                {
                    _bits[device] = value != 0;
                }
                else if (device.StartsWith('D'))
                {
                    _registers[device] = value;
                }
            }
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// MX Component 5's 64-bit control (ActUtlType64.exe, ProgID ActUtlType64.ActUtlWrap): an out-of-process server
/// without IDispatch, so it is called through this interface, taken from its type library (checked on MX Component
/// 5.002C, 2026-12-04). Every method returns an HRESULT and gives the MX Component return code (0 = success).
/// The slot after ReadDeviceBlock2 (a block write) is never called; writes use WriteDeviceRandom2.
/// </summary>
[ComImport, Guid("174dd3f4-961e-4833-a4d2-6bffe5ddfc6c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActUtlType64
{
    [PreserveSig] int GetActLogicalStationNumber(out int value);
    [PreserveSig] int SetActLogicalStationNumber(int value);
    [PreserveSig] int GetActPassword([MarshalAs(UnmanagedType.BStr)] out string value);
    [PreserveSig] int SetActPassword([MarshalAs(UnmanagedType.BStr)] string value);
    [PreserveSig] int Open(out int returnCode);
    [PreserveSig] int Close(out int returnCode);
    [PreserveSig] int ReadDeviceBlock2([MarshalAs(UnmanagedType.BStr)] string device, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    [PreserveSig] int NotUsedWriteDeviceBlock2();
    [PreserveSig] int ReadDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    [PreserveSig] int WriteDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
}

/// <summary>
/// MX Component's 32-bit control (ActUtlType.dll, ProgID ActUtlType.ActUtlType, in-process): the one the installed
/// client uses, since the package is 32-bit. Its dual interface IActUtlType, in vtable order from its type library
/// (checked on MX Component 5.002C, 2026-12-04). The members between Close and ReadDeviceBlock2, and the block write after
/// it, are placeholders that keep the order and are never called.
/// </summary>
[ComImport, Guid("f4a6601a-130d-4fee-b4cd-7facae1011c6"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IActUtlType32
{
    [PreserveSig] int GetActLogicalStationNumber(out int value);
    [PreserveSig] int SetActLogicalStationNumber(int value);
    [PreserveSig] int Open(out int returnCode);
    [PreserveSig] int Close(out int returnCode);
    void NotUsedGetCpuType();
    void NotUsedSetCpuStatus();
    void NotUsedReadDeviceBlock();
    void NotUsedWriteDeviceBlock();
    void NotUsedReadDeviceRandom();
    void NotUsedWriteDeviceRandom();
    void NotUsedReadBuffer();
    void NotUsedWriteBuffer();
    void NotUsedGetClockData();
    void NotUsedSetClockData();
    void NotUsedSetDevice();
    void NotUsedGetDevice();
    void NotUsedCheckDeviceString();
    void NotUsedEntryDeviceStatus();
    void NotUsedFreeDeviceStatus();
    void NotUsedGetActPassword();
    void NotUsedSetActPassword();
    [PreserveSig] int ReadDeviceBlock2([MarshalAs(UnmanagedType.BStr)] string device, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    void NotUsedWriteDeviceBlock2();
    [PreserveSig] int ReadDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    [PreserveSig] int WriteDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
}

/// <summary>The reading calls of either control; each returns the HRESULT and gives the MX Component code.</summary>
internal sealed class MxReadControl
{
    public delegate int Station(int number);
    public delegate int Call(out int code);
    public delegate int Read(string devices, int size, short[] data, out int code);
    public delegate int Write(string devices, int size, short[] data, out int code);

    public required Station SetStation { get; init; }
    public required Call Open { get; init; }
    public required Call Close { get; init; }
    public required Read ReadRandom { get; init; }
    public required Read ReadBlock { get; init; }
    public required Write WriteRandom { get; init; }

    public static MxReadControl From(object instance) => instance switch
    {
        IActUtlType64 x64 => new()
        {
            SetStation = x64.SetActLogicalStationNumber, Open = x64.Open, Close = x64.Close,
            ReadRandom = x64.ReadDeviceRandom2, ReadBlock = x64.ReadDeviceBlock2, WriteRandom = x64.WriteDeviceRandom2,
        },
        IActUtlType32 x86 => new()
        {
            SetStation = x86.SetActLogicalStationNumber, Open = x86.Open, Close = x86.Close,
            ReadRandom = x86.ReadDeviceRandom2, ReadBlock = x86.ReadDeviceBlock2, WriteRandom = x86.WriteDeviceRandom2,
        },
        _ => throw new InvalidCastException("Not an MX Component ActUtlType control."),
    };
}

/// <summary>
/// Reads the PLC through MX Component, the logical station set up in its Communication Setup Utility: D registers in
/// one ReadDeviceRandom2 call, bit devices (M, X, Y) as 16-bit blocks with ReadDeviceBlock2. Uses the 32-bit control
/// in a 32-bit process (the installed client) and the 64-bit one in a 64-bit process. Its own control on its own STA
/// thread, never the Reject driver's. Opens on the first read and again after a failure. Writes only what
/// MachineMonitor.SendAsync asks for.
/// Tried on 2026-12-04 against a bench FX5U-32M (both bitnesses); not yet against the labeller itself.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MxComponentMachineReader(int logicalStationNumber) : IMachineWordReader
{
    public const string ProgId64 = "ActUtlType64.ActUtlWrap";
    public const string ProgId32 = "ActUtlType.ActUtlType";

    private static string ProgId => Environment.Is64BitProcess ? ProgId64 : ProgId32;

    private readonly StaComWorker _sta = new("MachineReader");
    private object? _instance;
    private MxReadControl? _control;

    public string Source => $"MX Component, logical station {logicalStationNumber}";

    public bool IsSimulated => false;

    /// <summary>Why MX Component cannot be used by this program (its bitness decides which control), or null when it can.</summary>
    public static string? Unavailable() =>
        Type.GetTypeFromProgID(ProgId, throwOnError: false) is null
            ? $"MX Component ({(Environment.Is64BitProcess ? "64" : "32")}-bit control {ProgId}) is not installed on this PC."
            : null;

    public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken) =>
        _sta.InvokeAsync<IReadOnlyDictionary<string, short>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var control = Open();
            var words = new Dictionary<string, short>(StringComparer.Ordinal);
            var registers = devices.Where(MachineAddress.IsRegisterName).Distinct(StringComparer.Ordinal).ToList();
            // Random reads in parts of at most 64 words: well inside what one request may carry.
            foreach (var part in registers.Chunk(64))
            {
                var data = new short[part.Length];
                Check(control.ReadRandom(string.Join('\n', part), part.Length, data, out var code), code, part[0]);
                for (var i = 0; i < part.Length; i++)
                {
                    words[part[i]] = data[i];
                }
            }

            foreach (var device in devices.Where(device => !MachineAddress.IsRegisterName(device)).Distinct(StringComparer.Ordinal))
            {
                var data = new short[1];
                Check(control.ReadBlock(device, 1, data, out var code), code, device);
                words[device] = data[0];
            }

            return words;
        });

    public Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken) =>
        _sta.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (values.Count == 0)
            {
                return 0;
            }

            var control = Open();
            var data = values.Select(value => value.Value).ToArray();
            Check(control.WriteRandom(string.Join('\n', values.Select(value => value.Device)), values.Count, data, out var code), code,
                values[0].Device, writing: true);
            return 0;
        });

    private void Check(int hresult, int code, string device, bool writing = false)
    {
        if (hresult != 0 || code != 0)
        {
            Drop();
            // 0x01802001 / 0x01802002: MX Component's device name and device number errors (the PLC has no such address).
            throw new MachineReadException(hresult != 0
                ? $"MX Component failed while {(writing ? "writing" : "reading")} {device} (HRESULT 0x{hresult:X8})."
                : code is 0x01802001 or 0x01802002
                    ? $"The PLC has no address {device} (or the 16 bits read with it). Check the machine profile: an FX5U has M0 to M7679; "
                      + $"its special relays are SM (SM400 always on, SM8000 for FX3 programs) (MX Component code 0x{code:X8})."
                    : $"The PLC did not answer the {(writing ? "write" : "read")} of {device} (MX Component code 0x{code:X8}).");
        }
    }

    private MxReadControl Open()
    {
        if (_control is { } open)
        {
            return open;
        }

        if (Unavailable() is { } reason)
        {
            throw new MachineReadException(reason);
        }

        object instance;
        try
        {
            instance = Activator.CreateInstance(Type.GetTypeFromProgID(ProgId, throwOnError: true)!)!;
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or TypeLoadException or UnauthorizedAccessException)
        {
            throw new MachineReadException("MX Component could not be started for the Machine page.");
        }

        MxReadControl control;
        try
        {
            control = MxReadControl.From(instance);
        }
        catch (InvalidCastException)
        {
            Marshal.FinalReleaseComObject(instance);
            throw new MachineReadException("This MX Component version is not supported by the Machine page.");
        }

        var hresult = control.SetStation(logicalStationNumber);
        var code = 0;
        var opened = hresult == 0 ? control.Open(out code) : hresult;
        if (opened != 0 || code != 0)
        {
            Marshal.FinalReleaseComObject(instance);
            throw new MachineReadException(code == unchecked((int)0xF0000002)
                ? $"Logical station {logicalStationNumber} is not set up in MX Component's Communication Setup Utility."
                : $"Could not connect to the PLC (MX Component code 0x{code:X8}, HRESULT 0x{opened:X8}). Check the network cable and the logical station.");
        }

        _instance = instance;
        return _control = control;
    }

    private void Drop()
    {
        if (_control is { } control && _instance is { } instance)
        {
            _control = null;
            _instance = null;
            try
            {
                control.Close(out _);
            }
            catch (COMException)
            {
            }
            Marshal.FinalReleaseComObject(instance);
        }
    }

    public void Dispose()
    {
        try
        {
            _sta.Invoke(() =>
            {
                Drop();
                return 0;
            });
        }
        finally
        {
            _sta.Dispose();
        }
    }
}
