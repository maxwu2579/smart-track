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
    private static readonly HashSet<string> OwnedInThisProcess = new(StringComparer.Ordinal);

    private readonly Mutex _mutex;
    private readonly string _identity;
    private bool _disposed;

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

        lock (OwnedInThisProcess)
        {
            if (OwnedInThisProcess.Contains(name))
            {
                throw new StateDirectoryUnavailableException(InUse);
            }

            Mutex mutex;
            try
            {
                mutex = new Mutex(initiallyOwned: false, name, out _);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                // Typically: held by another Windows user. Not knowing is not "free".
                throw new StateDirectoryUnavailableException(
                    $"Ownership of the client state folder cannot be established ({ex.GetType().Name}). Another"
                    + " Smart Track V2 client may be using it. The client cannot start.");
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
                throw new StateDirectoryUnavailableException(InUse);
            }

            OwnedInThisProcess.Add(name);
            return new StateDirectoryLock(canonical, name, mutex);
        }
    }

    private const string InUse =
        "Another Smart Track V2 client is already running with the same state folder. Only one client may use it"
        + " at a time, so that saves of Product limits that are not settled cannot be overlooked. Close the other"
        + " client first.";

    public void Dispose()
    {
        lock (OwnedInThisProcess)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            OwnedInThisProcess.Remove(_identity);
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Released from another thread than the one that took it. Closing the
                // handle below abandons it, and the next owner takes it over.
            }

            _mutex.Dispose();
        }
    }
}
