using System.Text;
using System.Text.Json;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The synthetic Camera line format of Phase 1.1G-M1 (design revision 3, section 3)
/// and the approved owner decisions D2, D3, D4, D13 and D14. Pure: no I/O, no backend.
/// </summary>
public class CameraLineParserTests
{
    private static readonly JsonElement Vectors = LoadVectors();

    private static JsonElement LoadVectors()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "tests", "shared", "camera_field_vectors.json");
            if (File.Exists(path))
            {
                return JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8)).RootElement.Clone();
            }
        }

        throw new InvalidOperationException("tests/shared/camera_field_vectors.json was not found.");
    }

    private static string Text(JsonElement vector, string key)
    {
        if (vector.TryGetProperty("repeat", out var repeat))
        {
            return string.Concat(Enumerable.Repeat(repeat[0].GetString()!, repeat[1].GetInt32()));
        }

        return vector.GetProperty(key).GetString()!;
    }

    private static CameraFrame Frame(string line)
    {
        var result = CameraLineParser.ParseText(line);
        Assert.False(result.IsFault, $"{result.FaultCode} {result.FaultDetail}");
        return result.Frame!;
    }

    private static CameraLineResult Fault(string line)
    {
        var result = CameraLineParser.ParseText(line);
        Assert.True(result.IsFault);
        return result;
    }

    private static string Issues(CameraFrame frame) =>
        string.Join(" | ", frame.Issues.Select(issue => $"{issue.Position}:{issue.Code}:{issue.Name ?? "-"}"));

    // --- shared vectors (L-06, C# side) -------------------------------------------------

    [Fact]
    public void Field_names_and_identity_follow_the_shared_vectors()
    {
        foreach (var vector in Vectors.GetProperty("names").EnumerateArray())
        {
            var name = Text(vector, "name");
            var valid = vector.GetProperty("valid").GetBoolean();

            Assert.True(CameraFieldRules.IsValidName(name) == valid, $"name {name}");
            if (valid)
            {
                var expected = vector.TryGetProperty("key", out var key) ? key.GetString() : name.ToLowerInvariant();
                Assert.Equal(expected, CameraFieldRules.Key(name));
            }
        }
    }

    [Fact]
    public void Core_names_are_exact_and_other_spellings_are_reserved()
    {
        foreach (var vector in Vectors.GetProperty("core_names").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString()!;

            Assert.Equal(vector.GetProperty("core").GetBoolean(), CameraFieldRules.IsCoreName(name));
            Assert.Equal(vector.GetProperty("reserved").GetBoolean(), CameraFieldRules.IsReservedName(name));
        }
    }

    [Fact]
    public void Values_follow_the_shared_vectors()
    {
        foreach (var vector in Vectors.GetProperty("values").EnumerateArray())
        {
            var value = Text(vector, "value");
            var expected = vector.GetProperty("problem").ValueKind == JsonValueKind.Null
                ? null
                : vector.GetProperty("problem").GetString();

            Assert.Equal(expected, CameraFieldRules.ValueProblem(value));
        }
    }

    [Fact]
    public void Ascii_fold_never_produces_a_dotless_i_whatever_the_current_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");

            Assert.Equal("i", CameraFieldRules.Key("I"));
            Assert.Equal("index", CameraFieldRules.Key("INDEX"));
            Assert.Equal(CameraFieldRules.Key("SAP"), CameraFieldRules.Key("sap"));
            Assert.Equal(CameraFieldRules.Key("Sap"), CameraFieldRules.Key("sap"));
            // The fold changes A-Z only.
            Assert.Equal("İÄı", CameraFieldRules.Key("İÄı"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    // --- the format -------------------------------------------------------------------------

    [Fact]
    public void Core_fields_map_to_barcode_score_and_count_without_extras()
    {
        var frame = Frame("OCR=THA7693649;Score=85;Count=10");

        Assert.Equal(("THA7693649", 85m, 10), (frame.Barcode, frame.CameraScore, frame.CameraCount));
        Assert.Empty(frame.Fields);
        Assert.Empty(frame.Issues);
    }

    [Fact]
    public void The_owners_example_keeps_text_exactly_and_the_camera_batch_is_only_a_field()
    {
        var frame = Frame("OCR=THA7693650;Score=92;Count=10;SAP=00114503;Batch=1113527;Model=100 Plus");

        Assert.Equal(
            [new CameraField(4, "SAP", "00114503"), new CameraField(5, "Batch", "1113527"), new CameraField(6, "Model", "100 Plus")],
            frame.Fields);
        Assert.Empty(frame.Issues);
    }

    [Fact]
    public void The_design_example_yields_exactly_the_documented_fields_and_issues()
    {
        var frame = Frame("OCR=THA7693650;Score=92;Count=10;SAP=00114503;Batch=1113527;Model=100 Plus;batch=X;Flag;Note=a\u0007b\r\n");

        Assert.Equal([new CameraField(4, "SAP", "00114503"), new CameraField(6, "Model", "100 Plus")], frame.Fields);
        Assert.Equal(
            "5:DUPLICATE_NAME:Batch | 7:DUPLICATE_NAME:batch | 8:SEGMENT_WITHOUT_SEPARATOR:- | 9:VALUE_INVALID_CHARACTER:Note",
            Issues(frame));
        // No issue carries a value.
        Assert.DoesNotContain(frame.Issues, issue => (issue.Name ?? "").Contains('\u0007', StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Count=10;SAP=1;Score=92.50;OCR=X", "X", "92.50", 10)]
    [InlineData("OCR=X;Score=92;Count=10;", "X", "92", 10)]
    [InlineData("OCR=X;Score=+0.0001;Count=0", "X", "0.0001", 0)]
    [InlineData("OCR=;Score=0;Count=0", "", "0", 0)]
    [InlineData("OCR= padded ;Score=99999999.9999;Count=2147483647", " padded ", "99999999.9999", 2147483647)]
    [InlineData("OCR=A=B;Score=50;Count=12", "A=B", "50", 12)]
    public void Accepted_core_forms(string line, string barcode, string score, int count)
    {
        var frame = Frame(line);

        Assert.Equal(barcode, frame.Barcode);
        Assert.Equal(decimal.Parse(score, System.Globalization.CultureInfo.InvariantCulture), frame.CameraScore);
        Assert.Equal(score.TrimStart('+'), frame.CameraScore.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(count, frame.CameraCount);
    }

    [Theory]
    [InlineData("OCR=X;Score=90", CameraFrameFaults.CoreMissing, "Count")]
    [InlineData("Score=90;Count=12", CameraFrameFaults.CoreMissing, "OCR")]
    [InlineData("", CameraFrameFaults.CoreMissing, "OCR, Score, Count")]
    [InlineData("OCR=X;OCR=Y;Score=90;Count=12", CameraFrameFaults.CoreDuplicated, "OCR")]
    [InlineData("OCR=X;Score=;Count=12", CameraFrameFaults.ScoreInvalid, "")]
    [InlineData("OCR=X;Score=8,5;Count=12", CameraFrameFaults.ScoreInvalid, "")]
    [InlineData("OCR=X;Score=1e3;Count=12", CameraFrameFaults.ScoreInvalid, "")]
    [InlineData("OCR=X;Score= 90;Count=12", CameraFrameFaults.ScoreInvalid, "")]
    [InlineData("OCR=X;Score=123456789;Count=12", CameraFrameFaults.ScoreInvalid, "")]
    [InlineData("OCR=X;Score=1.00001;Count=12", CameraFrameFaults.ScoreInvalid, "")]
    [InlineData("OCR=X;Score=90;Count=-1", CameraFrameFaults.CountInvalid, "")]
    [InlineData("OCR=X;Score=90;Count=2147483648", CameraFrameFaults.CountInvalid, "")]
    [InlineData("OCR=X;Score=90;Count=12.0", CameraFrameFaults.CountInvalid, "")]
    [InlineData("OCR=X;Score=90;Count=", CameraFrameFaults.CountInvalid, "")]
    [InlineData("ocr=X;Score=90;Count=12", CameraFrameFaults.CoreMissing, "OCR")]
    [InlineData("OCR=X;Score=90;Count=12\nOCR=Y;Score=90;Count=12", CameraFrameFaults.FrameMultipleLines, "")]
    public void A_core_problem_is_an_input_fault_that_names_no_value(string line, string code, string detail)
    {
        var fault = Fault(line);

        Assert.Equal(code, fault.FaultCode);
        Assert.Equal(detail, fault.FaultDetail);
    }

    [Fact]
    public void Invalid_utf8_in_a_core_value_is_a_fault_but_in_an_extra_only_an_issue()
    {
        var core = CameraLineParser.Parse(Bytes("OCR=", [0xC3, 0x28], ";Score=90;Count=12"));
        var value = CameraLineParser.Parse(Bytes("OCR=X;Score=90;Count=12;SAP=", [0xFF], ";Model=M"));
        var name = CameraLineParser.Parse(Bytes("OCR=X;Score=90;Count=12;", [0xC3, 0xA9], "=1"));

        Assert.Equal((CameraFrameFaults.CoreInvalidEncoding, "OCR"), (core.FaultCode, core.FaultDetail));
        Assert.Equal("4:VALUE_INVALID_ENCODING:SAP", Issues(value.Frame!));
        Assert.Equal([new CameraField(5, "Model", "M")], value.Frame!.Fields);
        Assert.Equal("4:NAME_INVALID:-", Issues(name.Frame!));
    }

    private static byte[] Bytes(string before, byte[] raw, string after) =>
        [.. Encoding.ASCII.GetBytes(before), .. raw, .. Encoding.ASCII.GetBytes(after)];

    // --- P1-3: unpaired UTF-16 surrogates in typed text are isolated per segment ----------------

    [Theory]
    [InlineData("OCR=X<D800>;Score=90;Count=12", "OCR")]
    [InlineData("OCR=X;Score=9<DC00>0;Count=12", "Score")]
    [InlineData("OCR=X;Score=90;Count=1<D800>", "Count")]
    [InlineData("OCR=<DC00><D800>;Score=90;Count=12;SAP=1", "OCR")]
    public void An_unpaired_surrogate_in_a_core_value_is_an_input_fault(string line, string core)
    {
        Assert.Contains(Utf16.Expand(line), c => char.IsSurrogate(c));
        var fault = Fault(Utf16.Expand(line));

        Assert.Equal((CameraFrameFaults.CoreInvalidEncoding, core), (fault.FaultCode, fault.FaultDetail));
    }

    [Theory]
    [InlineData("OCR=SYN-CRITICAL-RED;Score=1;Count=12;SAP=<D800>", "4:VALUE_INVALID_ENCODING:SAP")]
    [InlineData("OCR=X;Score=90;Count=12;SAP=ok<DC00>ok", "4:VALUE_INVALID_ENCODING:SAP")]
    [InlineData("OCR=X;Score=90;Count=12;SAP=<DC00><D800>", "4:VALUE_INVALID_ENCODING:SAP")]
    [InlineData("OCR=X;Score=90;Count=12;S<D800>P=1", "4:NAME_INVALID:-")]
    [InlineData("OCR=X;Score=90;Count=12;<D800>", "4:SEGMENT_WITHOUT_SEPARATOR:-")]
    [InlineData("OCR=X;Score=90;Count=12;SAP=<D800>;sap=2", "4:DUPLICATE_NAME:SAP | 5:DUPLICATE_NAME:sap")]
    public void An_unpaired_surrogate_only_in_an_extra_segment_is_an_issue_and_the_core_is_kept(string line, string issues)
    {
        Assert.Contains(Utf16.Expand(line), c => char.IsSurrogate(c));
        var frame = Frame(Utf16.Expand(line));

        Assert.Equal(issues, Issues(frame));
        Assert.Equal(12, frame.CameraCount);
        // Nothing invalid is replaced and kept: no U+FFFD, no surrogate in any accepted value.
        Assert.All(frame.Fields, field => Assert.Null(CameraFieldRules.ValueProblem(field.Value)));
        Assert.DoesNotContain(frame.Fields, field => field.Value.Contains('\uFFFD', StringComparison.Ordinal));
    }

    [Fact]
    public void A_valid_surrogate_pair_is_ordinary_text_and_other_fields_are_kept()
    {
        var frame = Frame("OCR=X;Score=90;Count=12;Emoji=\uD83D\uDE00;SAP=\uD800;Model=100 Plus");

        Assert.Equal([new CameraField(4, "Emoji", "\uD83D\uDE00"), new CameraField(6, "Model", "100 Plus")], frame.Fields);
        Assert.Equal("5:VALUE_INVALID_ENCODING:SAP", Issues(frame));
    }

    [Fact]
    public void Typed_text_is_measured_with_each_unpaired_surrogate_as_three_bytes()
    {
        // "OCR=X;Score=90;Count=12;Pad=" is 28 bytes; an unpaired surrogate counts as 3 bytes,
        // exactly like any other character of the Basic Multilingual Plane outside ASCII.
        static string Line(int padding) => "OCR=X;Score=90;Count=12;Pad=" + new string('p', padding) + ";S=\uD800";

        var atLimit = CameraLineParser.ParseText(Line(4096 - 28 - 6));
        var overLimit = CameraLineParser.ParseText(Line(4096 - 28 - 5));

        Assert.False(atLimit.IsFault);
        Assert.Contains(atLimit.Frame!.Issues, issue => issue.Code == CameraFieldIssueCodes.ValueInvalidEncoding);
        Assert.Equal(CameraFrameFaults.FrameTooLong, overLimit.FaultCode);
        Assert.Equal(4096, CameraLineParser.TextBytes(Line(4096 - 28 - 6)).Length);
    }

    // --- extra-field issues (D2, D3, D4) --------------------------------------------------

    [Theory]
    [InlineData("OCR=X;Score=90;Count=12;;SAP=1", "4:SEGMENT_EMPTY:-")]
    [InlineData(";OCR=X;Score=90;Count=12", "1:SEGMENT_EMPTY:-")]
    [InlineData("OCR=X;Score=90;Count=12;Flag", "4:SEGMENT_WITHOUT_SEPARATOR:-")]
    [InlineData("OCR=X;Score=90;Count=12;1SAP=1", "4:NAME_INVALID:-")]
    [InlineData("OCR=X;Score=90;Count=12;S AP=1", "4:NAME_INVALID:-")]
    [InlineData("OCR=X;Score=90;Count=12; SAP=1", "4:NAME_INVALID:-")]
    [InlineData("OCR=X;Score=90;Count=12;=1", "4:NAME_INVALID:-")]
    [InlineData("OCR=X;Score=90;Count=12;score=1", "4:NAME_RESERVED:score")]
    [InlineData("OCR=X;Score=90;Count=12;Ocr=1", "4:NAME_RESERVED:Ocr")]
    [InlineData("OCR=X;Score=90;Count=12;SAP=1;sap=2", "4:DUPLICATE_NAME:SAP | 5:DUPLICATE_NAME:sap")]
    [InlineData("OCR=X;Score=90;Count=12;SAP=1;sap=", "4:DUPLICATE_NAME:SAP | 5:DUPLICATE_NAME:sap")]
    [InlineData("OCR=X;Score=90;Count=12;SAP=a\u0007;Sap=1;sAP=2", "4:DUPLICATE_NAME:SAP | 5:DUPLICATE_NAME:Sap | 6:DUPLICATE_NAME:sAP")]
    [InlineData("OCR=X;Score=90;Count=12;Index=1;INDEX=2", "4:DUPLICATE_NAME:Index | 5:DUPLICATE_NAME:INDEX")]
    [InlineData("OCR=X;Score=90;Count=12;Note=tab\there", "4:VALUE_INVALID_CHARACTER:Note")]
    public void A_problem_confined_to_an_extra_segment_is_an_issue_and_the_scan_proceeds(string line, string issues)
    {
        var frame = Frame(line);

        Assert.Equal("X", frame.Barcode);
        Assert.Equal(issues, Issues(frame));
    }

    [Fact]
    public void Value_length_counts_unicode_characters_and_256_is_accepted()
    {
        var ok = Frame("OCR=X;Score=90;Count=12;A=" + string.Concat(Enumerable.Repeat("😀", 256)));
        var tooLong = Frame("OCR=X;Score=90;Count=12;A=" + new string('x', 257));

        Assert.Single(ok.Fields);
        Assert.Equal("4:VALUE_TOO_LONG:A", Issues(tooLong));
    }

    [Fact]
    public void At_most_32_fields_are_accepted_in_position_order_and_the_rest_are_reported()
    {
        var line = "OCR=X;Score=90;Count=12;" + string.Join(";", Enumerable.Range(1, 40).Select(n => $"F{n}=v"));

        var frame = Frame(line);

        Assert.Equal(32, frame.Fields.Count);
        Assert.Equal("F32", frame.Fields[^1].Name);
        Assert.Equal(8, frame.Issues.Count);
        Assert.All(frame.Issues, issue => Assert.Equal(CameraFieldIssueCodes.TooManyFields, issue.Code));
        Assert.Equal(36, frame.Issues[0].Position);
    }

    [Fact]
    public void More_than_32_issues_end_with_a_truncation_marker_at_the_first_unreported_position()
    {
        var line = "OCR=X;Score=90;Count=12;" + string.Join(";", Enumerable.Range(1, 50).Select(_ => "Flag"));

        var frame = Frame(line);

        Assert.Equal(32, frame.Issues.Count);
        Assert.All(frame.Issues.Take(31), issue => Assert.Equal(CameraFieldIssueCodes.SegmentWithoutSeparator, issue.Code));
        Assert.Equal(new CameraFieldIssue(35, null, CameraFieldIssueCodes.IssuesTruncated), frame.Issues[^1]);
    }

    [Fact]
    public void A_field_after_thousands_of_empty_segments_keeps_its_position_within_the_backend_bound()
    {
        var line = "OCR=X;Score=90;Count=12;" + new string(';', 3000) + "SAP=1";

        var frame = Frame(line);

        var field = Assert.Single(frame.Fields);
        Assert.Equal(3004, field.Position);
        Assert.True(field.Position <= CameraFieldRules.MaxFrameBytes + 1);
    }

    // --- framing: 4096 bytes with and without terminator ---------------------------------

    private static string LineOf(int bytes)
    {
        const string prefix = "OCR=X;Score=90;Count=12;Pad=";
        return prefix + new string('p', bytes - prefix.Length);
    }

    [Fact]
    public void A_4096_byte_frame_is_accepted_and_4097_is_a_fault_with_or_without_terminator()
    {
        Assert.False(CameraLineParser.Parse(Encoding.ASCII.GetBytes(LineOf(4096))).IsFault);
        Assert.Equal(CameraFrameFaults.FrameTooLong, CameraLineParser.Parse(Encoding.ASCII.GetBytes(LineOf(4097))).FaultCode);

        var reader = new CameraLineReader();
        var withLf = reader.Feed(Encoding.ASCII.GetBytes(LineOf(4096) + "\r\n" + LineOf(4097) + "\n"));
        Assert.Equal(2, withLf.Count);
        Assert.False(withLf[0].IsFault);
        Assert.Equal(CameraFrameFaults.FrameTooLong, withLf[1].FaultCode);
    }

    [Fact]
    public void An_oversized_frame_without_terminator_is_one_fault_and_the_next_frame_is_read_normally()
    {
        var reader = new CameraLineReader();

        var first = reader.Feed(Encoding.ASCII.GetBytes(new string('x', 6000)));
        var second = reader.Feed(Encoding.ASCII.GetBytes(new string('x', 500) + "\nOCR=NEXT;Score=90;Count=12\n"));

        var fault = Assert.Single(first);
        Assert.Equal(CameraFrameFaults.FrameTooLong, fault.FaultCode);
        var next = Assert.Single(second);
        Assert.Equal("NEXT", next.Frame!.Barcode);
        Assert.Null(reader.Close());
    }

    [Fact]
    public void Frames_split_across_reads_are_joined_and_an_unterminated_frame_at_close_is_a_fault()
    {
        var reader = new CameraLineReader();

        var nothing = reader.Feed(Encoding.ASCII.GetBytes("OCR=A;Sco"));
        var one = reader.Feed(Encoding.ASCII.GetBytes("re=90;Count=12\r\nOCR=B;Score=90;Count=12\nOCR=C;Sc"));
        var closed = reader.Close();

        Assert.Empty(nothing);
        Assert.Equal(["A", "B"], one.Select(result => result.Frame!.Barcode));
        Assert.Equal(CameraFrameFaults.FrameNotTerminated, closed!.FaultCode);
    }

    // --- the client-side self-check before sending ------------------------------------------

    [Fact]
    public void Enforce_turns_any_field_that_breaks_the_rules_into_its_issue()
    {
        CameraField[] fields =
        [
            new(4, "SAP", "00114503"),
            new(5, "S AP", "x"),
            new(6, "score", "1"),
            new(7, "sap", "dup"),
            new(8, "Note", "a\u0007b"),
            new(9, "Long", new string('x', 257)),
            new(10, "Model", "100 Plus"),
            new(11, "Count", "1"),
        ];

        var (accepted, issues) = CameraFieldRules.Enforce(fields, [new CameraFieldIssue(3, null, "SEGMENT_EMPTY")]);

        // D3: both spellings of the duplicated name are refused, not only the second.
        Assert.Equal([new CameraField(10, "Model", "100 Plus")], accepted);
        Assert.Equal(
            [
                new CameraFieldIssue(3, null, "SEGMENT_EMPTY"),
                new CameraFieldIssue(4, "SAP", CameraFieldIssueCodes.DuplicateName),
                new CameraFieldIssue(5, null, CameraFieldIssueCodes.NameInvalid),
                new CameraFieldIssue(6, "score", CameraFieldIssueCodes.NameReserved),
                new CameraFieldIssue(7, "sap", CameraFieldIssueCodes.DuplicateName),
                new CameraFieldIssue(8, "Note", CameraFieldIssueCodes.ValueInvalidCharacter),
                new CameraFieldIssue(9, "Long", CameraFieldIssueCodes.ValueTooLong),
                // An exact core name is never NAME_RESERVED (the backend refuses that): not a name here.
                new CameraFieldIssue(11, null, CameraFieldIssueCodes.NameInvalid),
            ],
            issues);
    }

    [Fact]
    public void Enforce_leaves_a_parser_result_unchanged()
    {
        var frame = Frame("OCR=X;Score=90;Count=12;SAP=00114503;Flag;Model=100 Plus");

        var (fields, issues) = CameraFieldRules.Enforce(frame.Fields, frame.Issues);

        Assert.Equal(frame.Fields, fields);
        Assert.Equal(frame.Issues, issues);
    }
}

/// <summary>
/// Real unpaired UTF-16 surrogates for test data. Attribute arguments ([InlineData]) are stored
/// as UTF-8 in metadata, which silently turns a lone surrogate into U+FFFD, so tests pass the
/// placeholders &lt;D800&gt; and &lt;DC00&gt; and expand them here, inside a method body.
/// </summary>
internal static class Utf16
{
    public const char HighSurrogate = '\uD800';
    public const char LowSurrogate = '\uDC00';

    public static string Expand(string text) =>
        text.Replace("<D800>", HighSurrogate.ToString(), StringComparison.Ordinal)
            .Replace("<DC00>", LowSurrogate.ToString(), StringComparison.Ordinal);
}
