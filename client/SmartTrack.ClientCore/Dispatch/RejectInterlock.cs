using System.Text.Json;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>What the uncertain-write interlock currently says.</summary>
/// <param name="Latched">True: no Reject is written until an operator resumes.</param>
/// <param name="Reason">Why it latched, for the operator; empty when not latched.</param>
/// <param name="SourceEventId">The event whose write was uncertain, when known.</param>
/// <param name="At">When it latched (wall clock, for the record only).</param>
public sealed record RejectInterlockState(bool Latched, string Reason, Guid? SourceEventId, DateTimeOffset? At);

/// <summary>
/// Blocks every further real Reject write after one whose effect is unknown (UNCERTAIN), until an
/// operator who has checked the product and the machine resumes. Resuming only clears the block:
/// nothing is replayed or resent, and no request is ever queued here.
///
/// Write-ahead: before each device write the request is recorded as in flight, and the record is
/// removed only after the write was acknowledged or is known not to have started. A process that
/// ends during a write (crash, forced termination) therefore leaves the record, and the next start is
/// latched. If the record cannot be written, the write is not made; if it cannot be removed or read,
/// the interlock latches (fail closed).
///
/// Kept in the client state folder (one client per folder, <see cref="StateDirectoryLock"/>).
/// Not shared between clients using different folders or PCs. Without a file path (tests, FakePLC)
/// it is held in memory only.
/// </summary>
public sealed class RejectInterlock
{
    public const string FileName = "plc-reject-interlock.json";
    private const int Format = 1;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly IStateFileSystem _files;
    private readonly TimeProvider _time;
    private RejectInterlockState _state = new(false, "", null, null);
    private Guid? _inFlight;

    /// <summary>In memory only.</summary>
    public RejectInterlock(TimeProvider? time = null)
        : this(path: null, time, files: null)
    {
    }

    /// <summary>Kept in <paramref name="path"/> (normally the state folder).</summary>
    public RejectInterlock(string? path, TimeProvider? time = null, IStateFileSystem? files = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _files = files ?? StateFileSystem.Instance;
        if (_path is not null)
        {
            _state = Load(_path);
        }
    }

    public static RejectInterlock InStateFolder(StateDirectoryLock owner, TimeProvider time) =>
        new(Path.Combine(owner.Directory, FileName), time);

    public event EventHandler? Changed;

    public RejectInterlockState State { get { lock (_gate) { return _state; } } }

    public bool IsLatched => State.Latched;

    /// <summary>The request whose write is in flight in this process, if any.</summary>
    public Guid? InFlight { get { lock (_gate) { return _inFlight; } } }

    /// <summary>
    /// Records a write as in flight before the device is called. Returns null when recorded; otherwise why
    /// the write must not be made (latched already, or the record could not be written, which latches).
    /// </summary>
    public string? BeginWrite(Guid sourceEventId)
    {
        string? problem;
        lock (_gate)
        {
            if (_state.Latched)
            {
                return "Reject output is blocked.";
            }

            if (_inFlight is not null)
            {
                return "another Reject write is still in flight.";
            }

            problem = Persist(new Stored { Format = Format, InFlightEventId = sourceEventId, InFlightSince = _time.GetUtcNow() });
            if (problem is null)
            {
                _inFlight = sourceEventId;
                return null;
            }

            _state = new(true, $"Reject output BLOCKED: the in-flight record could not be written ({problem}); nothing was written.",
                sourceEventId, _time.GetUtcNow());
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return problem;
    }

    /// <summary>
    /// Ends the in-flight record of a write that was acknowledged or never started. If the record cannot be
    /// removed, the interlock latches: the next start would read the write as unfinished anyway.
    /// </summary>
    public void EndWrite(Guid sourceEventId)
    {
        lock (_gate)
        {
            if (_inFlight != sourceEventId)
            {
                return;
            }

            _inFlight = null;
            if (_state.Latched || _path is null)
            {
                return;
            }

            try
            {
                _files.Delete(_path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _state = new(true, $"Reject output BLOCKED: the in-flight record could not be removed ({ex.GetType().Name}).",
                    sourceEventId, _time.GetUtcNow());
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Latches after an uncertain write. Effective at once in memory; kept on disk where possible.</summary>
    public void Latch(Guid sourceEventId, string reason)
    {
        lock (_gate)
        {
            _inFlight = null;
            var at = _time.GetUtcNow();
            var problem = Persist(new Stored { Format = Format, Latched = true, Reason = reason, SourceEventId = sourceEventId, At = at });
            _state = new(true, problem is null ? reason : reason + $" (The interlock record could not be saved: {problem}.)", sourceEventId, at);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Clears the block after an operator checked the uncertain item. Refused while a write is in flight. Writes
    /// nothing to any device and resends nothing. Returns null when cleared, otherwise why not (it stays latched).
    /// </summary>
    public string? Resume()
    {
        lock (_gate)
        {
            if (!_state.Latched)
            {
                return null;
            }

            if (_inFlight is not null)
            {
                return "a Reject write is still in flight; Reject output stays blocked.";
            }

            if (_path is not null)
            {
                try
                {
                    _files.Delete(_path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    return $"the interlock record could not be removed ({ex.GetType().Name}); Reject output stays blocked.";
                }
            }

            _state = new(false, "", null, null);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    // Callers hold the lock. Null when the record is on disk (or there is no file), otherwise why not.
    private string? Persist(Stored stored)
    {
        if (_path is null)
        {
            return null;
        }

        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            _files.CreateDirectory(Path.GetDirectoryName(_path)!);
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

            _files.Replace(temporary, _path);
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

    private RejectInterlockState Load(string path)
    {
        string text;
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            _files.CreateDirectory(directory);
            _files.VerifyDirectory(directory);
            try
            {
                using var stream = _files.OpenRead(path);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            catch (FileNotFoundException)
            {
                return new(false, "", null, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return Unreadable(ex);
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(text, Json);
            if (stored is { Format: Format, Latched: true })
            {
                return new(true, stored.Reason ?? "An earlier Reject write had an unknown outcome.", stored.SourceEventId, stored.At);
            }

            if (stored is { Format: Format, InFlightEventId: { } inFlight })
            {
                return new(true,
                    $"Reject output BLOCKED: a Reject write (event {inFlight}) was in progress when the client stopped;"
                    + " its outcome is unknown. Check the product and the machine, then resume.",
                    inFlight, stored.InFlightSince);
            }

            throw new InvalidDataException("unknown format");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
        {
            return Unreadable(ex);
        }
    }

    private static RejectInterlockState Unreadable(Exception ex) => new(
        true,
        $"Reject output BLOCKED: the Reject interlock record ({FileName}) cannot be read ({ex.GetType().Name}); it stays"
        + " blocked until an operator resumes it.",
        null, null);

    private sealed class Stored
    {
        public int Format { get; set; }
        public bool Latched { get; set; }
        public string? Reason { get; set; }
        public Guid? SourceEventId { get; set; }
        public DateTimeOffset? At { get; set; }
        public Guid? InFlightEventId { get; set; }
        public DateTimeOffset? InFlightSince { get; set; }
    }
}
