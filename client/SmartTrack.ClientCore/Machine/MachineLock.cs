using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace SmartTrack.ClientCore.Machine;

/// <summary>What a machine lock code allows: running until a day (the last day it may run), or for good.</summary>
public enum MachineLockKind : byte
{
    Until = 1,
    Permanent = 2,
}

/// <summary>A genuine machine lock code for this computer, as read from its text.</summary>
public sealed record MachineLockCode(MachineLockKind Kind, DateOnly Until, DateTime IssuedUtc, string Text)
{
    public DateOnly IssuedDay => DateOnly.FromDateTime(IssuedUtc);

    public string Describe() => Kind == MachineLockKind.Permanent ? "no end date (permanent)"
        : $"until {Until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
}

/// <summary>
/// The machine lock (licence) of a machine whose PLC program cannot be changed. The FUKA template's PLC stops the machine
/// (M112 Machine Error, so M11 Machine OK is off) while its clock's year (SD8018) is at least D240; it compares nothing
/// else (D241 and D242, month and day, never decide). Smart Track drives that from a code the supplier signs with
/// the Owner's private key (tools\生成机器锁码.cmd; only the public key is here):
/// <list type="bullet">
/// <item>While the code allows running, D240 is the year after its last day: if Smart Track is removed, the PLC still
/// stops on 1 January of that year by itself.</item>
/// <item>Past the last day, or when the PLC clock went back, D240 becomes the PLC's year: the machine stops at once and
/// stays stopped (D240 is latched) until a newer code is entered.</item>
/// <item>A permanent code makes D240 9999, a year the clock never reaches.</item>
/// </list>
/// D241 marks the PLC as kept by Smart Track (<see cref="Marker"/>) and D242 keeps the latest PLC date seen (days since
/// 2026-01-01), so another computer or a deleted state file neither unlocks it nor forgets the clock. The code is bound
/// to this computer's Machine ID (from the Windows MachineGuid, the same ID as the Smart Track licence had).
/// </summary>
public static class MachineLock
{
    public const string YearRegister = "D240";
    public const string MarkRegister = "D241";
    public const string SeenRegister = "D242";
    public static readonly IReadOnlyList<string> ClockRegisters = ["SD8016", "SD8017", "SD8018"];

    /// <summary>D241 when Smart Track keeps the lock ("ST").</summary>
    public const short Marker = 0x5354;

    /// <summary>D240 for a permanent code: a year the PLC clock never reaches.</summary>
    public const short PermanentYear = 9999;

    /// <summary>The reminder shows this many days before the last day.</summary>
    public const int ReminderDays = 30;

    public const string Prefix = "STML";
    private static readonly byte[] SignedDomain = "SmartTrackV2.MachineLock.v1\n"u8.ToArray();
    private static readonly byte[] MachineDomain = "SmartTrackV2.Machine.v1\n"u8.ToArray();
    private static readonly DateOnly Epoch = new(2026, 1, 1);
    private const int PayloadLength = 16;
    private const int SignatureLength = 64;
    private const ushort NoEnd = 0xFFFF;

    /// <summary>The Owner's public key (Ed25519), the one of the Smart Track licence tool.</summary>
    public static readonly byte[] PublicKey = Convert.FromBase64String("Kt4zl/yhD1/tSZm3CzKO6mejUlEqpcwTfTih6W/Mtdc=");

    /// <summary>D240, D241 and D242: written only by the machine lock, never by a page, a profile or the write test.</summary>
    public static bool Protected(string device) =>
        string.Equals(device, YearRegister, StringComparison.OrdinalIgnoreCase)
        || string.Equals(device, MarkRegister, StringComparison.OrdinalIgnoreCase)
        || string.Equals(device, SeenRegister, StringComparison.OrdinalIgnoreCase);

    public const string ProtectedProblem = "D240 to D242 hold the machine lock date: only the licence code changes them.";

