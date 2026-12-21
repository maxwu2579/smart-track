using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.ClientCore.Production;

/// <summary>Which camera the reader takes its pictures from.</summary>
public enum VisionCameraSource
{
    /// <summary>A USB camera on this PC (Camera number).</summary>
    Usb,

    /// <summary>A Cognex In-Sight camera on the network (its IP address): pictures by FTP, triggered over Native Mode.</summary>
    Cognex,
}

/// <summary>What the reader sends as the barcode.</summary>
public enum VisionReadMode
{
    /// <summary>The digit row (OCR, with the taught label layout).</summary>
    Ocr,

    /// <summary>A code of the label, of the type CodeType (QR code by default): its whole content, or one parameter of the
    /// web address in it (QrKey). Every other code is also recorded, as a Camera field named by its type.</summary>
    Qr,

    /// <summary>The digit row; every code is also recorded, as a Camera field named by its type (QR, DataMatrix...).</summary>
    Both,

    /// <summary>The reading tools drawn in Settings › Camera › Reading tools: boxes in a fixed place, each a code or a
    /// text, each its own Camera field; one of them is the barcode, and Check says which did not pass.</summary>
    Tools,
}

/// <summary>
/// The camera reader (vision, <c>SmartTrack.Vision.exe</c>) on this PC: whether Smart Track starts it, which camera it
/// uses (a USB camera, or a Cognex camera by its IP address), what it reads (digits, QR code or both), where the taught
/// label layout is, and the camera's delay. Saved in the client's state folder; a file saved before the Cognex camera
/// and the QR code existed reads as a USB camera reading digits.
/// </summary>
public sealed record VisionReaderSettings(
    bool Enabled,
    int Camera,
    string LayoutFile,
    int LatencyMilliseconds,
    VisionCameraSource Source = VisionCameraSource.Usb,
    string CognexAddress = "",
    VisionReadMode Read = VisionReadMode.Ocr,
    string QrKey = "",
    string CodeType = "qr",
    string DnMask = "",
    bool DnText = false,
    string Decoder = "balanced",
    int TimeoutMilliseconds = 0,
    int ExpectCodes = 0,
    string CodeFormat = "",
    int MinGrade = 0,
    bool RejectOnCheckFail = false,
    string OcrChars = "digits",
    string OcrCustom = "",
    bool DotPrint = false,
    string OcrFormat = "",
    string TextFields = "")
{
    public const int MaxCamera = 9;
    public const int MaxLatencyMilliseconds = 1000;
    public const int MaxQrKeyLength = 32;
    public const int MaxDnMaskLength = 64;
    public const int MaxTimeoutMilliseconds = 5000;
    public const int MaxExpectCodes = 6;
    public const int MaxTextFields = 4;
    public const int MaxOcrCustomLength = 64;

    /// <summary>How hard the reader tries to decode (the reader's --decoder), as the SICK Nova code tools.</summary>
    public static IReadOnlyList<(string Key, string Name)> Decoders { get; } =
        [("fast", "Fast"), ("balanced", "Balanced"), ("aggressive", "Aggressive")];

    /// <summary>The characters the text row may hold (the reader's --ocr-chars).</summary>
    public static IReadOnlyList<(string Key, string Name)> OcrCharSets { get; } =
        [("digits", "Digits"), ("letters", "Letters"), ("alnum", "Letters and digits"), ("custom", "Custom")];

    private static readonly HashSet<string> ReservedFieldNames =
        new(["ocr", "score", "count", "img", "check", "barcode", "labeldn", "labeldnfrom"], StringComparer.OrdinalIgnoreCase);

    /// <summary>A check is set: the reader sends the field Check (OK, or FAIL and why).</summary>
    public bool HasChecks => Read == VisionReadMode.Tools || ExpectCodes > 0 || MinGrade > 0 || (CodeFormat ?? "").Length > 0 || (OcrFormat ?? "").Length > 0
        || (TextFields ?? "").Trim().Length > 0;

    /// <summary>"Batch=#######; Date=##.##.####" as name and mask pairs, or why it cannot be used.</summary>
    public static (IReadOnlyList<(string Name, string Mask)> Fields, string? Problem) ParseTextFields(string? text)
    {
        var fields = new List<(string, string)>();
        foreach (var part in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = part.IndexOf('=');
            var name = at < 0 ? "" : part[..at].Trim();
            var mask = at < 0 ? "" : part[(at + 1)..].Trim();
            if (name.Length is < 1 or > 32 || !char.IsAsciiLetter(name[0]) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                || ReservedFieldNames.Contains(name) || mask.Length == 0 || !IsValidMask(mask))
            {
                return ([], $"Text fields are NAME=PATTERN separated by ';', for example Batch=#######; Date=##.##.####. Not usable: {part}");
            }

            if (fields.Any(f => string.Equals(f.Item1, name, StringComparison.OrdinalIgnoreCase)))
            {
                return ([], $"Each text field needs its own name: {name} is given twice.");
            }

            fields.Add((name, mask));
        }

        return fields.Count > MaxTextFields ? ([], $"{MaxTextFields} text fields at most.") : (fields, null);
    }

    /// <summary>The code types that can be the barcode (the reader's --code-type), with their names.</summary>
    public static IReadOnlyList<(string Key, string Name)> CodeTypes { get; } =
    [
        ("qr", "QR code"), ("datamatrix", "Data Matrix"), ("code128", "Code 128"), ("code39", "Code 39"),
        ("ean13", "EAN-13"), ("ean8", "EAN-8"), ("upca", "UPC-A"), ("itf", "ITF"), ("pdf417", "PDF417"),
        ("aztec", "Aztec"), ("any", "Any code (the first found)"),
    ];

    /// <summary>The name of a code type, e.g. "Code 128".</summary>
    public static string CodeTypeName(string key) =>
        CodeTypes.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.Ordinal)).Name ?? key;

    /// <summary>A pattern (DN, barcode or text format): letters, digits, '#' (a digit), '@' (a letter), '*' (any one
    /// character), '_', '.', '/', ':', '-'.</summary>
    public static bool IsValidMask(string mask) =>
        mask.Length <= MaxDnMaskLength && mask.All(c => char.IsAsciiLetterOrDigit(c) || c is '#' or '@' or '*' or '_' or '.' or '/' or ':' or '-');

    public static VisionReaderSettings Off { get; } = new(false, 0, "", 0);

    /// <summary>The digit row needs the taught label layout; the QR code alone does not.</summary>
    public bool NeedsLayout => Read is VisionReadMode.Ocr or VisionReadMode.Both;

    /// <summary>Why these values cannot be saved, or null. A layout file is required only when the reader is on and reads digits.</summary>
    public string? Problem()
    {
        if (!Enum.IsDefined(Source) || !Enum.IsDefined(Read))
        {
            return "Choose the camera and what it reads.";
        }

        if (Camera is < 0 or > MaxCamera)
        {
            return $"The camera number must be 0 to {MaxCamera} (0 is the first camera Windows found).";
        }

        if (LatencyMilliseconds is < 0 or > MaxLatencyMilliseconds)
        {
            return $"The camera delay must be 0 to {MaxLatencyMilliseconds} ms.";
        }

        if (Source == VisionCameraSource.Cognex
            && (!IPAddress.TryParse(CognexAddress ?? "", out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
                || IPAddress.IsLoopback(address) || (CognexAddress ?? "").Count(c => c == '.') != 3))
        {
            return "Type the Cognex camera's IP address, for example 192.168.3.100.";
        }

        if ((QrKey ?? "").Length > MaxQrKeyLength || (QrKey ?? "").Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')))
        {
            return $"The code part is the name of a web address parameter in the code (for example t): letters, digits, '_', '.', '-', {MaxQrKeyLength} at most. Leave it empty to use the whole code.";
        }

        if (!CodeTypes.Any(t => string.Equals(t.Key, CodeType, StringComparison.Ordinal)))
        {
            return "Choose the type of code used as the barcode.";
        }

        if (!IsValidMask(DnMask ?? "") || !IsValidMask(CodeFormat ?? "") || !IsValidMask(OcrFormat ?? ""))
        {
            return $"A pattern may use letters, digits and # (a digit), @ (a letter), * (any one character), _ . / : -, {MaxDnMaskLength} at most. Example: S###########.";
        }

        if ((DnMask ?? "").Length > 0 && Read == VisionReadMode.Ocr)
        {
            return "The DN is looked for in the codes: choose Read: Code, or Digits + codes. Or leave the DN pattern empty.";
        }

        if (DnText && (DnMask ?? "").Length == 0)
        {
            return "Type the DN pattern before choosing to look for it in the printed text.";
        }

        if (Read == VisionReadMode.Tools && ((DnMask ?? "").Length > 0 || ExpectCodes > 0 || (CodeFormat ?? "").Length > 0
            || (OcrFormat ?? "").Length > 0 || (TextFields ?? "").Trim().Length > 0 || (QrKey ?? "").Length > 0))
        {
            return "With Read: Reading tools, each tool says what it reads and checks: leave the DN, the code and text checks and the text fields empty.";
        }

        if (!Decoders.Any(d => d.Key == Decoder) || TimeoutMilliseconds is < 0 or > MaxTimeoutMilliseconds)
        {
            return $"Choose the decoder mode; the timeout is 0 to {MaxTimeoutMilliseconds} ms (0 = no limit).";
        }

        if (ExpectCodes is < 0 or > MaxExpectCodes || MinGrade is < 0 or > 4)
        {
            return $"Expected codes is 0 to {MaxExpectCodes} (0 = no check); the minimum grade is Off or 1 to 4.";
        }

        if (Read == VisionReadMode.Ocr && (ExpectCodes > 0 || MinGrade > 0 || (CodeFormat ?? "").Length > 0))
        {
            return "The code checks need the codes: choose Read: Code, or Text row + codes.";
        }

        if ((CodeFormat ?? "").Length > 0 && Read != VisionReadMode.Qr)
        {
            return "The barcode format checks the code that is the barcode: choose Read: Code.";
        }

        if (!OcrCharSets.Any(c => c.Key == OcrChars)
            || (OcrChars == "custom" && ((OcrCustom ?? "").Length is 0 or > MaxOcrCustomLength
                || (OcrCustom ?? "").Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '/' or ':' or '_' or '+' or '#')))))
        {
            return $"Choose the text characters; Custom needs the characters themselves (letters, digits, - . / : _ + #, {MaxOcrCustomLength} at most).";
        }

        if ((OcrFormat ?? "").Length > 0 && Read == VisionReadMode.Qr)
        {
            return "The text format checks the text row: choose Read: Text row, or Text row + codes.";
        }

        if (ParseTextFields(TextFields).Problem is { } fields)
        {
            return fields;
        }

        if (Enabled && NeedsLayout && (string.IsNullOrWhiteSpace(LayoutFile) || !Path.IsPathFullyQualified(LayoutFile)))
        {
            return "Choose the label layout file (layout.json, made with the reader's teach command). Reading the QR code alone needs none.";
        }

        return null;
    }

    /// <summary>"USB camera reader" or "Cognex camera reader", for the status line.</summary>
    public string Name => Source == VisionCameraSource.Cognex ? "Cognex camera reader" : "USB camera reader";
}

