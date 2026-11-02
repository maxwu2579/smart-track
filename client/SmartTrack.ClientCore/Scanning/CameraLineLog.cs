using System.Text;

namespace SmartTrack.ClientCore.Scanning;

/// <summary>
/// D13 exception: camera input lines are kept only in this in-memory, current-session
/// ring buffer for operator diagnostics. They are never written to disk, application
/// logs, scan history, exports, or diagnostic ZIPs. Each entry is capped at 512 bytes
/// and the ring holds at most 200 entries.
/// </summary>
public sealed class CameraLineLog
{
    public const int Capacity = 200;
    public const int MaxContentBytes = 512;

    private readonly CameraLineLogEntry?[] _entries = new CameraLineLogEntry[Capacity];
    private readonly object _gate = new();
    private int _next;
    private int _count;
    private long _version;

    public long Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>Adds one parsed camera line; no text formatting or disk I/O occurs here.</summary>
    public void Add(DateTimeOffset at, ReadOnlySpan<byte> rawBytes, CameraLineResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var length = Math.Min(rawBytes.Length, MaxContentBytes);
        var content = rawBytes[..length].ToArray();
        var parseResult = result.IsFault ? "FAULT: " + result.FaultCode : "OK";
        var entry = new CameraLineLogEntry(at, content, rawBytes.Length > MaxContentBytes, parseResult);

        lock (_gate)
        {
            _entries[_next] = entry;
            _next = (_next + 1) % Capacity;
            _count = Math.Min(_count + 1, Capacity);
            _version++;
        }
    }

    /// <summary>Returns a stable, oldest-first snapshot of the current in-memory entries.</summary>
    public IReadOnlyList<CameraLineLogEntry> Snapshot()
    {
        lock (_gate)
        {
            var snapshot = new CameraLineLogEntry[_count];
            var start = (_next - _count + Capacity) % Capacity;
            for (var i = 0; i < _count; i++)
            {
                snapshot[i] = _entries[(start + i) % Capacity]!;
            }

            return snapshot;
        }
    }

    /// <summary>Clears the in-memory ring. Nothing is written or deleted on disk.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_entries);
            _next = 0;
            _count = 0;
            _version++;
        }
    }

    /// <summary>Escapes line breaks and control characters for display, preserving ordinary Unicode text.</summary>
    public static string DisplayContent(CameraLineLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var decoded = Encoding.UTF8.GetString(entry.RawBytes.Span);
        var display = new StringBuilder(decoded.Length + (entry.Truncated ? 16 : 0));
        foreach (var character in decoded)
        {
            if (character == '\r')
            {
                display.Append("\\r");
            }
            else if (character == '\n')
            {
                display.Append("\\n");
            }
            else if (char.IsControl(character))
            {
                if (character <= byte.MaxValue)
                {
                    display.Append("\\x");
                    display.Append(((int)character).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    display.Append("\\u");
                    display.Append(((int)character).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            else
            {
                display.Append(character);
            }
        }

        if (entry.Truncated)
        {
            display.Append(" … [truncated]");
        }

        return display.ToString();
    }
}

/// <summary>One bounded camera line retained only for the current process session.</summary>
public sealed record CameraLineLogEntry(DateTimeOffset At, ReadOnlyMemory<byte> RawBytes, bool Truncated, string ParseResult);
