using System.Security.Cryptography;
using System.Text;

namespace SmartTrack.ClientCore.Production;

/// <summary>The state folder is owned by another running client, or ownership cannot be established.</summary>
public sealed class StateDirectoryUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// Exclusive ownership of one client state folder by one running process.
///
/// The record of unsettled profile saves is read once when a client starts and
/// is then held in memory. Two processes on the same folder would each believe
/// their own copy, so a second process must not get as far as a usable Console.
/// Ownership is a Windows named mutex whose name is derived from the canonical
/// full path of the folder; a static set additionally refuses a second owner
/// inside the same process, where a mutex would simply be acquired again.
///
/// The mutex is held for the lifetime of the owning process and released when
/// it is disposed or when the process ends. If the process crashes, Windows
/// releases it as abandoned and the next client takes it over normally; the
/// durable record is then read again as usual.
///
/// Scope: one folder on one computer. It is not a protection across computers,
/// across Windows users with different folders, or between folders configured
/// differently. Path aliases that a full-path normalisation cannot see (a
/// junction, a mapped drive, a short 8.3 name) are not recognised as the same folder.
/// </summary>
public sealed class StateDirectoryLock : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _identity;
    private int _disposed;

    private StateDirectoryLock(string directory, string identity, Mutex mutex)
    {
        Directory = directory;
        _identity = identity;
        _mutex = mutex;
    }

    /// <summary>The canonical full path of the owned folder.</summary>
    public string Directory { get; }

    /// <summary>
    /// The canonical form of a folder path: full, without a trailing separator,
    /// with one kind of separator. Windows paths are not case-sensitive, so the
    /// identity derived from it ignores case.
    /// </summary>
    public static string Canonical(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var full = Path.GetFullPath(directory.Trim());
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>The name of the mutex for a folder. Equal for every spelling of the same full path.</summary>
    public static string MutexName(string directory)
    {
        var key = Canonical(directory).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        // Global: the same folder used from another Windows session on this computer is refused too.
        return $@"Global\SmartTrackV2.StateDirectory.{hash}";
    }

    /// <summary>
    /// Takes ownership of a folder or throws <see cref="StateDirectoryUnavailableException"/>.
    /// Never waits: a folder in use is refused at once.
    /// </summary>
    public static StateDirectoryLock Acquire(string directory)
    {
        string canonical;
        string name;
        try
        {
            canonical = Canonical(directory);
            name = MutexName(canonical);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or System.Security.SecurityException)
        {
            throw new StateDirectoryUnavailableException(
                $"The client state folder is not a usable path ({ex.GetType().Name}). The client cannot start.");
        }

        var mutex = NamedOwnership.TryAcquire(name, out var inUse, out var failure);
        if (mutex is null)
        {
            throw new StateDirectoryUnavailableException(inUse
                ? InUse
                // Typically: held by another Windows user. Not knowing is not "free".
                : $"Ownership of the client state folder cannot be established ({failure}). Another"
                  + " Smart Track V2 client may be using it. The client cannot start.");
        }

        return new StateDirectoryLock(canonical, name, mutex);
    }

    private const string InUse =
        "Another Smart Track V2 client is already running with the same state folder. Only one client may use it"
        + " at a time, so that saves of Product limits that are not settled cannot be overlooked. Close the other"
        + " client first.";

    public void Dispose()
    {
        // Once, also when disposed concurrently.
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            NamedOwnership.Release(_identity, _mutex);
        }
    }
}

/// <summary>
/// The single-owner protection behind <see cref="StateDirectoryLock"/> and <see cref="RealPlcOutputLock"/>:
/// a Windows named mutex taken without waiting, plus a set that refuses a second owner inside the same process
/// (where the mutex would simply be acquired again). A mutex left by a process that ended without releasing it
/// (a crash) passes to the next owner. Released when disposed or when the process ends.
/// </summary>
internal static class NamedOwnership
{
    private static readonly HashSet<string> OwnedInThisProcess = new(StringComparer.Ordinal);

    /// <summary>
    /// The owned mutex, or null: <paramref name="inUse"/> when another owner holds it, otherwise
    /// <paramref name="failure"/> names why ownership cannot be established. Never waits.
    /// </summary>
    public static Mutex? TryAcquire(string name, out bool inUse, out string? failure)
    {
        inUse = false;
        failure = null;
        lock (OwnedInThisProcess)
        {
            if (OwnedInThisProcess.Contains(name))
            {
                inUse = true;
                return null;
            }

            Mutex mutex;
            try
            {
                mutex = new Mutex(initiallyOwned: false, name, out _);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                failure = ex.GetType().Name;
                return null;
            }

            bool owned;
            try
            {
                owned = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                // The previous owner ended without releasing it (a crash): ownership passes to this process.
                owned = true;
            }

            if (!owned)
            {
                mutex.Dispose();
                inUse = true;
                return null;
            }

            OwnedInThisProcess.Add(name);
            return mutex;
        }
    }

    public static void Release(string name, Mutex mutex)
    {
        lock (OwnedInThisProcess)
        {
            OwnedInThisProcess.Remove(name);
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Released from another thread than the one that took it. Closing the
                // handle below abandons it, and the next owner takes it over.
            }

            mutex.Dispose();
        }
    }
}

/// <summary>The real PLC output is owned by another Smart Track V2 client on this computer.</summary>
public sealed class RealPlcOutputUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// Exclusive ownership of the real Reject output (MX Component) on this computer by one client process.
///
/// The state folder lock protects one folder; two clients with different folders (another Windows user, or a
/// configured <c>SmartTrack:StateDirectory</c>) would each have their own Reject interlock and could both write
/// to the PLC. This lock is taken at startup by every client configured for real PLC writes, whatever its folder,
/// so at most one of them runs. Same protection as the state folder lock (<see cref="NamedOwnership"/>): a Global
/// named mutex, never waited for, released at exit or when the process ends. The interlock record is not a lock.
///
/// Scope: one computer. Not a protection across computers, and not a check that two logical stations of the
/// MX Component utility point at different PLCs (the lock is per computer, not per station).
/// </summary>
public sealed class RealPlcOutputLock : IDisposable
{
    public const string MutexName = @"Global\SmartTrackV2.RealPlcOutput";

    private readonly Mutex _mutex;
    private int _disposed;

    private RealPlcOutputLock(Mutex mutex) => _mutex = mutex;

    /// <summary>Takes ownership or throws <see cref="RealPlcOutputUnavailableException"/>. Never waits.</summary>
    public static RealPlcOutputLock Acquire()
    {
        var mutex = NamedOwnership.TryAcquire(MutexName, out var inUse, out var failure);
        return mutex is not null
            ? new RealPlcOutputLock(mutex)
            : throw new RealPlcOutputUnavailableException(inUse
                ? "Another Smart Track V2 client on this computer already owns the real PLC Reject output. Only one client"
                  + " may write to the PLC; close the other client first."
                : $"Ownership of the real PLC Reject output cannot be established ({failure}). Another Smart Track V2"
                  + " client may be using it. The client cannot start with real PLC writes.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            NamedOwnership.Release(MutexName, _mutex);
        }
    }
}