public sealed class VisionReaderStore(string directory)
{
    public const string FileName = "vision-reader.json";

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public VisionReaderSettings Load()
    {
        try
        {
            var stored = JsonSerializer.Deserialize<VisionReaderSettings>(File.ReadAllText(FilePath));
            stored = stored is null ? null : stored with
            {
                LayoutFile = stored.LayoutFile ?? "", CognexAddress = stored.CognexAddress ?? "", QrKey = stored.QrKey ?? "",
                CodeType = string.IsNullOrEmpty(stored.CodeType) ? "qr" : stored.CodeType, DnMask = stored.DnMask ?? "",
                Decoder = string.IsNullOrEmpty(stored.Decoder) ? "balanced" : stored.Decoder, CodeFormat = stored.CodeFormat ?? "",
                OcrChars = string.IsNullOrEmpty(stored.OcrChars) ? "digits" : stored.OcrChars, OcrCustom = stored.OcrCustom ?? "",
                OcrFormat = stored.OcrFormat ?? "", TextFields = stored.TextFields ?? "",
            };
            return stored is not null && stored.Problem() is null ? stored : VisionReaderSettings.Off;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return VisionReaderSettings.Off;
        }
    }

    /// <summary>Null when saved, otherwise why not.</summary>
    public string? Save(VisionReaderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Problem() is { } problem)
        {
            return problem;
        }

        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            return $"The reader settings could not be saved ({exception.GetType().Name}).";
        }
    }
}