    /// <summary>The Machine ID shown to the supplier (XXXX-XXXX-XXXX-XXXX) from a Windows MachineGuid.</summary>
    public static string MachineId(string machineGuid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineGuid);
        var hash = SHA256.HashData([.. MachineDomain, .. Encoding.UTF8.GetBytes(machineGuid.ToLowerInvariant())]);
        var hex = Convert.ToHexString(hash, 0, 8);
        return string.Join('-', Enumerable.Range(0, 4).Select(i => hex.Substring(i * 4, 4)));
    }

    /// <summary>This computer's Machine ID, or null when Windows does not give one.</summary>
    public static string? ThisMachineId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") is string guid && guid.Trim().Length > 0 ? MachineId(guid) : null;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads a code for <paramref name="machineId"/>: the code, or why it is refused (in words for the operator).</summary>
    public static (MachineLockCode? Code, string? Problem) Read(string? text, string? machineId, byte[]? publicKey = null)
    {
        const string NotACode = "This is not a machine lock code. Copy the whole code from your supplier: it starts with STML.";
        if (machineId is null || ParseMachineId(machineId) is not { } machine)
        {
            return (null, "This computer has no Machine ID, so no code can be checked.");
        }

        if (string.IsNullOrWhiteSpace(text) || text.Length > 400)
        {
            return (null, NotACode);
        }

        var compact = new string(text.Where(c => c != '-' && !char.IsWhiteSpace(c)).Select(char.ToUpperInvariant).ToArray());
        if (!compact.StartsWith(Prefix, StringComparison.Ordinal) || FromBase32(compact[Prefix.Length..]) is not { Length: PayloadLength + SignatureLength } bytes)
        {
            return (null, NotACode);
        }

        var payload = bytes[..PayloadLength];
        var signature = bytes[PayloadLength..];
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(publicKey ?? PublicKey, 0));
        var signed = SignedDomain.Concat(payload).ToArray();
        verifier.BlockUpdate(signed, 0, signed.Length);
        if (!verifier.VerifySignature(signature))
        {
            return (null, "This code is not genuine (a character may be wrong). Copy it again from your supplier's message.");
        }

        // >B 8s B I H: version, machine, kind, issued (minutes since 2026-01-01 UTC), last day (days since 2026-01-01).
        var version = payload[0];
        var kind = (MachineLockKind)payload[9];
        var minutes = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(10, 4));
        var until = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(14, 2));
        if (version != 1 || kind is not (MachineLockKind.Until or MachineLockKind.Permanent) || (kind == MachineLockKind.Permanent) != (until == NoEnd))
        {
            return (null, "This code is for a newer Smart Track. Update Smart Track, or ask your supplier.");
        }

        if (!payload.AsSpan(1, 8).SequenceEqual(machine))
        {
            return (null, $"This code is for another computer. This computer's Machine ID is {machineId}: send it to your supplier.");
        }

        var issued = Epoch.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddMinutes(minutes);
        return (new MachineLockCode(kind, kind == MachineLockKind.Permanent ? DateOnly.MaxValue : Epoch.AddDays(until), issued, Format(bytes)), null);
    }

    /// <summary>The 16 bytes a code signs (for the supplier's tool and the tests).</summary>
    public static byte[] Payload(string machineId, MachineLockKind kind, DateOnly until, DateTime issuedUtc)
    {
        var machine = ParseMachineId(machineId) ?? throw new ArgumentException("Not a Machine ID.", nameof(machineId));
        var payload = new byte[PayloadLength];
        payload[0] = 1;
        machine.CopyTo(payload, 1);
        payload[9] = (byte)kind;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(10, 4),
            checked((uint)(issuedUtc - Epoch.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).TotalMinutes));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(14, 2),
            kind == MachineLockKind.Permanent ? NoEnd : checked((ushort)(until.DayNumber - Epoch.DayNumber)));
        return payload;
    }

    /// <summary>The bytes the signature covers: the domain, then the payload.</summary>
    public static byte[] Signed(byte[] payload) => [.. SignedDomain, .. payload];

    /// <summary>"STML-XXXX-XXXX-…" from the payload and its signature.</summary>
    public static string Format(byte[] payloadAndSignature)
    {
        var encoded = ToBase32(payloadAndSignature);
        return Prefix + "-" + string.Join('-', encoded.Chunk(8).Select(chunk => new string(chunk)));
    }

    private static byte[]? ParseMachineId(string text)
    {
        var hex = text.Trim().Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 16 || !hex.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        return Convert.FromHexString(hex);
    }

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static string ToBase32(byte[] data)
    {
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }

    private static byte[]? FromBase32(string text)
    {
        if (text.Length % 8 != 0)
        {
            return null;
        }

        var data = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            var value = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                return null;
            }

            buffer = ((buffer << 5) | value) & 0xFFFF;
            bits += 5;
            if (bits >= 8)
            {
                data.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return data.ToArray();
    }

    // --- the decision ------------------------------------------------------------------------------------------------

    /// <summary>
    /// What the lock does now: the status to show, the writes to D240..D242 (only those that differ), and the latest PLC
    /// date seen to keep. <paramref name="words"/> holds SD8016..SD8018 and D240..D242 as read.
    /// <paramref name="trustSeen"/> is false right after a new code: its issue day replaces the dates seen before (the
    /// supplier gives a new code once the clock is right again).
    /// </summary>
    public static MachineLockPlan Plan(MachineLockCode? code, DateOnly? keptSeen, IReadOnlyDictionary<string, short> words, bool trustSeen = true)
    {
        ArgumentNullException.ThrowIfNull(words);
        short Word(string device) => words.TryGetValue(device, out var value) ? value : (short)0;
        var year = Word("SD8018");
        var date = Date(year, Word("SD8017"), Word("SD8016"));
        var year240 = Word(YearRegister);
        var kept = Word(MarkRegister) == Marker;
        var plcSeen = kept && trustSeen && Word(SeenRegister) is > 0 and var days ? Epoch.AddDays(days) : (DateOnly?)null;
        var writes = new List<(string Device, short Value)>();

        void Want(string device, short value)
        {
            if (Word(device) != value)
            {
                writes.Add((device, value));
            }
        }

        if (code is null)
        {
            if (!kept)
            {
                return new(new(MachineLockState.Off, date, null, 0, "", "No licence code on this computer: Smart Track does not change the machine lock date."), writes, null);
            }

            if (year240 >= PermanentYear)
            {
                return new(new(MachineLockState.Permanent, date, null, 0, "", "The machine is unlocked for good."), writes, null);
            }

            Want(YearRegister, LockYear(year));
            return new(new(MachineLockState.NoCode, date, null, 0, LockedText,
                "This machine's lock is kept by Smart Track, but this computer has no licence code. Enter the code from your supplier."), writes, null);
        }

        var floor = Max(trustSeen ? keptSeen : null, plcSeen, code.IssuedDay.AddDays(-1));
        if (date is null || date < floor)
        {
            Want(YearRegister, LockYear(year));
            Want(MarkRegister, Marker);
            Want(SeenRegister, (short)Math.Clamp(floor!.Value.DayNumber - Epoch.DayNumber, 1, short.MaxValue));
            var shows = date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? $"year {year}";
            return new(new(MachineLockState.ClockBack, date, code.Until, 0, LockedText,
                $"The PLC clock shows {shows}, earlier than {floor!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} seen before. "
                + "Set the PLC clock right; then your supplier gives a new code."), writes, floor);
        }

        var today = date.Value;
        Want(MarkRegister, Marker);
        Want(SeenRegister, (short)Math.Clamp(today.DayNumber - Epoch.DayNumber, 1, short.MaxValue));
        if (code.Kind == MachineLockKind.Permanent)
        {
            Want(YearRegister, PermanentYear);
            return new(new(MachineLockState.Permanent, today, null, 0, "", "The machine is unlocked for good."), writes, today);
        }

        if (today > code.Until)
        {
            Want(YearRegister, LockYear(year));
            return new(new(MachineLockState.Expired, today, code.Until, 0, LockedText,
                $"The licence ended on {code.Until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}."), writes, today);
        }

        Want(YearRegister, (short)(code.Until.Year + 1));
        var left = code.Until.DayNumber - today.DayNumber;
        var until = code.Until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return left <= ReminderDays
            ? new(new(MachineLockState.Reminder, today, code.Until, left, ReminderText(left), $"The licence runs until {until} (the last day)."), writes, today)
            : new(new(MachineLockState.Ok, today, code.Until, left, "", $"The licence runs until {until} (the last day), {left} days from now."), writes, today);
    }

    public const string LockedText = "Machine locked. Please contact your supplier.";

    public static string ReminderText(int daysLeft) => daysLeft switch
    {
        0 => "Licence expires today. Please contact your supplier.",
        1 => "Licence expires in 1 day. Please contact your supplier.",
        _ => $"Licence expires in {daysLeft.ToString(CultureInfo.InvariantCulture)} days. Please contact your supplier.",
    };

    // The PLC's own year, so its "year >= D240" holds at once (at least 1, so a clock reading 0 also locks).
    private static short LockYear(short year) => Math.Max((short)1, year);

    private static DateOnly? Date(int year, int month, int day) =>
        year is >= 2000 and <= 2099 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateOnly(year, month, day) : null;

    private static DateOnly? Max(params DateOnly?[] dates) => dates.Where(date => date is not null).Max();
}

