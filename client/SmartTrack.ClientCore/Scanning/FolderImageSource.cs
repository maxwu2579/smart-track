namespace SmartTrack.ClientCore.Scanning;

public sealed record PreviewImage(byte[] Bytes, string FileName, DateTimeOffset ReceivedAt);

/// <summary>Independent, bounded, local image mailbox. Never emits a scan.</summary>
public sealed class FolderImageSource : IAsyncDisposable
{
    public const long MaxBytes = 20 * 1024 * 1024;
    private readonly string _folder;
    private readonly bool _matchByNumber;
    private readonly HashSet<Stamp> _pendingDeletes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _arrivals = new(StringComparer.OrdinalIgnoreCase);
    private long _arrivalSequence;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly FileSystemWatcher _watcher;
    private readonly Task _worker;
    private readonly TaskCompletionSource _start = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Start()
    {
        _start.TrySetResult();
    }
    private Stamp? _processed;
    private int _skipped;
    private readonly Dictionary<Stamp, DateTime> _unreadable = new();
    private sealed record Stamp(string Path, long Length, DateTime Time);
    public event Action<PreviewImage>? ImageReceived;
    public event Action<string>? StatusChanged;

    public static string? FolderProblem(string folder, string program, string state)
    {
        try
        {
            if (!Path.IsPathFullyQualified(folder) || folder.StartsWith("\\\\", StringComparison.Ordinal)
                || new Uri(folder).IsUnc)
            {
                return "Use an existing local absolute folder.";
            }
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
            {
                return "Network drives are not supported.";
            }
            if (!Directory.Exists(full) || full == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full)!))
            {
                return "Use a dedicated folder, not a drive root.";
            }
            bool Within(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase)
                || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            foreach (var protectedPath in new[] { program, state })
            {
                if (string.IsNullOrWhiteSpace(protectedPath))
                {
                    continue;
                }
                var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath));
                if (Within(p, full) || Within(full, p))
                {
                    return "Program/state folders and their parents are not preview folders.";
                }
            }
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments })
            {
                var p = Environment.GetFolderPath(special);
                if (p.Length == 0)
                {
                    continue;
                }
                p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
                if (full.Equals(p, StringComparison.OrdinalIgnoreCase)
                    || (special is Environment.SpecialFolder.Windows or Environment.SpecialFolder.ProgramFiles or Environment.SpecialFolder.ProgramFilesX86 && Within(full, p)))
                {
                    return "Choose a dedicated image folder outside protected locations.";
                }
            }
            for (var d = new DirectoryInfo(full); d is not null; d = d.Parent)
            {
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return "Linked folders are not supported.";
                }
            }
            return null;
        }
        catch
        {
            return "The image folder could not be checked.";
        }
    }

    public FolderImageSource(string folder, string program, string state, bool matchByNumber = false)
    {
        if (FolderProblem(folder, program, state) is { } reason)
        {
            throw new ArgumentException(reason);
        }
        _folder = Path.GetFullPath(folder);
        _matchByNumber = matchByNumber;
        _watcher = new FileSystemWatcher(_folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
        _watcher.Created += (_, e) => Observe(e.FullPath);
        _watcher.Changed += (_, e) => Observe(e.FullPath);
        _watcher.Renamed += (_, e) => Observe(e.FullPath);
        _watcher.Error += (_, _) => Wake();
        _watcher.EnableRaisingEvents = true;
        _worker = Task.Run(RunAsync);
    }
    private void Observe(string path)
    {
        _arrivals.TryAdd(path, Interlocked.Increment(ref _arrivalSequence));
        Wake();
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Multiple watcher events coalesce into one pass.
        }
    }

    private static bool Supported(string path) =>
        new[] { ".jpg", ".jpeg", ".png", ".bmp" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static Stamp? Inspect(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0
                ? new Stamp(path, file.Length, file.LastWriteTimeUtc)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static int Compare(Stamp a, Stamp b)
    {
        var order = a.Time.CompareTo(b.Time);
        return order != 0 ? order : StringComparer.Ordinal.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path));
    }

    private List<Stamp> Files() => Directory.EnumerateFiles(_folder)
        .Where(Supported)
        .Select(Inspect)
        .OfType<Stamp>()
        .OrderBy(stamp => stamp.Time)
        .ThenBy(stamp => Path.GetFileName(stamp.Path), StringComparer.Ordinal)
        .ToList();

    private void Delete(Stamp stamp)
    {
        try
        {
            if (Inspect(stamp.Path) == stamp)
            {
                File.Delete(stamp.Path);
            }
        }
        catch
        {
            // A failed delete is retried without changing preview or scan state.
        }
    }

    private void Status(string text)
    {
        if (!_stop.IsCancellationRequested)
        {
            StatusChanged?.Invoke(text);
        }
    }

    /// <summary>Pause before a file whose end cannot be recognised is trusted as complete.</summary>
    public static readonly TimeSpan StableDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>Next folder pass after a file was still being written (instead of the 1 s idle wait).</summary>
    public static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(40);

    /// <summary>
    /// Reads a file as soon as it is complete. The share mode refuses the read while any writer (the FTP server)
    /// still has the file open. A file whose JPEG, PNG or BMP end marker is present is used at once; any other
    /// file must stay unchanged for <see cref="StableDelay"/>, as before.
    /// </summary>
    private async Task<(Stamp Stamp, byte[]? Bytes, string? Problem, bool Busy)> ReadStableAsync(Stamp stamp, CancellationToken token)
    {
        if (stamp.Length > MaxBytes)
        {
            return (stamp, null, "Image exceeds 20 MB; skipped.", false);
        }

        try
        {
            var bytes = await ReadOnceAsync(stamp, token).ConfigureAwait(false);
            if (bytes is null)
            {
                return (stamp, null, "Image is still being written; waiting.", true);
            }

            if (ImageFileCheck.LooksComplete(stamp.Path, bytes))
            {
                return (stamp, bytes, null, false);
            }

            await Task.Delay(StableDelay, token).ConfigureAwait(false);
            return Inspect(stamp.Path) == stamp
                ? (stamp, bytes, null, false)
                : (stamp, null, "Image is still being written; waiting.", true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (stamp, null, "Image read timed out.", false);
        }
        catch (IOException)
        {
            return (stamp, null, "Image is unavailable; waiting.", true);
        }
        catch (UnauthorizedAccessException)
        {
            return (stamp, null, "Image cannot be read.", false);
        }
    }

    /// <summary>The file's bytes, or null when it changed since <paramref name="stamp"/> was taken.</summary>
    private static async Task<byte[]?> ReadOnceAsync(Stamp stamp, CancellationToken token)
    {
        if (Inspect(stamp.Path) != stamp)
        {
            return null;
        }

        await using var stream = new FileStream(stamp.Path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, FileOptions.Asynchronous);
        if (stream.Length != stamp.Length || stream.Length > MaxBytes)
        {
            return null;
        }

        var bytes = new byte[(int)stream.Length];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await stream.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
        return Inspect(stamp.Path) == stamp ? bytes : null;
    }

    private void RetryDeletes()
    {
        foreach (var stamp in _pendingDeletes.ToArray())
        {
            if (Inspect(stamp.Path) != stamp)
            {
                _pendingDeletes.Remove(stamp);
                continue;
            }

            Delete(stamp);
            if (!File.Exists(stamp.Path))
            {
                _pendingDeletes.Remove(stamp);
            }
        }
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            await _start.Task.WaitAsync(token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                var busy = false;
                try
                {
                    if (FolderProblem(_folder, "", "") is { } problem)
                    {
                        Status(problem);
                        await Task.Delay(1000, token).ConfigureAwait(false);
                        continue;
                    }

                    RetryDeletes();
                    var files = Files();
                    if (!_matchByNumber && _processed is not null)
                    {
                        foreach (var old in files.Where(f => Compare(f, _processed) <= 0))
                        {
                            Delete(old);
                        }

                        files = Files();
                    }

                    foreach (var file in files)
                    {
                        _arrivals.TryAdd(file.Path, Interlocked.Increment(ref _arrivalSequence));
                    }

                    foreach (var path in _arrivals.Keys.Where(path => !files.Any(f => f.Path == path)))
                    {
                        _arrivals.TryRemove(path, out _);
                    }

                    foreach (var old in _unreadable.Keys.Where(stamp => !files.Contains(stamp)).ToArray())
                    {
                        _unreadable.Remove(old);
                    }

                    var candidates = _matchByNumber
                        ? files.OrderBy(f => _arrivals[f.Path]).ToArray()
                        : files.TakeLast(1).ToArray();
                    foreach (var candidate in candidates)
                    {
                        if (_pendingDeletes.Contains(candidate))
                        {
                            continue;
                        }

                        var read = await ReadStableAsync(candidate, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (read.Bytes is null)
                        {
                            busy |= read.Busy;
                            _unreadable.TryAdd(candidate, DateTime.UtcNow);
                            Status(read.Problem ?? "Image unavailable.");
                            if (DateTime.UtcNow - _unreadable[candidate] >= TimeSpan.FromSeconds(60))
                            {
                                _pendingDeletes.Add(candidate);
                                _unreadable.Remove(candidate);
                                Status($"{++_skipped} unreadable image(s) skipped");
                            }

                            continue;
                        }

                        if (!_matchByNumber && Files().LastOrDefault() is { } newer && Compare(newer, candidate) > 0)
                        {
                            continue;
                        }

                        if (_matchByNumber && ImageNumberMatcher.FileNumber(candidate.Path) is null)
                        {
                            Status($"{++_skipped} image(s) without a valid number skipped");
                        }
                        else
                        {
                            ImageReceived?.Invoke(new PreviewImage(read.Bytes, Path.GetFileName(candidate.Path), DateTimeOffset.Now));
                        }

                        if (_matchByNumber)
                        {
                            // Unlike Latest, another numbered file may belong to a pending result.
                            _pendingDeletes.Add(candidate);
                        }
                        else
                        {
                            _processed = candidate;
                            foreach (var old in files.Where(f => Compare(f, candidate) <= 0))
                            {
                                Delete(old);
                            }
                        }
                    }

                    RetryDeletes();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    Status("Image folder unavailable; retrying.");
                }

                // The watcher may report the last write before the FTP server closes the file: look again soon.
                await _wake.WaitAsync(busy ? BusyRetryDelay : TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown; no new notifications after DisposeAsync completes.
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _watcher.Dispose();
        await _worker.ConfigureAwait(false);
        ImageReceived = null;
        StatusChanged = null;
    }
}
