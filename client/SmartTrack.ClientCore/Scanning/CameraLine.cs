using System.Buffers;
using System.Globalization;
using System.Text;

namespace SmartTrack.ClientCore.Scanning;

/// <summary>An accepted extra Camera field: its segment position, its name as received and its text.</summary>
public sealed record CameraField(int Position, string Name, string Value);

/// <summary>
/// A segment of a Camera line that was not used as a field. Never carries the
/// rejected value; carries the name only when it passed the name rule.
/// </summary>
public sealed record CameraFieldIssue(int Position, string? Name, string Code);

/// <summary>Stable issue codes (Phase 1.1G-M1, design revision 3, section 3.4).</summary>
public static class CameraFieldIssueCodes
{
    public const string SegmentEmpty = "SEGMENT_EMPTY";
    public const string SegmentWithoutSeparator = "SEGMENT_WITHOUT_SEPARATOR";
    public const string NameInvalid = "NAME_INVALID";
    public const string NameReserved = "NAME_RESERVED";
    public const string DuplicateName = "DUPLICATE_NAME";
    public const string ValueInvalidEncoding = "VALUE_INVALID_ENCODING";
    public const string ValueInvalidCharacter = "VALUE_INVALID_CHARACTER";
    public const string ValueTooLong = "VALUE_TOO_LONG";
    public const string TooManyFields = "TOO_MANY_FIELDS";
    public const string IssuesTruncated = "ISSUES_TRUNCATED";
}

/// <summary>Why a Camera line is an input FAULT. Never carries any text of the line.</summary>
public static class CameraFrameFaults
{
    public const string FrameTooLong = "FRAME_TOO_LONG";
    public const string FrameNotTerminated = "FRAME_NOT_TERMINATED";
    public const string FrameMultipleLines = "FRAME_MULTIPLE_LINES";
    public const string CoreMissing = "CORE_MISSING";
    public const string CoreDuplicated = "CORE_DUPLICATED";
    public const string CoreInvalidEncoding = "CORE_INVALID_ENCODING";
    public const string ScoreInvalid = "SCORE_INVALID";
    public const string CountInvalid = "COUNT_INVALID";
}

/// <summary>
/// The approved rules for extra Camera fields (owner decisions D2, D3, D4, D13,
/// D14). The backend applies the same rules (backend/app/domain/camera_fields.py);
/// tests/shared/camera_field_vectors.json is checked on both sides.
/// </summary>
public static class CameraFieldRules
{
    public const int MaxFrameBytes = 4096;
    public const int MaxFields = 32;
    public const int MaxIssues = 32;
    public const int MaxValueLength = 256;
    public const int MaxNameLength = 64;
    public const int MaxCatalogueEntries = 64;

    public const string Ocr = "OCR";
    public const string Score = "Score";
    public const string Count = "Count";

    public static IReadOnlyList<string> CoreNames { get; } = [Ocr, Score, Count];

    /// <summary>D4: <c>^[A-Za-z][A-Za-z0-9_.-]{0,63}$</c>, ASCII only. Nothing is trimmed.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || !IsAsciiLetter(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(IsAsciiLetter(c) || c is >= '0' and <= '9' or '_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The identity of a field name: A-Z replaced by a-z, nothing else changed.
    /// Not <c>ToLower</c>/<c>ToLowerInvariant</c> and no culture: locale-independent,
    /// the same as <c>lower(name COLLATE "C")</c> in PostgreSQL.
    /// </summary>
    public static string Key(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Create(name.Length, name, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    public static bool IsCoreName(string name) => CoreNames.Contains(name, StringComparer.Ordinal);

    /// <summary>A name that folds to a core name without being one (e.g. <c>score</c>).</summary>
    public static bool IsReservedName(string name) =>
        !IsCoreName(name) && CoreNames.Any(core => string.Equals(Key(core), Key(name), StringComparison.Ordinal));

    /// <summary>Why a value cannot be kept as received, or null. Never reports the value.</summary>
    public static string? ValueProblem(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var runes = 0;
        var rest = value.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) != OperationStatus.Done)
            {
                // An unpaired surrogate has no UTF-8 form.
                return CameraFieldIssueCodes.ValueInvalidCharacter;
            }

            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control)
            {
                return CameraFieldIssueCodes.ValueInvalidCharacter;
            }