public enum MachineLockState
{
    /// <summary>Not read from the PLC yet (not connected, or simulated data).</summary>
    Unknown,
    /// <summary>No code here and the PLC's lock is not kept by Smart Track: nothing is changed.</summary>
    Off,
    Ok,
    Reminder,
    Permanent,
    Expired,
    ClockBack,
    NoCode,
}

/// <summary>The machine lock as last decided: what the MACHINE page and Settings show.</summary>
public sealed record MachineLockStatus(MachineLockState State, DateOnly? PlcDate, DateOnly? Until, int DaysLeft, string Message, string Detail)
{
    public static readonly MachineLockStatus Unknown = new(MachineLockState.Unknown, null, null, 0, "", "The PLC has not been read yet.");

    public bool Locked => State is MachineLockState.Expired or MachineLockState.ClockBack or MachineLockState.NoCode;

    /// <summary>Shown on the MACHINE page: the reminder, or the lock.</summary>
    public bool Shown => Locked || State == MachineLockState.Reminder;
}

public sealed record MachineLockPlan(MachineLockStatus Status, IReadOnlyList<(string Device, short Value)> Writes, DateOnly? Seen);

/// <summary>The code entered on this computer and the latest PLC date seen (machine-lock.json in the client state folder).</summary>
public sealed class MachineLockStore(string directory)
{
    public const string FileName = "machine-lock.json";
    private const int Format = 1;

