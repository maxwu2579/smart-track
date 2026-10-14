namespace SmartTrack.ClientCore.Production;

/// <summary>
/// The file operations of the safety record, as a seam: tests put faults in
/// here that the real file system cannot produce on demand. Every method throws
/// what the real one would; none of them hides an error.
/// </summary>
public interface IStateFileSystem
{
    /// <summary>Creates the folder if it does not exist yet. Throws if that cannot be done.</summary>
    void CreateDirectory(string directory);

    /// <summary>Lists the folder, which proves it exists and can be read. Throws otherwise.</summary>
    void VerifyDirectory(string directory);

    /// <summary>Opens a file for reading. <see cref="FileNotFoundException"/> means it is not there.</summary>
    Stream OpenRead(string path);

    /// <summary>Creates a new file for writing; fails if it exists.</summary>
    Stream CreateNew(string path);

    /// <summary>Replaces <paramref name="destination"/> by <paramref name="source"/> in one step.</summary>
    void Replace(string source, string destination);

    void Delete(string path);
}

/// <summary>The real file system.</summary>
public sealed class StateFileSystem : IStateFileSystem
{
    public static StateFileSystem Instance { get; } = new();

    public void CreateDirectory(string directory) => Directory.CreateDirectory(directory);

    public void VerifyDirectory(string directory)
    {
        // Enumerating needs the folder to exist and to be readable; a missing or
        // locked folder throws here instead of looking empty.
        using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
        _ = entries.MoveNext();
    }

    public Stream OpenRead(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    public Stream CreateNew(string path) => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    public void Replace(string source, string destination) => File.Move(source, destination, overwrite: true);

    public void Delete(string path) => File.Delete(path);
}