public enum VisionReaderState
{
    Off,
    Running,

    /// <summary>It stopped by itself; Smart Track starts it again after a pause.</summary>
    Restarting,

    /// <summary>It cannot be started with these settings (for example the program or the layout file is missing).</summary>
    Problem,
}

public sealed record VisionReaderStatus(VisionReaderState State, string Text);

/// <summary>
/// Starts the USB camera reader with Smart Track and keeps it running: when it stops by itself it is started again after
/// a growing pause (1 s up to 30 s; back to 1 s after a minute of running). It is a child of Smart Track in a Windows
/// job, so it also ends when Smart Track ends in any way. Its output goes to <c>logs\vision-reader.log</c> in the state
/// folder. It answers on the Camera connection (127.0.0.1 and the Camera port), one result per trigger, so it needs the
/// bottle counter (Settings › Machine link).
/// </summary>
public sealed class VisionReaderHost : IAsyncDisposable, IDisposable
{
    public const string ProgramName = "SmartTrack.Vision";
    public const long MaxLogBytes = 10L * 1024 * 1024;

    private static readonly TimeSpan[] Pauses =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private static readonly TimeSpan Healthy = TimeSpan.FromMinutes(1);

    private readonly Func<string?> _program;
    private readonly VisionReaderStore _store;
    private readonly Func<CameraOptions> _camera;
    private readonly Func<MachineOptions> _machine;
    private readonly string _logDirectory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _supervisor;
    private VisionReaderStatus _status = new(VisionReaderState.Off, "USB camera reader: off.");
    private bool _disposed;