            runes++;
            rest = rest[used..];
        }

        return runes > MaxValueLength ? CameraFieldIssueCodes.ValueTooLong : null;
    }

    /// <summary>
    /// Re-checks a parser result before it is sent: any accepted field that does
    /// not keep the rules becomes its issue, so the backend never has to refuse
    /// a scan because of traceability data (a refusal would lose a RED). Issues
    /// end in position order and within the issue limit.
    /// </summary>
    public static (IReadOnlyList<CameraField> Fields, IReadOnlyList<CameraFieldIssue> Issues) Enforce(
        IReadOnlyList<CameraField> fields, IReadOnlyList<CameraFieldIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(issues);
        var accepted = new List<CameraField>();
        var all = new List<CameraFieldIssue>(issues);
        // D3: a name present more than once (ASCII fold) is ambiguous; no occurrence is kept.
        var occurrences = fields
            .Where(field => IsValidName(field.Name) && !IsCoreName(field.Name) && !IsReservedName(field.Name))
            .GroupBy(field => Key(field.Name), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        foreach (var field in fields.OrderBy(field => field.Position))
        {
            // An exact core name cannot be an extra field; NAME_RESERVED is only for another
            // spelling of one (the backend refuses anything else), so it is reported as not a name.
            var problem = !IsValidName(field.Name) || IsCoreName(field.Name) ? CameraFieldIssueCodes.NameInvalid
                : IsReservedName(field.Name) ? CameraFieldIssueCodes.NameReserved
                : occurrences[Key(field.Name)] > 1 ? CameraFieldIssueCodes.DuplicateName
                : ValueProblem(field.Value)
                  ?? (accepted.Count >= MaxFields ? CameraFieldIssueCodes.TooManyFields : null);
            if (problem is null)
            {
                accepted.Add(field);
            }
            else
            {
                all.Add(new CameraFieldIssue(
                    field.Position, problem == CameraFieldIssueCodes.NameInvalid ? null : field.Name, problem));
            }
        }

        return (accepted, Cap([.. all.OrderBy(issue => issue.Position)]));
    }

    internal static IReadOnlyList<CameraFieldIssue> Cap(List<CameraFieldIssue> issues)
    {
        if (issues.Count <= MaxIssues)
        {
            return issues;
        }

        // The last entry says where the unreported issues begin.
        return [.. issues.Take(MaxIssues - 1), new CameraFieldIssue(issues[MaxIssues - 1].Position, null, CameraFieldIssueCodes.IssuesTruncated)];
    }

    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
}

/// <summary>A complete Camera result: the core values and the extra fields with their issues.</summary>
public sealed record CameraFrame(
    string Barcode,
    decimal CameraScore,
    int CameraCount,
    IReadOnlyList<CameraField> Fields,
    IReadOnlyList<CameraFieldIssue> Issues);

/// <summary>
/// A parsed line: a <see cref="CameraFrame"/>, or an input FAULT with a stable code
/// and a detail that never contains any text of the line (only core field names).
/// </summary>
public sealed record CameraLineResult(CameraFrame? Frame, string? FaultCode, string FaultDetail = "")
{
    public bool IsFault => Frame is null;

    internal static CameraLineResult Fault(string code, string detail = "") => new(null, code, detail);
}

