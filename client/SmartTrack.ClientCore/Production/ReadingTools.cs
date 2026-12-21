using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SmartTrack.ClientCore.Production;

public enum ReadingToolKind
{
    Code,
    Text,
}

/// <summary>
/// One reading tool: a box on the picture of the label (in the picture's pixels) and what to read there, as a SICK
/// Nova tool. A code tool reads a code of <see cref="CodeType"/>; a text tool reads printed text of <see cref="Chars"/>.
/// <see cref="Pattern"/> (# a digit, @ a letter, * any one character) is what the value must look like.
/// </summary>
public sealed record ReadingTool(
    string Name,
    ReadingToolKind Kind,
    int X,
    int Y,
    int Width,
    int Height,
    string CodeType = "any",
    string Chars = "any",
    string Custom = "",
    bool DotPrint = false,
    string Pattern = "",
    bool Required = true,
    bool Barcode = false)
{
    /// <summary>The characters a text tool may read (the reader's "chars").</summary>
    public static IReadOnlyList<(string Key, string Name)> CharSets { get; } =
        [("any", "Any"), ("digits", "Digits"), ("letters", "Letters"), ("alnum", "Letters and digits"), ("custom", "Custom")];

    public string KindText => Kind == ReadingToolKind.Code ? "Code" : "Text";

    /// <summary>"Code 128", "Text · digits" for the list.</summary>
    public string WhatText => Kind == ReadingToolKind.Code
        ? (CodeType == "any" ? "Any code" : VisionReaderSettings.CodeTypeName(CodeType))
        : "Text · " + (CharSets.FirstOrDefault(c => c.Key == Chars).Name ?? Chars).ToLowerInvariant();
}

/// <summary>The reading tools of the machine: drawn on a picture of <see cref="Width"/> x <see cref="Height"/> pixels.</summary>
public sealed record ReadingToolSet(int Width, int Height, IReadOnlyList<ReadingTool> Tools)
{
    public const int MaxTools = 8;
    public const int MinBox = 8;

