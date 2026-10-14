using System.Globalization;
using System.Text.Json;

namespace SmartTrack.ClientCore.Production;

public enum ProfileSaveState
{
    /// <summary>The request was sent and no answer has arrived yet.</summary>
    InFlight,

    /// <summary>
    /// The request ended without a known outcome, or the application stopped
    /// while it was under way. It may or may not have been stored. Nothing this
    /// client can read from the backend settles that.
    /// </summary>
    Unknown,

    /// <summary>
    /// The backend answered the request itself: the version was stored. The
    /// profile has not been read back from the backend successfully yet.
    /// </summary>
    RefreshRequired,
}

/// <summary>
/// A save of Product limits that this client sent and that is not settled.
/// Configuration data only: no credential, no Barcode, no scan or dispatch state.
/// </summary>
/// <param name="OperationId">Made by this client for its own record. The backend does not know it.</param>
/// <param name="BaselineVersion">The highest version number the backend had just before the save was sent.</param>
/// <param name="ConfirmedVersion">The version number the backend returned, when it answered.</param>
public sealed record UnresolvedProfileSave(
    Guid OperationId,
    Guid ProductId,
    string ProductCode,
    decimal MinimumScore,
    int ExpectedCount,
    int BaselineVersion,
    ProfileSaveState State,
    int? ConfirmedVersion,
    DateTimeOffset StartedAt);

/// <summary>
/// The durable record of saves of Product limits that are not settled, and the
/// reason Start is refused for their Products.
///
/// A save is written here before its request is sent; if it cannot be written,
/// the request is not sent. The entry stays while the request is under way and
/// while its outcome is unknown, across restarts of the application. It is
/// removed only by the backend's own answer to that request: a refusal, or a
/// success followed by a successful reading of the profile.
///
/// Nothing else removes it. In particular no reading of the version history
/// does: another client can save the same limits, so matching values or a higher
/// version number do not show that this save was stored, and their absence does
/// not show that it will not still arrive. There is no operator override.
///
/// Fail closed: a record that exists but cannot be read blocks every Product
/// and is not overwritten. "No record" is accepted only when the folder exists
/// and can be read and opening the file reports that it is not there; an access
/// error, a missing or unreadable folder, or any other I/O error is a fault, not
/// an empty record. This record is separate from the production session, which
/// is never stored: the selection, the Batch lock and a running state are not in it.
///
/// It can only be built over a folder this process owns
/// (<see cref="StateDirectoryLock"/>): no second running client reads the same
/// record into a separate memory.
/// </summary>
public sealed class ProfileSaveGuard
{
    public const string FileName = "unresolved-profile-saves.json";

    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly IStateFileSystem _files;
    private readonly Dictionary<Guid, UnresolvedProfileSave> _saves = [];
    private readonly HashSet<Guid> _notCleared = [];

    /// <param name="owner">The ownership of the state folder, taken before anything is read from it.</param>
    public ProfileSaveGuard(StateDirectoryLock owner, TimeProvider time, IStateFileSystem? files = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _time = time;
        _files = files ?? StateFileSystem.Instance;
        FilePath = Path.Combine(owner.Directory, FileName);
        Load();
    }

    /// <summary>The per-user local folder of the application's own state.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartTrackV2", "state");

    public string FilePath { get; }

    /// <summary>Set when the record exists and cannot be read. Everything is blocked then.</summary>
    public string? Fault { get; private set; }

    /// <summary>Raised after any change. Any thread.</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<UnresolvedProfileSave> All
    {
        get { lock (_gate) { return [.. _saves.Values.OrderBy(save => save.StartedAt)]; } }
    }

    public UnresolvedProfileSave? For(Guid productId)
    {
        lock (_gate) { return _saves.GetValueOrDefault(productId); }
    }