/// <summary>
/// The synthetic Camera line format of Phase 1.1G-M1 (design revision 3,
/// section 3): <c>Name=Value</c> segments separated by <c>;</c>. Pure: no I/O.
///
/// The core is authoritative and strict: a missing, repeated or unreadable
/// <c>OCR</c>, <c>Score</c> or <c>Count</c> makes the whole line an input FAULT
/// (nothing is submitted, as today). A problem confined to an extra segment never
/// does (owner decision D2): the segment becomes an issue and the scan proceeds.
/// Duplicate extra names, compared under the ASCII fold, are ambiguous and none of
/// them is used (D3). Real SICK wire details (encoding, CR, empty OCR) remain
/// Phase 2 validation (P-02, P-03, P-04).
/// </summary>
public static class CameraLineParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Parses one frame: its bytes before the terminator (LF, or CR LF without the CR).</summary>
    public static CameraLineResult Parse(ReadOnlySpan<byte> frame)
    {
        if (frame.Length > CameraFieldRules.MaxFrameBytes)
        {
            return CameraLineResult.Fault(CameraFrameFaults.FrameTooLong);
        }

        var segments = Split(frame);
        var core = new Dictionary<string, string>(StringComparer.Ordinal);
        // Position, name (valid only), value bytes, or the issue code decided by the shape alone.
        var extras = new List<(int Position, string? Name, byte[] Value, string? Issue)>();
        for (var index = 0; index < segments.Count; index++)
        {
            var position = index + 1;
            var segment = frame.Slice(segments[index].Start, segments[index].Length);
            if (segment.IsEmpty)
            {
                extras.Add((position, null, [], CameraFieldIssueCodes.SegmentEmpty));
                continue;
            }

            var separator = segment.IndexOf((byte)'=');
            if (separator < 0)
            {
                extras.Add((position, null, [], CameraFieldIssueCodes.SegmentWithoutSeparator));
                continue;
            }

            var nameBytes = segment[..separator];
            var valueBytes = segment[(separator + 1)..];
            var name = AsciiName(nameBytes);
            if (name is not null && CameraFieldRules.IsCoreName(name))
            {
                if (core.ContainsKey(name))
                {
                    return CameraLineResult.Fault(CameraFrameFaults.CoreDuplicated, name);
                }

                if (!TryDecode(valueBytes, out var text))
                {
                    return CameraLineResult.Fault(CameraFrameFaults.CoreInvalidEncoding, name);
                }

                core[name] = text;
                continue;
            }

            extras.Add(name is null
                ? (position, null, [], CameraFieldIssueCodes.NameInvalid)
                : CameraFieldRules.IsReservedName(name)
                    ? (position, name, [], CameraFieldIssueCodes.NameReserved)
                    : (position, name, valueBytes.ToArray(), null));
        }

        var missing = CameraFieldRules.CoreNames.Where(name => !core.ContainsKey(name)).ToList();
        if (missing.Count > 0)
        {
            return CameraLineResult.Fault(CameraFrameFaults.CoreMissing, string.Join(", ", missing));
        }

        if (!TryScore(core[CameraFieldRules.Score], out var score))
        {
            return CameraLineResult.Fault(CameraFrameFaults.ScoreInvalid);
        }

        if (!int.TryParse(core[CameraFieldRules.Count], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return CameraLineResult.Fault(CameraFrameFaults.CountInvalid);
        }

        // D3: a name that occurs more than once (ignoring ASCII case) is ambiguous.
        var occurrences = extras
            .Where(extra => extra.Issue is null)
            .GroupBy(extra => CameraFieldRules.Key(extra.Name!), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var fields = new List<CameraField>();
        var issues = new List<CameraFieldIssue>();
        foreach (var (position, name, value, shapeIssue) in extras)
        {
            string? issue = shapeIssue;
            string? text = null;
            if (issue is null && occurrences[CameraFieldRules.Key(name!)] > 1)
            {
                issue = CameraFieldIssueCodes.DuplicateName;
            }

            if (issue is null && !TryDecode(value, out text))
            {
                issue = CameraFieldIssueCodes.ValueInvalidEncoding;
            }

            issue ??= CameraFieldRules.ValueProblem(text!);
            if (issue is null && fields.Count >= CameraFieldRules.MaxFields)
            {
                issue = CameraFieldIssueCodes.TooManyFields;
            }

            if (issue is null)
            {
                fields.Add(new CameraField(position, name!, text!));
            }
            else
            {
                issues.Add(new CameraFieldIssue(position, name, issue));
            }
        }

        return new CameraLineResult(
            new CameraFrame(core[CameraFieldRules.Ocr], score, count, fields, CameraFieldRules.Cap(issues)), null);
    }

    /// <summary>
    /// One line as typed on the Fake Console: one frame, optionally followed by
    /// its terminator. A second line in the text is a FAULT, never a second scan.
    /// </summary>
    public static CameraLineResult ParseText(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var content = line.EndsWith("\r\n", StringComparison.Ordinal) ? line[..^2]
            : line.EndsWith('\n') ? line[..^1]
            : line;
        if (content.Contains('\n', StringComparison.Ordinal))
        {
            return CameraLineResult.Fault(CameraFrameFaults.FrameMultipleLines);
        }

        // Not a whole-line encoding check: invalid text is isolated per segment by Parse.
        return Parse(TextBytes(content));
    }

    /// <summary>
    /// The bytes a typed line is parsed and measured as: UTF-8, except that an
    /// unpaired UTF-16 surrogate becomes its three-byte generalised UTF-8 form
    /// (<c>ED A0 80</c> for U+D800). Strict UTF-8 decoding refuses those bytes, so
    /// the invalid text is kept as invalid — never replaced — and is caught in the
    /// one segment that holds it: a FAULT in a core field, an issue in an extra
    /// field (D2). The frame limit counts these same bytes, so an unpaired
    /// surrogate counts 3 bytes, like any other non-ASCII character of the Basic
    /// Multilingual Plane. The bytes <c>;</c> and <c>=</c> never occur in that form.
    /// </summary>
    internal static byte[] TextBytes(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var bytes = new List<byte>(content.Length);
        Span<byte> buffer = stackalloc byte[4];
        var rest = content.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) == OperationStatus.Done)
            {
                var written = rune.EncodeToUtf8(buffer);
                for (var i = 0; i < written; i++)
                {
                    bytes.Add(buffer[i]);
                }
            }
            else
            {
                // One unpaired surrogate code unit (U+D800-U+DFFF).
                var unit = rest[0];
                used = 1;
                bytes.Add((byte)(0xE0 | (unit >> 12)));
                bytes.Add((byte)(0x80 | ((unit >> 6) & 0x3F)));
                bytes.Add((byte)(0x80 | (unit & 0x3F)));
            }

            rest = rest[used..];
        }

        return [.. bytes];
    }

    private static List<(int Start, int Length)> Split(ReadOnlySpan<byte> frame)
    {
        var segments = new List<(int Start, int Length)>();
        var start = 0;
        for (var i = 0; i < frame.Length; i++)
        {
            if (frame[i] == (byte)';')
            {
                segments.Add((start, i - start));
                start = i + 1;
            }
        }

        segments.Add((start, frame.Length - start));
        // One trailing ';' is tolerated: its empty remainder is not a segment.
        if (segments.Count > 1 && segments[^1].Length == 0)
        {
            segments.RemoveAt(segments.Count - 1);
        }

        return segments;
    }

    // A valid name is ASCII, so it can be checked on the bytes; anything else is not a name.
    private static string? AsciiName(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > CameraFieldRules.MaxNameLength)
        {
            return null;
        }

        foreach (var b in bytes)
        {
            if (b >= 0x80)
            {
                return null;
            }
        }

        var name = Encoding.ASCII.GetString(bytes);
        return CameraFieldRules.IsValidName(name) ? name : null;
    }

    private static bool TryDecode(ReadOnlySpan<byte> bytes, out string text)
    {
        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    // Invariant decimal: optional sign, digits, optional point. At most 8 digits
    // before the point and 4 after, as the backend accepts (P-04 still open).
    private static bool TryScore(string text, out decimal score)
    {
        if (!decimal.TryParse(
                text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out score))
        {
            return false;
        }

        var integer = decimal.Truncate(Math.Abs(score));
        var integerDigits = integer == 0 ? 0 : integer.ToString(CultureInfo.InvariantCulture).Length;
        return score.Scale <= 4 && integerDigits <= 8;
    }
}