    public sealed record Kept(string? Code, DateOnly? Seen, bool Fresh);

    private sealed record Stored(int Format, string? Code, string? Seen, bool Fresh);

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public Kept Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) is { Format: Format } stored)
            {
                var seen = DateOnly.TryParseExact(stored.Seen, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : (DateOnly?)null;
                return new(stored.Code, seen, stored.Fresh);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }

        return new(null, null, false);
    }

    /// <summary>False when it could not be written.</summary>
    public bool Save(Kept kept)
    {
        ArgumentNullException.ThrowIfNull(kept);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(Format, kept.Code,
                kept.Seen?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), kept.Fresh), new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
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

/// <summary>A write of the machine lock (D240..D242), for the Audit log.</summary>
public sealed class MachineLockWriteEventArgs(IReadOnlyList<(string Device, short Value)> writes, bool ok, string message) : EventArgs
{
    public IReadOnlyList<(string Device, short Value)> Writes { get; } = writes;
    public bool Ok { get; } = ok;
    public string Message { get; } = message;
}

/// <summary>
/// Keeps the machine lock while Smart Track runs, whatever page is shown: every <see cref="Interval"/> it reads the PLC
/// clock and D240..D242 and writes what <see cref="MachineLock.Plan"/> decides. Writes even when operating is off on the
/// MACHINE page (the lock is not an operation), never with simulated data. Codes are entered with <see cref="Enter"/>.
/// </summary>
public sealed class MachineLockWatch : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly MachineMonitor _monitor;
    private readonly MachineLockStore _store;
    private readonly TimeProvider _time;
    private readonly byte[]? _publicKey;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly object _gate = new();
    private MachineLockStatus _status = MachineLockStatus.Unknown;
    private Task? _loop;

    public MachineLockWatch(MachineMonitor monitor, MachineLockStore store, TimeProvider time, string? machineId, byte[]? publicKey = null)
    {
        _monitor = monitor;
        _store = store;
        _time = time;
        _publicKey = publicKey;
        MachineId = machineId;
    }

    /// <summary>This computer's Machine ID (the supplier's tool needs it), or null.</summary>
    public string? MachineId { get; }

    public MachineLockStatus Status { get { lock (_gate) { return _status; } } }

    /// <summary>The code in use here, or null.</summary>
    public MachineLockCode? Code => MachineLock.Read(_store.Load().Code, MachineId, _publicKey).Code;

    /// <summary>The status changed; raised on a background thread.</summary>
    public event EventHandler? Changed;

    /// <summary>D240..D242 were written (or a write failed); raised on a background thread.</summary>
    public event EventHandler<MachineLockWriteEventArgs>? Wrote;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>
    /// Takes a code from the supplier: genuine, for this computer, and newer than the one in use. Its issue day then
    /// replaces the dates seen before. Null when taken, otherwise why not.
    /// </summary>
    public string? Enter(string? text)
    {
        var (code, problem) = MachineLock.Read(text, MachineId, _publicKey);
        if (code is null)
        {
            return problem;
        }

        var kept = _store.Load();
        if (MachineLock.Read(kept.Code, MachineId, _publicKey).Code is { } current && code.IssuedUtc <= current.IssuedUtc)
        {
            return code.Text == current.Text ? "This code is already in use." : "This code is older than the one in use. Ask your supplier for a new code.";
        }

        if (!_store.Save(new(code.Text, null, true)))
        {
            return "The code could not be kept in the client state folder.";
        }

        _ = Task.Run(() => CheckAsync(_stop.Token));
        return null;
    }

    /// <summary>Reads the PLC and applies the lock now (also every <see cref="Interval"/>).</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (_monitor.IsSimulated)
        {
            Publish(MachineLockStatus.Unknown with { Detail = "Simulated data: the machine lock is checked only with the PLC connected." });
            return;
        }

        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var kept = _store.Load();
            var code = MachineLock.Read(kept.Code, MachineId, _publicKey).Code;
            var devices = MachineLock.ClockRegisters.Concat([MachineLock.YearRegister, MachineLock.MarkRegister, MachineLock.SeenRegister]).ToList();
            var words = await _monitor.ReadWordsAsync(devices, cancellationToken).ConfigureAwait(false);
            var plan = MachineLock.Plan(code, kept.Seen, words, trustSeen: !kept.Fresh);
            var written = true;
            if (plan.Writes.Count > 0)
            {
                var (ok, message) = await _monitor.WriteLockAsync(plan.Writes, cancellationToken).ConfigureAwait(false);
                written = ok;
                Wrote?.Invoke(this, new MachineLockWriteEventArgs(plan.Writes, ok, message));
            }

            if (code is not null && (plan.Seen != kept.Seen || (kept.Fresh && written)))
            {
                _store.Save(new(kept.Code, plan.Seen, kept.Fresh && !written));
            }

            Publish(plan.Status);
        }
        finally
        {
            _checking.Release();
        }
    }

    private void Publish(MachineLockStatus status)
    {
        bool changed;
        lock (_gate)
        {
            changed = _status != status;
            _status = status;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (MachineReadException)
            {
                // Not connected: the status stays as last read, and the next try is in a moment.
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or KeyNotFoundException)
            {
            }

            try
            {
                await Task.Delay(Interval, _time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