    public VisionReaderHost(
        Func<string?> program, VisionReaderStore store, Func<CameraOptions> camera, Func<MachineOptions> machine,
        string logDirectory, ILogger<VisionReaderHost> logger)
    {
        _program = program;
        _store = store;
        _camera = camera;
        _machine = machine;
        _logDirectory = logDirectory;
        _logger = logger;
    }

    /// <summary>Where the installed reader is: <c>vision\SmartTrack.Vision\SmartTrack.Vision.exe</c> beside the client folder.</summary>
    public static string? InstalledProgram()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "vision", ProgramName, ProgramName + ".exe"));
        return File.Exists(path) ? path : null;
    }

    public VisionReaderStore Store => _store;

    public VisionReaderStatus Status => Volatile.Read(ref _status);

    public event EventHandler<VisionReaderStatus>? StatusChanged;

    /// <summary>
    /// The reader's command line, or null with why it cannot run. Pure: the caller supplies everything it looks at.
    /// </summary>
    public static IReadOnlyList<string>? Arguments(
        VisionReaderSettings settings, CameraOptions camera, MachineOptions machine, bool layoutExists, out string? problem,
        string? toolsFile = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(machine);
        problem = settings.Problem()
            ?? (settings.NeedsLayout && !layoutExists ? $"the label layout file {settings.LayoutFile} does not exist." : null)
            ?? (settings.Read == VisionReadMode.Tools && toolsFile is null
                ? "no reading tools are saved yet: draw them in Settings › Camera › Reading tools." : null)
            ?? (!string.Equals(camera.Mode, CameraOptions.SickTcpMode, StringComparison.Ordinal)
                ? "the Camera is not set to the real camera connection (SICK TCP)." : null)
            ?? (!IsThisPc(camera.Host)
                ? "the Camera IP address must be 127.0.0.1 (the reader runs on this PC). Set it in the Camera result link above." : null)
            ?? (camera.Port is < 1 or > 65535 ? "the Camera TCP port is not set." : null)
            ?? (settings.Source == VisionCameraSource.Usb && string.IsNullOrWhiteSpace(machine.BottleCounter)
                ? "the reader takes one picture per bottle, so it needs the bottle counter (Settings › Machine link)." : null);
        if (problem is not null)
        {
            return null;
        }

        // A USB camera is always triggered by Smart Track (bottle counter). A Cognex camera is triggered by Smart Track
        // when the bottle counter is set (SE8 over Native Mode), otherwise it triggers itself (its trigger input, or
        // the Trigger button of In-Sight Explorer) and each picture it takes is one result.
        var triggered = settings.Source == VisionCameraSource.Usb || !string.IsNullOrWhiteSpace(machine.BottleCounter);
        var arguments = new List<string> { "serve" };
        arguments.AddRange(settings.Source == VisionCameraSource.Cognex
            ? ["--cognex", settings.CognexAddress]
            : ["--webcam", settings.Camera.ToString(CultureInfo.InvariantCulture)]);
        if (settings.NeedsLayout)
        {
            arguments.AddRange(["--layout", settings.LayoutFile]);
        }

        arguments.AddRange(["--read", settings.Read.ToString().ToLowerInvariant()]);
        if (settings.Read == VisionReadMode.Tools)
        {
            arguments.AddRange(["--tools", toolsFile!]);
        }

        if (settings.Read == VisionReadMode.Qr && settings.CodeType != "qr")
        {
            arguments.AddRange(["--code-type", settings.CodeType]);
        }

        if (settings.Read == VisionReadMode.Qr && settings.QrKey.Length > 0)
        {
            arguments.AddRange(["--qr-key", settings.QrKey]);
        }

        if (settings.Read != VisionReadMode.Ocr && settings.DnMask.Length > 0)
        {
            arguments.AddRange(["--dn", settings.DnMask]);
            if (settings.DnText)
            {
                arguments.Add("--dn-text");
            }
        }

        // Only what differs from the reader's defaults: a reader made before these options starts as before.
        if (settings.Read != VisionReadMode.Ocr)
        {
            if (settings.Decoder != "balanced")
            {
                arguments.AddRange(["--decoder", settings.Decoder]);
            }

            if (settings.TimeoutMilliseconds > 0)
            {
                arguments.AddRange(["--timeout-ms", settings.TimeoutMilliseconds.ToString(CultureInfo.InvariantCulture)]);
            }

            if (settings.ExpectCodes > 0)
            {
                arguments.AddRange(["--expect-codes", settings.ExpectCodes.ToString(CultureInfo.InvariantCulture)]);
            }

            if (settings.MinGrade > 0)
            {
                arguments.AddRange(["--min-grade", settings.MinGrade.ToString(CultureInfo.InvariantCulture)]);
            }
        }

        if (settings.Read == VisionReadMode.Qr && settings.CodeFormat.Length > 0)
        {
            arguments.AddRange(["--code-format", settings.CodeFormat]);
        }

        if (settings.Read is VisionReadMode.Ocr or VisionReadMode.Both)
        {
            if (settings.OcrChars != "digits")
            {
                arguments.AddRange(["--ocr-chars", settings.OcrChars]);
                if (settings.OcrChars == "custom")
                {
                    arguments.AddRange(["--ocr-custom", settings.OcrCustom]);
                }
            }

            if (settings.OcrFormat.Length > 0)
            {
                arguments.AddRange(["--ocr-format", settings.OcrFormat]);
            }
        }

        if (settings.DotPrint && settings.Read != VisionReadMode.Tools)
        {
            arguments.Add("--dot-print");
        }

        foreach (var (name, mask) in VisionReaderSettings.ParseTextFields(settings.TextFields).Fields)
        {
            arguments.AddRange(["--text-field", $"{name}={mask}"]);
        }

        if (settings.HasChecks && settings.RejectOnCheckFail)
        {
            arguments.AddRange(["--on-fail", "reject"]);
        }

        arguments.AddRange(["--host", "127.0.0.1", "--port", camera.Port.ToString(CultureInfo.InvariantCulture)]);
        arguments.AddRange(triggered
            ? ["--trigger", "command", "--latency-ms", settings.LatencyMilliseconds.ToString(CultureInfo.InvariantCulture)]
            : ["--trigger", "camera"]);
        if (camera.ImagePreview.Folder is { Length: > 0 } folder
            && string.Equals(camera.ImagePreview.Match, "ImageNumber", StringComparison.Ordinal)
            && string.Equals(camera.ImagePreview.NumberField, "Img", StringComparison.Ordinal))
        {
            arguments.AddRange(["--image-folder", folder]);
        }

        return arguments;
    }

    /// <summary>"text row", "QR code", "Code 128 (t)" or "text row + codes", then ", DN" and ", checks" when set.</summary>
    public static string ReadText(VisionReaderSettings settings) => settings.Read switch
    {
        VisionReadMode.Qr => (settings.QrKey.Length > 0 ? $"{CodeName(settings.CodeType)} ({settings.QrKey})" : CodeName(settings.CodeType)) + Dn(settings) + Checks(settings),
        VisionReadMode.Both => "text row + codes" + Dn(settings) + Checks(settings),
        VisionReadMode.Tools => "reading tools" + (settings.RejectOnCheckFail ? " (reject)" : ""),
        _ => "text row" + Checks(settings),
    };

    private static string Checks(VisionReaderSettings settings) =>
        !settings.HasChecks ? "" : settings.RejectOnCheckFail ? ", checks (reject)" : ", checks";

    private static string CodeName(string key) => key == "any" ? "any code" : VisionReaderSettings.CodeTypeName(key);

    private static string Dn(VisionReaderSettings settings) => settings.DnMask.Length > 0 ? ", DN" : "";

    private static bool IsThisPc(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>Stops the reader if it runs, then starts it with the saved settings when they are on. Safe to call again.</summary>
    public async Task ApplyAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            await StopCoreAsync().ConfigureAwait(false);
            var settings = _store.Load();
            if (!settings.Enabled)
            {
                SetStatus(VisionReaderState.Off, "USB camera reader: off.");
                return;
            }

            var program = _program();
            if (program is null)
            {
                SetStatus(VisionReaderState.Problem, "USB camera reader: NOT STARTED - the reader program is not installed with this Smart Track.");
                return;
            }

            var tools = Path.Combine(Path.GetDirectoryName(_store.FilePath)!, ReadingToolsStore.FileName);
            if (Arguments(settings, _camera(), _machine(), File.Exists(settings.LayoutFile), out var problem,
                    File.Exists(tools) ? tools : null) is not { } arguments)
            {
                SetStatus(VisionReaderState.Problem, $"{settings.Name}: NOT STARTED - {problem}");
                return;
            }

            _stop = new CancellationTokenSource();
            var stop = _stop.Token;
            _supervisor = Task.Run(() => SuperviseAsync(program, arguments, settings, stop));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task SuperviseAsync(string program, IReadOnlyList<string> arguments, VisionReaderSettings settings, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            EndStrayReaders();
            Process? process;
            try
            {
                process = Launch(program, arguments);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
            {
                _logger.LogError("The USB camera reader could not be started ({ExceptionType}).", exception.GetType().Name);
                SetStatus(VisionReaderState.Problem, $"{settings.Name}: NOT STARTED - Windows refused to start it ({exception.Message}).");
                return;
            }

            var started = Stopwatch.StartNew();
            TimeSpan pause;
            _logger.LogInformation("USB camera reader started (camera {Camera}, delay {Latency} ms). Pid={Pid}",
                settings.Camera, settings.LatencyMilliseconds, process.Id);
            SetStatus(VisionReaderState.Running, settings.Source == VisionCameraSource.Cognex
                ? $"{settings.Name}: RUNNING (camera {settings.CognexAddress}, reads {ReadText(settings)})."
                : $"{settings.Name}: RUNNING (camera {settings.Camera}, delay {settings.LatencyMilliseconds} ms, reads {ReadText(settings)}).");
            using (process)
            {
                try
                {
                    await process.WaitForExitAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Kill(process);
                    return;
                }

                failures = started.Elapsed >= Healthy ? 1 : failures + 1;
                pause = Pauses[Math.Min(failures, Pauses.Length) - 1];
                _logger.LogWarning("The USB camera reader stopped by itself (exit code {Code}); starting it again in {Pause} s.",
                    process.ExitCode, pause.TotalSeconds);
                SetStatus(VisionReaderState.Restarting,
                    $"{settings.Name}: STOPPED (exit code {process.ExitCode}) - starting again in {pause.TotalSeconds:0} s. "
                    + $"See {Path.Combine(_logDirectory, "vision-reader.log")}.");
            }

            try
            {
                await Task.Delay(pause, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private Process Launch(string program, IReadOnlyList<string> arguments)
    {
        Directory.CreateDirectory(_logDirectory);
        var log = Path.Combine(_logDirectory, "vision-reader.log");
        if (File.Exists(log) && new FileInfo(log).Length > MaxLogBytes)
        {
            File.Move(log, log + ".1", overwrite: true);
        }

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(program)!,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var writer = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var gate = new object();
        void Write(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                }
            }
        }

        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Exited += (_, _) =>
        {
            // The streams end after the exit; give them a moment, then close the file.
            _ = Task.Delay(1000).ContinueWith(_ => { lock (gate) { writer.Dispose(); } }, TaskScheduler.Default);
        };
        Write($"--- {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} start: {Path.GetFileName(program)} {string.Join(' ', arguments)}");
        process.Start();
        ChildJob.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    // A reader left from an earlier Smart Track that ended abnormally would hold the port. Only this product's reader has
    // this program name.
    private void EndStrayReaders()
    {
        foreach (var stray in Process.GetProcessesByName(ProgramName))
        {
            using (stray)
            {
                _logger.LogWarning("Ending a USB camera reader that was still running. Pid={Pid}", stray.Id);
                Kill(stray);
            }
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already ended.
        }
    }

    private async Task StopCoreAsync()
    {
        if (_stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_supervisor is not null)
        {
            await _supervisor.ConfigureAwait(false);
        }

        _stop.Dispose();
        _stop = null;
        _supervisor = null;
        _logger.LogInformation("USB camera reader stopped.");
    }

    private void SetStatus(VisionReaderState state, string text)
    {
        var status = new VisionReaderStatus(state, text);
        Volatile.Write(ref _status, status);
        if (state == VisionReaderState.Problem)
        {
            _logger.LogWarning("{Status}", text);
        }

        StatusChanged?.Invoke(this, status);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public void Dispose()
    {
        if (!Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).Wait(TimeSpan.FromSeconds(10)))
        {
            _logger.LogWarning("The USB camera reader did not stop in time at exit; Windows ends it with Smart Track.");
        }
    }

    /// <summary>
    /// A Windows job that ends its processes when Smart Track's handle to it closes, that is when Smart Track ends in any
    /// way. Best effort: if it cannot be made, the reader is still stopped on a normal exit and ended at the next start.
    /// </summary>
    private static class ChildJob
    {
        private static readonly Lazy<IntPtr> Handle = new(Create);

        public static void Add(Process process)
        {
            if (Handle.Value != IntPtr.Zero)
            {
                _ = AssignProcessToJobObject(Handle.Value, process.Handle);
            }
        }

        private static IntPtr Create()
        {
            if (!OperatingSystem.IsWindows())
            {
                return IntPtr.Zero;
            }

            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new JobObjectExtendedLimitInformation { BasicLimitInformation = { LimitFlags = KillOnJobClose } };
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, pointer, false);
                return SetInformationJobObject(job, ExtendedLimitInformation, pointer, (uint)size) ? job : IntPtr.Zero;
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
        }

        private const uint KillOnJobClose = 0x2000;
        private const int ExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}
