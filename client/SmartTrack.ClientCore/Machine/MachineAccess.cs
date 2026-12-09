using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// The password levels of the Machine page, as on the machine's Delta HMI (its Password screen): 0 USER1 (no password)
/// up to 7 SYSADMIN. A row of a machine profile needs its <see cref="MachineItem.Level"/> to be operated; changing the
/// Machine settings (Machine link, Machine profiles, editing the MACHINE page) needs SYSADMIN, like the HMI's system screens.
/// </summary>
public static class MachineLevels
{
    public const int Lowest = 0;
    public const int Top = 7;

    /// <summary>The highest level whose password can be set: 1..5. DEVICE (6) has none; SYSADMIN (7) has a fixed one.</summary>
    public const int Changeable = 5;

    public static readonly IReadOnlyList<string> Names = ["USER1", "USER2", "USER3", "SUPERVISOR", "ENGINEER", "ADMIN", "DEVICE", "SYSADMIN"];

    public static string Name(int level) => level is >= Lowest and <= Top ? Names[level] : level.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"3", "SUPERVISOR" (any case) or empty (USER1); null when it is neither.</summary>
    public static int? Parse(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return Lowest;
        }

        if (int.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return number is >= Lowest and <= Top ? number : null;
        }

        for (var i = 0; i < Names.Count; i++)
        {
            if (string.Equals(Names[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return null;
    }
}

/// <summary>
/// The passwords of the levels 1..7, in the client state folder as machine-passwords.json: only a salted PBKDF2 hash of
/// each, never the password. A level without a password cannot be unlocked. Forgotten passwords: delete the file (the
/// levels are then unprotected until set again).
/// </summary>
public sealed class MachinePasswordStore(string directory)
{
    public const string FileName = "machine-passwords.json";
    public const int MinLength = 4;
    public const int MaxLength = 32;
    private const int Iterations = 100_000;

    private sealed record Entry(string Salt, string Hash, int Iterations);

    private sealed record Stored(int Format, Dictionary<string, Entry> Levels);

    private readonly object _gate = new();

    public string FilePath { get; } = Path.Combine(directory, FileName);

    // SYSADMIN's password, fixed (the Owner's choice): its SHA-256, so the code does not show it.
    private static readonly byte[] FixedHash = Convert.FromHexString("EB57F949956CC9F3C32EB7F249BBE56A74C253015AF4DDDB0C98CDE49157CBD0");

    /// <summary>The password is SYSADMIN's fixed one.</summary>
    public static bool IsFixed(string? password) =>
        password is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(password)), FixedHash);

    /// <summary>The levels with a password: those set (1..5) and SYSADMIN (fixed).</summary>
    public IReadOnlyList<int> Levels()
    {
        lock (_gate)
        {
            return Read().Levels.Keys.Select(key => MachineLevels.Parse(key)).OfType<int>()
                .Where(level => level is > MachineLevels.Lowest and <= MachineLevels.Changeable).Append(MachineLevels.Top).Order().ToList();
        }
    }

    public bool IsSet(int level) => Levels().Contains(level);

    /// <summary>The highest level whose password this is, or null.</summary>
    public int? Match(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > MaxLength)
        {
            return null;
        }

        if (IsFixed(password))
        {
            return MachineLevels.Top;
        }

        lock (_gate)
        {
            int? found = null;
            foreach (var (key, entry) in Read().Levels)
            {
                if (MachineLevels.Parse(key) is { } level and > MachineLevels.Lowest and <= MachineLevels.Changeable && Matches(entry, password)
                    && (found is null || level > found))
                {
                    found = level;
                }
            }

            return found;
        }
    }

    /// <summary>Why this password cannot be used, or null.</summary>
    public static string? PasswordProblem(string? password) =>
        password is null || password.Length < MinLength || password.Length > MaxLength
            ? $"A password has {MinLength} to {MaxLength} characters."
            : password.Any(char.IsControl) || password.Trim().Length != password.Length
                ? "A password has no spaces at its ends and no control characters."
                : null;