    /// <summary>Why Start is refused for a Product because of this record, or null.</summary>
    public string? BlockerFor(Guid productId)
    {
        lock (_gate)
        {
            if (Fault is not null)
            {
                return Fault;
            }

            if (!_saves.TryGetValue(productId, out var save))
            {
                return null;
            }

            if (_notCleared.Contains(productId))
            {
                return "A settled profile save could not be removed from the local safety record. Start stays blocked"
                    + " for this Product until Read backend profile succeeds in removing it.";
            }

            return save.State switch
            {
                ProfileSaveState.InFlight => "Profile save in progress. Wait for confirmation before starting.",
                ProfileSaveState.RefreshRequired =>
                    $"The limits were saved as version {save.ConfirmedVersion?.ToString(CultureInfo.InvariantCulture)},"
                    + " but the profile has not been read back from the backend yet. Use Read backend profile in"
                    + " Product Profiles.",
                _ => "The outcome of a profile save for this Product is unknown and cannot be established from this"
                     + " client. Start stays blocked for this Product.",
            };
        }
    }

    /// <summary>
    /// Records a save before its request is sent. Refused when the record cannot
    /// be written: the caller must then not send the request.
    /// </summary>
    internal ConsoleResult TryBegin(
        Guid productId, string productCode, decimal minimumScore, int expectedCount, int baselineVersion)
    {
        lock (_gate)
        {
            if (Fault is not null)
            {
                return ConsoleResult.Refused($"Not saved: {Fault}");
            }

            if (_saves.TryGetValue(productId, out var earlier))
            {
                return ConsoleResult.Refused(earlier.State == ProfileSaveState.InFlight
                    ? "Not saved: a save for this Product is already in progress."
                    : "Not saved: an earlier save for this Product is not settled. No further save is sent for it.");
            }

            var save = new UnresolvedProfileSave(
                Guid.NewGuid(), productId, productCode, minimumScore, expectedCount, baselineVersion,
                ProfileSaveState.InFlight, null, _time.GetUtcNow());
            _saves[productId] = save;
            if (Persist() is { } problem)
            {
                // Not on disk: a restart would forget it. So it is not sent at all.
                _saves.Remove(productId);
                return ConsoleResult.Refused(
                    $"Not saved and not sent: the local safety record could not be written ({problem}).");
            }
        }

        OnChanged();
        return ConsoleResult.Done();
    }

    /// <summary>The request ended without a known outcome.</summary>
    internal void MarkUnknown(Guid productId)
    {
        lock (_gate)
        {
            if (!_saves.TryGetValue(productId, out var save))
            {
                return;
            }

            _saves[productId] = save with { State = ProfileSaveState.Unknown };
            // If this cannot be written the file still says "in flight", which is
            // read as unknown after a restart.
            Persist();
        }

        OnChanged();
    }

    /// <summary>The backend answered the request with the stored version.</summary>
    internal void MarkRefreshRequired(Guid productId, int confirmedVersion)
    {
        lock (_gate)
        {
            if (!_saves.TryGetValue(productId, out var save))
            {
                return;
            }

            _saves[productId] = save with { State = ProfileSaveState.RefreshRequired, ConfirmedVersion = confirmedVersion };
            // If this cannot be written the file still says "in flight": stricter after a restart.
            Persist();
        }

        OnChanged();
    }

    /// <summary>
    /// Removes a settled save. Only for an outcome the backend itself gave to
    /// that request. If the record cannot be updated the entry stays and keeps
    /// blocking.
    /// </summary>
    internal ConsoleResult Clear(Guid productId)
    {
        ConsoleResult result;
        lock (_gate)
        {
            if (!_saves.Remove(productId, out var save))
            {
                return ConsoleResult.Done();
            }

            string? problem;
            try
            {
                problem = Persist();
            }
            catch
            {
                // Not a storage failure Persist reports: the entry is put back and
                // keeps blocking before the error goes on. Never a successful clear.
                _saves[productId] = save;
                _notCleared.Add(productId);
                throw;
            }

            if (problem is not null)
            {
                _saves[productId] = save;
                _notCleared.Add(productId);
                result = ConsoleResult.Refused(
                    $"The local safety record could not be updated ({problem}). Start stays blocked for this Product.");
            }
            else
            {
                _notCleared.Remove(productId);
                result = ConsoleResult.Done();
            }
        }

        OnChanged();
        return result;
    }

