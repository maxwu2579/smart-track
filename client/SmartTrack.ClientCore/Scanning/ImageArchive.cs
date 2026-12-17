using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Scanning;

/// <summary>Where a scan's archived picture is, or why there is none.</summary>
public sealed record ImageLookup(string? Path, string Message)
{
    public bool Found => Path is not null;
}

/// <summary>How much the archive holds (its own pictures only).</summary>
public sealed record ImageArchiveUsage(int Files, long Bytes, DateOnly? Oldest, string? Problem);

/// <summary>
/// Keeps a copy of each camera picture with its scan, so a result can be opened later with its picture.
///
/// The camera preview folder is a mailbox: Smart Track deletes each picture once read, and the preview pairs only the
/// latest result. The archive pairs every result with its picture itself, by image number (the result's Img field and
/// the number at the end of the file name), waits for the scan's decision (for the file name and the RED/NO_READ-only
/// choice; at most <see cref="DecisionWait"/>), and writes the picture as
/// <c>&lt;folder&gt;\yyyy-MM-dd\HHmmss-fff_STATUS_BARCODE_&lt;event id&gt;.jpg</c> (local time of the capture).
///
/// Display only, like the preview: nothing here affects a scan, its decision or a Reject, and every failure is logged
/// and dropped. Cleanup removes only files named as the archive names them, inside its date folders, so a folder
/// chosen by mistake never loses anything else.
/// </summary>
public sealed class ImageArchive : IDisposable
{
    public static readonly TimeSpan PairWindow = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DecisionWait = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(10);
    public const int MaxPending = 200;
    public const long MaxPendingBytes = 150L * 1024 * 1024;
    public const string Undecided = "UNDECIDED";

    private static readonly Regex OwnFile = new(
        @"^\d{6}-\d{3}_[A-Z_]+_[A-Za-z0-9-]*_[0-9a-f]{32}\.(jpg|jpeg|png|bmp)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp" };

    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<int, PendingResult> _results = [];
    private readonly Dictionary<int, PendingImage> _images = [];
    private readonly Dictionary<Guid, Paired> _paired = [];
    private readonly Dictionary<Guid, (string Status, long At)> _decisions = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Task? _worker;
    private long _pendingBytes;
    private long _lastCleanup = long.MinValue;
    private volatile bool _cleanupRequested = true;
    private volatile ImageArchiveSettings _settings;

    private sealed record PendingResult(Guid EventId, string Barcode, DateTimeOffset CapturedAt, long At);

    private sealed record PendingImage(byte[] Bytes, string Extension, long At);

    private sealed record Paired(PendingResult Result, PendingImage Image, long At);

    public ImageArchive(ImageArchiveSettingsStore store, TimeProvider? time = null, ILogger<ImageArchive>? logger = null)
        : this(store.Load(), time, logger, startWorker: true)
    {
        Store = store;
    }