    /// <summary>Sets (or, with null, removes) the password of a level 1..5. Null when saved, otherwise why not.</summary>
    public string? Set(int level, string? password)
    {
        if (level <= MachineLevels.Lowest)
        {
            return "USER1 has no password.";
        }

        if (level > MachineLevels.Changeable)
        {
            return $"Only the passwords of levels 1 to {MachineLevels.Changeable} can be changed: {MachineLevels.Name(MachineLevels.Top)}'s is fixed.";
        }

        if (password is not null && PasswordProblem(password) is { } problem)
        {
            return problem;
        }

        if (IsFixed(password))
        {
            return $"{MachineLevels.Name(MachineLevels.Top)} has this password already: each level needs its own.";
        }

        lock (_gate)
        {
            var stored = Read();
            var levels = new Dictionary<string, Entry>(stored.Levels, StringComparer.Ordinal);
            if (password is not null)
            {
                foreach (var (key, entry) in levels)
                {
                    if (MachineLevels.Parse(key) is { } other && other != level && Matches(entry, password))
                    {
                        return $"{MachineLevels.Name(other)} has this password already: each level needs its own.";
                    }
                }

                var salt = RandomNumberGenerator.GetBytes(16);
                levels[level.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                    new Entry(Convert.ToBase64String(salt), Convert.ToBase64String(Hash(password, salt, Iterations)), Iterations);
            }
            else
            {
                levels.Remove(level.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            return Write(new Stored(1, levels));
        }
    }

    private static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private static bool Matches(Entry entry, string password)
    {
        try
        {
            var expected = Convert.FromBase64String(entry.Hash);
            return entry.Iterations is >= 10_000 and <= 10_000_000
                && CryptographicOperations.FixedTimeEquals(Hash(password, Convert.FromBase64String(entry.Salt), entry.Iterations), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private Stored Read()
    {
        try
        {
            if (JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) is { Format: 1, Levels: not null } stored)
            {
                return stored;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }

        return new Stored(1, []);
    }

    private string? Write(Stored stored)
    {
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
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

            return "The password could not be saved in the client state folder.";
        }
    }
}

/// <summary>
/// The level this Smart Track is unlocked to, like the HMI's: USER1 until a password is entered, back to USER1 after
/// <see cref="IdleLimit"/> without an operation or with <see cref="Lock"/>. After five wrong passwords in a row, the
/// next try waits half a minute.
/// </summary>
public sealed class MachineAccess(MachinePasswordStore passwords, TimeProvider time)
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const int Tries = 5;

    private readonly object _gate = new();
    private int _level;
    private DateTimeOffset _last;
    private int _failures;
    private DateTimeOffset _blockedUntil;

    public MachinePasswordStore Passwords => passwords;

    /// <summary>The level changed (unlocked, locked, or locked after being idle).</summary>
    public event EventHandler? Changed;

    public int Level
    {
        get
        {
            Expire();
            lock (_gate)
            {
                return _level;
            }
        }
    }

    /// <summary>A row needing this level may be operated.</summary>
    public bool Allows(int level) => level <= MachineLevels.Lowest || Level >= level;

    /// <summary>
    /// The Machine settings (Machine link, Machine profiles, editing the MACHINE page, the passwords) may be changed: SYSADMIN, or anyone
    /// while SYSADMIN has no password (so that one can be set).
    /// </summary>
    public bool AllowsSettings => !passwords.IsSet(MachineLevels.Top) || Level >= MachineLevels.Top;

    /// <summary>
    /// The password of <paramref name="level"/> may be set or removed: by that level or a higher one (a supervisor manages
    /// the passwords below theirs; only SYSADMIN the SYSADMIN one), or by anyone while SYSADMIN has no password (setup).
    /// </summary>
    public bool AllowsPasswordChange(int level) => !passwords.IsSet(MachineLevels.Top) || Level >= level;

    /// <summary>The settings are protected: SYSADMIN has a password.</summary>
    public bool SettingsProtected => passwords.IsSet(MachineLevels.Top);

    /// <summary>An operation was done: the idle time starts again.</summary>
    public void Touch()
    {
        Expire();
        lock (_gate)
        {
            _last = time.GetUtcNow();
        }
    }

    /// <summary>The level the password unlocks (it replaces the current one), or why not.</summary>
    public (int? Level, string Message) Unlock(string? password)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (now < _blockedUntil)
            {
                return (null, $"Too many wrong passwords: wait {(int)Math.Ceiling((_blockedUntil - now).TotalSeconds)} s.");
            }
        }

        var level = passwords.Match(password);
        lock (_gate)
        {
            if (level is null)
            {
                _failures++;
                if (_failures >= Tries)
                {
                    _failures = 0;
                    _blockedUntil = now + Wait;
                    return (null, "Wrong password. Too many wrong passwords: wait 30 s.");
                }

                return (null, "Wrong password.");
            }

            _failures = 0;
            _level = level.Value;
            _last = now;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return (level, $"Logged in: {MachineLevels.Name(level.Value)}.");
    }

    public void Lock()
    {
        lock (_gate)
        {
            if (_level == MachineLevels.Lowest)
            {
                return;
            }

            _level = MachineLevels.Lowest;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Back to USER1 after IdleLimit without an operation.
    private void Expire()
    {
        lock (_gate)
        {
            if (_level == MachineLevels.Lowest || time.GetUtcNow() - _last < IdleLimit)
            {
                return;
            }

            _level = MachineLevels.Lowest;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