    private static readonly Regex NameRule = new("^[A-Za-z][A-Za-z0-9_-]{0,31}$", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Reserved =
        new(["ocr", "score", "count", "img", "check", "barcode", "labeldn", "labeldnfrom"], StringComparer.OrdinalIgnoreCase);

    public static bool IsValidName(string name) => NameRule.IsMatch(name) && !Reserved.Contains(name);

    /// <summary>Why these tools cannot be saved (the reader refuses the same), or null.</summary>
    public string? Problem()
    {
        if (Width is < 16 or > 20000 || Height is < 16 or > 20000)
        {
            return "Open a picture of the label first: the tools are drawn on it.";
        }

        if (Tools.Count is 0 or > MaxTools)
        {
            return $"Add 1 to {MaxTools} tools.";
        }

        foreach (var tool in Tools)
        {
            if (!IsValidName(tool.Name))
            {
                return $"Tool name \"{tool.Name}\": a letter, then letters, digits, '_' or '-', 32 at most; not OCR, Score, Count, Img, Check, Barcode, LabelDN.";
            }

            if (tool.Width < MinBox || tool.Height < MinBox || tool.X < 0 || tool.Y < 0 || tool.X + tool.Width > Width || tool.Y + tool.Height > Height)
            {
                return $"{tool.Name}: the box must be inside the picture and at least {MinBox} x {MinBox} pixels.";
            }

            if (!VisionReaderSettings.CodeTypes.Any(t => t.Key == tool.CodeType))
            {
                return $"{tool.Name}: choose the code type.";
            }

            if (!ReadingTool.CharSets.Any(c => c.Key == tool.Chars) || (tool.Chars == "custom" && tool.Custom.Trim().Length == 0)
                || tool.Custom.Length > VisionReaderSettings.MaxOcrCustomLength)
            {
                return $"{tool.Name}: choose the characters; Custom needs the characters themselves.";
            }

            if (!VisionReaderSettings.IsValidMask(tool.Pattern))
            {
                return $"{tool.Name}: the pattern may use letters, digits and # (a digit), @ (a letter), * (any one character), _ . / : -.";
            }
        }

        if (Tools.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
        {
            return "Each tool needs its own name.";
        }

        return Tools.Count(t => t.Barcode) == 1 ? null : "Choose the one tool whose value is the barcode.";
    }

    /// <summary>What changed from <paramref name="before"/> (null: nothing saved yet), one line each, for the confirmation and the log.</summary>
    public IReadOnlyList<string> ChangesFrom(ReadingToolSet? before)
    {
        if (before is null)
        {
            return [$"First reading tools: {string.Join(", ", Tools.Select(t => $"{t.Name} ({t.KindText.ToLowerInvariant()})"))}."];
        }

        var lines = new List<string>();
        if (before.Width != Width || before.Height != Height)
        {
            lines.Add($"Picture size {before.Width} x {before.Height} → {Width} x {Height}.");
        }

        foreach (var old in before.Tools.Where(o => !Tools.Any(t => Same(t, o))))
        {
            lines.Add($"Removed {old.Name}.");
        }

        foreach (var tool in Tools)
        {
            var old = before.Tools.FirstOrDefault(o => Same(o, tool));
            if (old is null)
            {
                lines.Add($"Added {tool.Name} ({tool.KindText.ToLowerInvariant()}{(tool.Barcode ? ", the barcode" : "")}).");
                continue;
            }

            var changes = new List<string>();
            if ((old.X, old.Y, old.Width, old.Height) != (tool.X, tool.Y, tool.Width, tool.Height))
            {
                changes.Add($"box {old.X},{old.Y} {old.Width}x{old.Height} → {tool.X},{tool.Y} {tool.Width}x{tool.Height}");
            }

            void Changed(string what, string a, string b)
            {
                if (!string.Equals(a, b, StringComparison.Ordinal))
                {
                    changes.Add($"{what} {Shown(a)} → {Shown(b)}");
                }
            }

            Changed("kind", old.KindText, tool.KindText);
            Changed("reads", old.WhatText, tool.WhatText);
            Changed("custom characters", old.Custom, tool.Custom);
            Changed("pattern", old.Pattern, tool.Pattern);
            Changed("dot print", YesNo(old.DotPrint), YesNo(tool.DotPrint));
            Changed("required", YesNo(old.Required), YesNo(tool.Required));
            Changed("barcode", YesNo(old.Barcode), YesNo(tool.Barcode));
            if (changes.Count > 0)
            {
                lines.Add($"{tool.Name}: {string.Join("; ", changes)}.");
            }
        }

        return lines;

        static bool Same(ReadingTool a, ReadingTool b) => string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        static string Shown(string value) => value.Length == 0 ? "(none)" : value;
        static string YesNo(bool value) => value ? "yes" : "no";
    }
}

/// <summary>
/// The reading tools file (reading-tools.json, the reader's --tools) in the client state folder, the picture they were
/// drawn on, and every earlier version (reading-tools-history, one file per save: what was in force until when).
/// </summary>
public sealed class ReadingToolsStore(string directory)
{
    public const string FileName = "reading-tools.json";
    public const string PictureName = "reading-tools-picture.png";
    public const string HistoryFolderName = "reading-tools-history";
    public const int KeptVersions = 100;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public string PicturePath { get; } = Path.Combine(directory, PictureName);

    public string HistoryDirectory { get; } = Path.Combine(directory, HistoryFolderName);

    /// <summary>The saved tools, or null when there are none (or the file cannot be used: the reader would refuse it too).</summary>
    public ReadingToolSet? Load()
    {
        try
        {
            return File.Exists(FilePath) ? Parse(File.ReadAllText(FilePath)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>When the tools file was last saved, or null.</summary>
    public DateTimeOffset? SavedAt => File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : null;

    /// <summary>The number of earlier versions kept.</summary>
    public int HistoryCount => Directory.Exists(HistoryDirectory) ? Directory.GetFiles(HistoryDirectory, "*.json").Length : 0;

    public static ReadingToolSet? Parse(string json)
    {
        var file = JsonSerializer.Deserialize<StoredFile>(json, Json);
        if (file is null || file.Version != 1 || file.Picture is null || file.Tools is null)
        {
            return null;
        }

        var tools = file.Tools.Select(t => t.Box is { Length: 4 } box && Enum.TryParse<ReadingToolKind>(t.Kind, true, out var kind)
            ? new ReadingTool(t.Name ?? "", kind, box[0], box[1], box[2], box[3], t.CodeType ?? "any", t.Chars ?? "any",
                t.Custom ?? "", t.DotPrint, t.Pattern ?? "", t.Required, t.Barcode)
            : null).ToList();
        if (tools.Any(t => t is null))
        {
            return null;
        }

        var set = new ReadingToolSet(file.Picture.Width, file.Picture.Height, tools!);
        return set.Problem() is null ? set : null;
    }

    public static string Serialize(ReadingToolSet set) => JsonSerializer.Serialize(new StoredFile
    {
        Version = 1,
        Picture = new StoredPicture { Width = set.Width, Height = set.Height },
        Tools = [.. set.Tools.Select(t => new StoredTool
        {
            Name = t.Name, Kind = t.Kind == ReadingToolKind.Code ? "code" : "text", Box = [t.X, t.Y, t.Width, t.Height],
            CodeType = t.CodeType, Chars = t.Chars, Custom = t.Custom, DotPrint = t.DotPrint, Pattern = t.Pattern,
            Required = t.Required, Barcode = t.Barcode,
        })],
    }, Json);

    /// <summary>
    /// Saves the tools (and the picture they were drawn on, when given); the version in force until now is kept in the
    /// history first. Null when saved, otherwise why not.
    /// </summary>
    public string? Save(ReadingToolSet set, string? picture, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.Problem() is { } problem)
        {
            return problem;
        }

        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            if (File.Exists(FilePath))
            {
                Directory.CreateDirectory(HistoryDirectory);
                var name = $"reading-tools-until-{now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}Z.json";
                File.Copy(FilePath, Path.Combine(HistoryDirectory, name), overwrite: true);
                foreach (var old in Directory.GetFiles(HistoryDirectory, "*.json").OrderByDescending(f => f, StringComparer.Ordinal).Skip(KeptVersions))
                {
                    File.Delete(old);
                }
            }

            if (picture is not null && !string.Equals(Path.GetFullPath(picture), Path.GetFullPath(PicturePath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(picture, PicturePath, overwrite: true);
            }

            File.WriteAllText(temporary, Serialize(set), new UTF8Encoding(false));
            File.Move(temporary, FilePath, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return $"The reading tools could not be saved: {exception.Message}";
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class StoredFile
    {
        public int Version { get; set; }

        public StoredPicture? Picture { get; set; }

        public List<StoredTool>? Tools { get; set; }
    }

    private sealed class StoredPicture
    {
        public int Width { get; set; }

        public int Height { get; set; }
    }

    private sealed class StoredTool
    {
        public string? Name { get; set; }

        public string? Kind { get; set; }

        public int[]? Box { get; set; }

        public string? CodeType { get; set; }

        public string? Chars { get; set; }

        public string? Custom { get; set; }

        public bool DotPrint { get; set; }

        public string? Pattern { get; set; }

        public bool Required { get; set; } = true;

        public bool Barcode { get; set; }
    }
}

/// <summary>One tool's result of a Try: its value, and why it did not pass ("" when it did).</summary>
public sealed record ReadingToolTrial(string Name, string Value, bool Passed, string Problem, int? Grade, string Info, bool Barcode);

/// <summary>The reading tools tried on one picture by the reader ("try"): each tool's result, or why it could not run.</summary>
public sealed record ReadingToolsTrial(bool Ok, string Error, string Check, double Milliseconds, IReadOnlyList<ReadingToolTrial> Tools)
{
    /// <summary>Runs the installed reader once on <paramref name="picture"/> with these tools (a few seconds: it loads its engines).</summary>
    public static async Task<ReadingToolsTrial> RunAsync(string program, string picture, ReadingToolSet tools, VisionReaderSettings settings,
        CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"smarttrack-try-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(file, ReadingToolsStore.Serialize(tools), new UTF8Encoding(false), ct).ConfigureAwait(false);
            var start = new ProcessStartInfo(program)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var argument in TryArguments(picture, file, settings))
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment["PYTHONIOENCODING"] = "utf-8";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("the reader did not start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                throw;
            }

            return Parse(await output.ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new ReadingToolsTrial(false, $"The reader could not run: {exception.Message}", "", 0, []);
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public static IReadOnlyList<string> TryArguments(string picture, string toolsFile, VisionReaderSettings settings)
    {
        var arguments = new List<string> { "try", picture, "--tools", toolsFile };
        if (settings.Decoder != "balanced")
        {
            arguments.AddRange(["--decoder", settings.Decoder]);
        }

        if (settings.TimeoutMilliseconds > 0)
        {
            arguments.AddRange(["--timeout-ms", settings.TimeoutMilliseconds.ToString(CultureInfo.InvariantCulture)]);
        }

        if (settings.MinGrade > 0)
        {
            arguments.AddRange(["--min-grade", settings.MinGrade.ToString(CultureInfo.InvariantCulture)]);
        }

        return arguments;
    }

    /// <summary>The reader's JSON answer (its last line).</summary>
    public static ReadingToolsTrial Parse(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.GetProperty("ok").GetBoolean())
            {
                return new ReadingToolsTrial(false, root.TryGetProperty("error", out var error) ? error.GetString() ?? "" : "", "", 0, []);
            }

            var tools = root.GetProperty("tools").EnumerateArray().Select(t => new ReadingToolTrial(
                t.GetProperty("name").GetString() ?? "", t.GetProperty("value").GetString() ?? "", t.GetProperty("passed").GetBoolean(),
                t.GetProperty("problem").GetString() ?? "",
                t.GetProperty("grade").ValueKind == JsonValueKind.Number ? t.GetProperty("grade").GetInt32() : null,
                t.GetProperty("info").GetString() ?? "", t.GetProperty("barcode").GetBoolean())).ToList();
            return new ReadingToolsTrial(true, "", root.GetProperty("check").GetString() ?? "",
                root.GetProperty("milliseconds").GetDouble(), tools);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new ReadingToolsTrial(false, line.Length == 0 ? "The reader gave no answer." : "The reader's answer could not be read.", "", 0, []);
        }
    }
}

/// <summary>Which tools a result's Check field names as failed, and why: "FAIL: Batch not read, Carton format" → Batch: not read, Carton: format.</summary>
public static class ReadingToolCheck
{
    public static IReadOnlyDictionary<string, string> Failed(string? check)
    {
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (check is null || !check.StartsWith("FAIL: ", StringComparison.Ordinal))
        {
            return failed;
        }

        foreach (var item in check["FAIL: ".Length..].Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var space = item.IndexOf(' ');
            failed.TryAdd(space < 0 ? item : item[..space], space < 0 ? "" : item[(space + 1)..]);
        }

        return failed;
    }
}