    private void Load()
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        string text;
        try
        {
            // The folder must exist and be readable before "no file" may mean
            // "nothing was recorded". A folder that cannot be created, listed or
            // reached is a fault here, never an empty record.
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
                // Reported absent by the open itself, in a folder that exists and
                // can be read: nothing was recorded here yet.
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            // Includes a folder that is not found at the moment of the open, a
            // sharing violation and a denied read.
            SetFault(ex);
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoredFile>(text, Json);
            if (stored is not { Format: Format, Saves: not null })
            {
                throw new InvalidDataException("unknown format");
            }

            foreach (var item in stored.Saves)
            {
                if (item is null || item.ProductId == Guid.Empty || item.OperationId == Guid.Empty
                    || !Enum.TryParse<ProfileSaveState>(item.State, out var state) || !Enum.IsDefined(state)
                    || _saves.ContainsKey(item.ProductId))
                {
                    throw new InvalidDataException("invalid entry");
                }

                // A save that was under way when the application stopped: its
                // answer was never seen, so its outcome is unknown.
                _saves[item.ProductId] = new UnresolvedProfileSave(
                    item.OperationId, item.ProductId, item.ProductCode ?? "", item.MinimumScore, item.ExpectedCount,
                    item.BaselineVersion, state == ProfileSaveState.InFlight ? ProfileSaveState.Unknown : state,
                    item.ConfirmedVersion, item.StartedAt);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
        {
            SetFault(ex);
        }
    }

    private void SetFault(Exception ex)
    {
        // Unreadable is not the same as empty. Nothing is assumed, and nothing is
        // written over the record. The message names the file and the kind of
        // error, never its content.
        _saves.Clear();
        Fault = $"The local safety record of unsettled profile saves cannot be read ({FileName},"
            + $" {ex.GetType().Name}). Start is blocked for every Product and no profile save is sent until the"
            + " record and its folder have been examined.";
    }

    // Callers hold the lock. Returns null when the record is on disk, otherwise why it is not.
    private string? Persist()
    {
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            _files.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var stored = new StoredFile
            {
                Format = Format,
                Saves =
                [
                    .. _saves.Values.Select(save => new StoredSave
                    {
                        OperationId = save.OperationId,
                        ProductId = save.ProductId,
                        ProductCode = save.ProductCode,
                        MinimumScore = save.MinimumScore,
                        ExpectedCount = save.ExpectedCount,
                        BaselineVersion = save.BaselineVersion,
                        State = save.State.ToString(),
                        ConfirmedVersion = save.ConfirmedVersion,
                        StartedAt = save.StartedAt,
                    }),
                ],
            };
            using (var stream = _files.CreateNew(temporary))
            {
                JsonSerializer.Serialize(stream, stored, Json);
                // On the disk, not only in a cache, before it replaces the old record.
                if (stream is FileStream file)
                {
                    file.Flush(flushToDisk: true);
                }
                else
                {
                    stream.Flush();
                }
            }

            // One step: a reader sees the old record or the new one, never a part of either.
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

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private sealed class StoredFile
    {
        public int Format { get; set; }
        public List<StoredSave?>? Saves { get; set; }
    }

    private sealed class StoredSave
    {
        public Guid OperationId { get; set; }
        public Guid ProductId { get; set; }
        public string? ProductCode { get; set; }
        public decimal MinimumScore { get; set; }
        public int ExpectedCount { get; set; }
        public int BaselineVersion { get; set; }
        public string? State { get; set; }
        public int? ConfirmedVersion { get; set; }
        public DateTimeOffset StartedAt { get; set; }
    }
}