/// <summary>
/// Splits a byte stream into Camera frames (LF or CR LF terminated). A frame longer
/// than 4096 bytes before its terminator is one FAULT, with or without a
/// terminator: without one, bytes are discarded up to the next LF. A frame still
/// open when the connection closes is a FAULT. Raw frame bytes are retained only
/// by the in-memory current-session diagnostic ring (the D13 exception); they are
/// not persisted or sent to the application logger.
/// </summary>
public sealed class CameraLineReader
{
    private readonly List<byte> _buffer = [];
    private readonly CameraLineLog? _lineLog;
    private bool _discarding;

    public CameraLineReader(CameraLineLog? lineLog = null)
    {
        _lineLog = lineLog;
    }

    public IReadOnlyList<CameraLineResult> Feed(ReadOnlySpan<byte> bytes, DateTimeOffset? at = null)
    {
        var results = new List<CameraLineResult>();
        foreach (var b in bytes)
        {
            if (b == (byte)'\n')
            {
                if (_discarding)
                {
                    _discarding = false;
                }
                else
                {
                    var length = _buffer.Count > 0 && _buffer[^1] == (byte)'\r' ? _buffer.Count - 1 : _buffer.Count;
                    var rawBytes = _buffer.ToArray();
                    var result = CameraLineParser.Parse(rawBytes.AsSpan(0, length));
                    _lineLog?.Add(at ?? DateTimeOffset.UtcNow, rawBytes, result);
                    results.Add(result);
                }

                _buffer.Clear();
                continue;
            }

            if (_discarding)
            {
                continue;
            }

            _buffer.Add(b);
            // One more byte than the limit may still be the CR of a CR LF.
            if (_buffer.Count > CameraFieldRules.MaxFrameBytes + 1
                || (_buffer.Count == CameraFieldRules.MaxFrameBytes + 1 && b != (byte)'\r'))
            {
                var result = CameraLineResult.Fault(CameraFrameFaults.FrameTooLong);
                _lineLog?.Add(at ?? DateTimeOffset.UtcNow, _buffer.ToArray(), result);
                results.Add(result);
                _buffer.Clear();
                _discarding = true;
            }
        }

        return results;
    }

    /// <summary>The connection closed. A frame without its terminator is a FAULT.</summary>
    public CameraLineResult? Close(DateTimeOffset? at = null)
    {
        var open = _buffer.Count > 0 && !_discarding;
        var rawBytes = open ? _buffer.ToArray() : [];
        _buffer.Clear();
        _discarding = false;
        if (!open)
        {
            return null;
        }

        var result = CameraLineResult.Fault(CameraFrameFaults.FrameNotTerminated);
        _lineLog?.Add(at ?? DateTimeOffset.UtcNow, rawBytes, result);
        return result;
    }
}