    /// <summary>For tests: given settings, and no background worker (call <see cref="ProcessPending"/> and <see cref="Cleanup"/>).</summary>
    public ImageArchive(LoadedImageArchiveSettings loaded, TimeProvider? time = null, ILogger? logger = null, bool startWorker = false)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        _settings = loaded.Settings;
        LoadProblem = loaded.Problem;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        if (startWorker)
        {
            _worker = Task.Run(RunAsync);
        }
    }

    public ImageArchiveSettingsStore? Store { get; }

    public ImageArchiveSettings Settings => _settings;

    /// <summary>Why the saved settings were not used at startup, or null.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Saves and applies new settings; returns why not when they are not valid or not saved.</summary>
    public string? Save(ImageArchiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problem = Store is null ? settings.Problem() : Store.Save(settings);
        if (problem is not null)
        {
            return problem;
        }

        _settings = settings with { Folder = Path.GetFullPath(settings.Folder) };
        LoadProblem = null;
        RequestCleanup();
        return null;
    }

    /// <summary>Asks the worker to clean up now (the size and age limits), instead of at its next interval.</summary>
    public void RequestCleanup()
    {
        _cleanupRequested = true;
        Wake();
    }

    // --- pairing --------------------------------------------------------------

    /// <summary>A scan result, with the image number it carries (its Img field), when it has one.</summary>
    public void OfferResult(Guid eventId, int? number, string barcode, DateTimeOffset capturedAt)
    {
        if (number is not { } n || !_settings.Enabled)
        {
            return;
        }

        lock (_gate)
        {
            var result = new PendingResult(eventId, barcode ?? "", capturedAt, _time.GetTimestamp());
            if (_images.Remove(n, out var image))
            {
                _pendingBytes -= image.Bytes.LongLength;
                Pair(result, image);
            }
            else
            {
                _results[n] = result;
            }

            Trim();
        }

        Wake();
    }

    /// <summary>A picture read from the camera folder; its number is the one at the end of its file name.</summary>
    public void OfferImage(string fileName, byte[] bytes)
    {
        var extension = Path.GetExtension(fileName ?? "");
        if (!_settings.Enabled || bytes is null || bytes.Length == 0 || bytes.LongLength > FolderImageSource.MaxBytes
            || !Extensions.Contains(extension) || ImageNumberMatcher.FileNumber(fileName!) is not { } number)
        {
            return;
        }

        lock (_gate)
        {
            var image = new PendingImage(bytes, extension.ToLowerInvariant(), _time.GetTimestamp());
            if (_results.Remove(number, out var result))
            {
                Pair(result, image);
            }
            else
            {
                if (_images.Remove(number, out var old))
                {
                    _pendingBytes -= old.Bytes.LongLength;
                }

                _images[number] = image;
                _pendingBytes += bytes.LongLength;
            }

            Trim();
        }

        Wake();
    }

    /// <summary>The scan's decision as shown (PASS, RED, NO_READ, UNCONFIRMED…).</summary>
    public void OfferDecision(Guid eventId, string status)
    {
        lock (_gate)
        {
            _decisions[eventId] = (status ?? "", _time.GetTimestamp());
        }

        Wake();
    }

    /// <summary>Writes every pair whose decision is known or whose wait is over, and forgets what can no longer pair.</summary>
    public void ProcessPending()
    {
        List<(Paired Pair, string Status)> ready = [];
        lock (_gate)
        {
            foreach (var (eventId, paired) in _paired.ToList())
            {
                if (_decisions.Remove(eventId, out var decision))
                {
                    ready.Add((paired, decision.Status));
                }
                else if (_time.GetElapsedTime(paired.At) >= DecisionWait)
                {
                    ready.Add((paired, Undecided));
                }
                else
                {
                    continue;
                }

                _paired.Remove(eventId);
                _pendingBytes -= paired.Image.Bytes.LongLength;
            }

            Expire();
        }

        foreach (var (paired, status) in ready)
        {
            Write(paired, status);
        }
    }

    private void Pair(PendingResult result, PendingImage image)
    {
        // The image's bytes stay counted while it waits for its decision (the caller took it out of _images, if there).
        if (_paired.Remove(result.EventId, out var replaced))
        {
            _pendingBytes -= replaced.Image.Bytes.LongLength;
        }

        _paired[result.EventId] = new Paired(result, image, _time.GetTimestamp());
        _pendingBytes += image.Bytes.LongLength;
    }

    private void Expire()
    {
        foreach (var (number, result) in _results.ToList())
        {
            if (_time.GetElapsedTime(result.At) >= PairWindow)
            {
                _results.Remove(number);
            }
        }

        foreach (var (number, image) in _images.ToList())
        {
            if (_time.GetElapsedTime(image.At) >= PairWindow)
            {
                _images.Remove(number);
                _pendingBytes -= image.Bytes.LongLength;
            }
        }

        foreach (var (eventId, decision) in _decisions.ToList())
        {
            if (_time.GetElapsedTime(decision.At) >= PairWindow)
            {
                _decisions.Remove(eventId);
            }
        }
    }

    private void Trim()
    {
        // Bounded: the oldest unpaired entries go first, then the oldest pairs (written without waiting longer).
        while (_results.Count > MaxPending)
        {
            _results.Remove(_results.MinBy(pair => pair.Value.At).Key);
        }

        while (_images.Count > 0 && (_images.Count > MaxPending || _pendingBytes > MaxPendingBytes))
        {
            var oldest = _images.MinBy(pair => pair.Value.At);
            _images.Remove(oldest.Key);
            _pendingBytes -= oldest.Value.Bytes.LongLength;
        }

        while (_decisions.Count > MaxPending * 2)
        {
            _decisions.Remove(_decisions.MinBy(pair => pair.Value.At).Key);
        }
    }

    private void Write(Paired paired, string status)
    {
        var settings = _settings;
        var shown = StatusPart(status);
        if (!settings.Enabled || (settings.Scope == ImageArchiveScope.RejectsOnly && shown == "PASS"))
        {
            return;
        }

        try
        {
            var local = paired.Result.CapturedAt.ToLocalTime();
            var folder = Path.Combine(settings.Folder, local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            var name = $"{local.ToString("HHmmss-fff", CultureInfo.InvariantCulture)}_{shown}_{BarcodePart(paired.Result.Barcode)}"
                       + $"_{paired.Result.EventId:N}{paired.Image.Extension}";
            var path = Path.Combine(folder, name);
            var temporary = path + ".part";
            File.WriteAllBytes(temporary, paired.Image.Bytes);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            _logger.LogWarning("Image archive: a picture could not be saved in {Folder}: {Reason}", settings.Folder, exception.Message);
        }
    }

    internal static string StatusPart(string status)
    {
        var text = (status ?? "").Trim().ToUpperInvariant().Replace(' ', '_');
        return text.Length is > 0 and <= 20 && text.All(c => c is >= 'A' and <= 'Z' or '_') ? text : Undecided;
    }

    internal static string BarcodePart(string barcode)
    {
        var text = new StringBuilder();
        foreach (var c in barcode ?? "")
        {
            if (c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-')
            {
                text.Append(c);
            }

            if (text.Length == 40)
            {
                break;
            }
        }

        return text.Length == 0 ? "EMPTY" : text.ToString();
    }

    // --- lookup ---------------------------------------------------------------

    /// <summary>The scan's picture, or why there is none. <paramref name="status"/> (when known) explains a PASS not kept.</summary>
    public ImageLookup Find(Guid eventId, DateTimeOffset capturedAt, string? status = null)
    {
        var settings = _settings;
        lock (_gate)
        {
            if (_paired.ContainsKey(eventId))
            {
                return new(null, "The picture is being saved. Open the details again in a moment.");
            }
        }

        var folder = settings.Folder;
        try
        {
            var date = DateOnly.FromDateTime(capturedAt.ToLocalTime().DateTime);
            foreach (var day in new[] { date, date.AddDays(-1), date.AddDays(1) })
            {
                var directory = Path.Combine(folder, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                var file = Directory.EnumerateFiles(directory, $"*_{eventId:N}.*")
                    .FirstOrDefault(path => OwnFile.IsMatch(Path.GetFileName(path)));
                if (file is not null)
                {
                    return new(file, "");
                }
            }

            if (!Directory.Exists(folder))
            {
                return new(null, $"No picture: the archive folder {folder} does not exist or cannot be reached.");
            }

            var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
            if (settings.RetentionDays is { } days && date < today.AddDays(-days))
            {
                return new(null, $"No picture: pictures older than {days} day(s) are removed automatically (Settings › Image archive).");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(null, $"No picture: the archive folder {folder} cannot be read ({exception.Message}).");
        }

        if (!settings.Enabled)
        {
            return new(null, "No picture: the image archive is off (Settings › Image archive).");
        }

        if (settings.Scope == ImageArchiveScope.RejectsOnly && StatusPart(status ?? "") == "PASS")
        {
            return new(null, "No picture: only the pictures of RED and NO_READ results are kept (Settings › Image archive).");
        }

        return new(null, "No picture was recorded for this scan: no camera picture arrived for it, it was removed by the "
                         + "size limit, or the archive was off at the time.");
    }

    // --- cleanup and usage ----------------------------------------------------

    /// <summary>Removes the archive's own pictures older than the retention period, then the oldest ones above the size limit.</summary>
    public int Cleanup()
    {
        var settings = _settings;
        var removed = 0;
        try
        {
            if (!Directory.Exists(settings.Folder))
            {
                return 0;
            }

            var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
            var days = DateFolders(settings.Folder).ToList();
            if (settings.RetentionDays is { } retention)
            {
                foreach (var (date, directory) in days.Where(day => day.Date < today.AddDays(-retention)).ToList())
                {
                    foreach (var file in OwnFiles(directory))
                    {
                        removed += Delete(file.FullName) ? 1 : 0;
                    }

                    RemoveIfEmpty(directory);
                    days.Remove((date, directory));
                }
            }

            if (settings.MaxBytes is { } max)
            {
                var files = days.OrderBy(day => day.Date)
                    .SelectMany(day => OwnFiles(day.Directory).OrderBy(file => file.Name, StringComparer.Ordinal))
                    .ToList();
                var total = files.Sum(file => file.Length);
                foreach (var file in files)
                {
                    if (total <= max)
                    {
                        break;
                    }

                    if (Delete(file.FullName))
                    {
                        removed++;
                        total -= file.Length;
                    }
                }

                foreach (var (_, directory) in days)
                {
                    RemoveIfEmpty(directory);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning("Image archive: cleanup of {Folder} failed: {Reason}", settings.Folder, exception.Message);
        }

        if (removed > 0)
        {
            _logger.LogInformation("Image archive: {Count} old picture(s) removed from {Folder}", removed, settings.Folder);
        }

        return removed;
    }

    public ImageArchiveUsage Usage()
    {
        var folder = _settings.Folder;
        try
        {
            if (!Directory.Exists(folder))
            {
                return new(0, 0, null, "The folder does not exist yet: it is created with the first picture.");
            }

            var files = 0;
            long bytes = 0;
            DateOnly? oldest = null;
            foreach (var (date, directory) in DateFolders(folder))
            {
                foreach (var file in OwnFiles(directory))
                {
                    files++;
                    bytes += file.Length;
                    oldest = oldest is null || date < oldest ? date : oldest;
                }
            }

            return new(files, bytes, oldest, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(0, 0, null, "The folder cannot be read: " + exception.Message);
        }
    }

    private static IEnumerable<(DateOnly Date, string Directory)> DateFolders(string folder) =>
        Directory.EnumerateDirectories(folder)
            .Select(directory => (Ok: DateOnly.TryParseExact(Path.GetFileName(directory), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date), Date: date, Directory: directory))
            .Where(day => day.Ok)
            .Select(day => (day.Date, day.Directory));

    private static IEnumerable<FileInfo> OwnFiles(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles().Where(file => OwnFile.IsMatch(file.Name));

    private bool Delete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Image archive: {File} could not be removed: {Reason}", Path.GetFileName(path), exception.Message);
            return false;
        }
    }

    private static void RemoveIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left in place: removed at a later cleanup.
        }
    }

    // --- worker ---------------------------------------------------------------

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException)
        {
            // Already awake, or stopped.
        }
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromMilliseconds(500), _stop.Token).ConfigureAwait(false);
                ProcessPending();
                if (_cleanupRequested || _lastCleanup == long.MinValue || _time.GetElapsedTime(_lastCleanup) >= CleanupInterval)
                {
                    _cleanupRequested = false;
                    _lastCleanup = _time.GetTimestamp();
                    Cleanup();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Image archive: unexpected error; it continues");
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _worker?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Stopping.
        }

        // Pairs already complete are written before exit.
        try
        {
            ProcessPending();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing more to do at exit.
        }

        _stop.Dispose();
        _wake.Dispose();
    }
}
