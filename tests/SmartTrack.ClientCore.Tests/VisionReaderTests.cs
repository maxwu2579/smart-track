using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The USB camera reader started with Smart Track: its settings, its command line and its supervision. The reader is
/// played by a small .cmd script; no camera and no OCR are used.
/// </summary>
public sealed class VisionReaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "stv2-reader-" + Guid.NewGuid().ToString("N"));

    public VisionReaderTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A log file may still be closing; the temp folder is cleaned by Windows.
        }
    }

    private static CameraOptions Camera(string host = "127.0.0.1", int port = 2111, string folder = "") => new()
    {
        Mode = CameraOptions.SickTcpMode, Host = host, Port = port,
        ImagePreview = new ImagePreviewOptions { Folder = folder, Match = "ImageNumber", NumberField = "Img" },
    };

    private static MachineOptions Machine(string counter = "D200") => new() { Source = MachineOptions.MxComponent, BottleCounter = counter };

    [Fact]
    public void Settings_are_checked_saved_and_an_unreadable_file_means_off()
    {
        Assert.Null(VisionReaderSettings.Off.Problem());
        Assert.Contains("camera number", new VisionReaderSettings(false, 10, "", 0).Problem());
        Assert.Contains("delay", new VisionReaderSettings(false, 0, "", 1001).Problem());
        Assert.Contains("layout", new VisionReaderSettings(true, 0, "", 0).Problem());
        Assert.Contains("layout", new VisionReaderSettings(true, 0, "layout.json", 0).Problem());

        var store = new VisionReaderStore(_folder);
        Assert.Equal(VisionReaderSettings.Off, store.Load());
        var on = new VisionReaderSettings(true, 1, Path.Combine(_folder, "layout.json"), 40);
        Assert.Null(store.Save(on));
        Assert.Equal(on, store.Load());
        Assert.NotNull(store.Save(on with { Camera = -1 }));
        Assert.Equal(on, store.Load());

        File.WriteAllText(store.FilePath, "not json");
        Assert.Equal(VisionReaderSettings.Off, store.Load());
    }

    [Fact]
    public void The_command_line_answers_on_this_pc_one_result_per_trigger_and_saves_pictures_for_the_preview()
    {
        var settings = new VisionReaderSettings(true, 1, @"C:\labels\layout.json", 40);

        var arguments = VisionReaderHost.Arguments(settings, Camera(folder: @"C:\images"), Machine(), layoutExists: true, out var problem);

        Assert.Null(problem);
        Assert.Equal(
            ["serve", "--webcam", "1", "--layout", @"C:\labels\layout.json", "--read", "ocr", "--host", "127.0.0.1", "--port", "2111",
             "--trigger", "command", "--latency-ms", "40", "--image-folder", @"C:\images"],
            arguments);
        Assert.DoesNotContain("--image-folder", VisionReaderHost.Arguments(settings, Camera(), Machine(), true, out _)!);
        Assert.NotNull(VisionReaderHost.Arguments(settings, Camera(host: "localhost"), Machine(), true, out _));
    }

    [Theory]
    [InlineData("192.168.0.10", 2111, "D200", true, "127.0.0.1")]
    [InlineData("127.0.0.1", 0, "D200", true, "port")]
    [InlineData("127.0.0.1", 2111, "", true, "bottle counter")]
    [InlineData("127.0.0.1", 2111, "D200", false, "does not exist")]
    public void The_reader_is_not_started_without_what_it_needs(string host, int port, string counter, bool layoutExists, string problem)
    {
        var settings = new VisionReaderSettings(true, 0, @"C:\labels\layout.json", 0);

        Assert.Null(VisionReaderHost.Arguments(settings, Camera(host, port), Machine(counter), layoutExists, out var found));
        Assert.Contains(problem, found);
    }

    [Fact]
    public void A_cognex_camera_triggers_itself_without_a_bottle_counter_and_is_triggered_with_one()
    {
        var settings = new VisionReaderSettings(true, 0, "", 0, VisionCameraSource.Cognex, "192.168.3.100", VisionReadMode.Qr, "t");

        var self = VisionReaderHost.Arguments(settings, Camera(folder: @"C:\images"), Machine(counter: ""), layoutExists: false, out var problem);
        Assert.Null(problem);
        Assert.Equal(
            ["serve", "--cognex", "192.168.3.100", "--read", "qr", "--qr-key", "t", "--host", "127.0.0.1", "--port", "2111",
             "--trigger", "camera", "--image-folder", @"C:\images"],
            self);

        var triggered = VisionReaderHost.Arguments(settings with { LatencyMilliseconds = 20 }, Camera(), Machine(), false, out _)!;
        Assert.Equal(["--trigger", "command", "--latency-ms", "20"], triggered.Skip(triggered.Count - 4));
    }

    [Fact]
    public void Digits_need_the_layout_and_both_reads_digits_with_the_qr_code()
    {
        var both = new VisionReaderSettings(true, 0, @"C:\labels\layout.json", 0, VisionCameraSource.Cognex, "192.168.3.100", VisionReadMode.Both, "t");
        var arguments = VisionReaderHost.Arguments(both, Camera(), Machine(counter: ""), layoutExists: true, out _)!;
        Assert.Equal(["--layout", @"C:\labels\layout.json", "--read", "both"], arguments.Skip(3).Take(4));
        Assert.DoesNotContain("--qr-key", arguments); // the part applies only when the QR code is the barcode
        Assert.Null(VisionReaderHost.Arguments(both, Camera(), Machine(counter: ""), layoutExists: false, out var problem));
        Assert.Contains("does not exist", problem);

        Assert.Contains("layout", (both with { LayoutFile = "" }).Problem());
        Assert.Null((both with { LayoutFile = "", Read = VisionReadMode.Qr }).Problem());
    }

    [Fact]
    public void The_code_type_and_the_label_dn_are_passed_only_when_set()
    {
        var code = new VisionReaderSettings(true, 0, "", 0, VisionCameraSource.Cognex, "192.168.3.100", VisionReadMode.Qr, "",
            CodeType: "code128", DnMask: "S###########", DnText: true);
        var arguments = VisionReaderHost.Arguments(code, Camera(), Machine(counter: ""), layoutExists: false, out var problem)!;
        Assert.Null(problem);
        Assert.Equal(["--read", "qr", "--code-type", "code128", "--dn", "S###########", "--dn-text"], arguments.Skip(3).Take(7));
        Assert.Equal("Code 128, DN", VisionReaderHost.ReadText(code));

        // A QR code, no DN: the arguments of a reader made before the other codes and the DN existed.
        var qr = code with { CodeType = "qr", DnMask = "", DnText = false };
        var plain = VisionReaderHost.Arguments(qr, Camera(), Machine(counter: ""), layoutExists: false, out _)!;
        Assert.DoesNotContain("--code-type", plain);
        Assert.DoesNotContain("--dn", plain);
        Assert.Equal("QR code", VisionReaderHost.ReadText(qr));

        // Digits + codes: the code type is not used (the digits are the barcode), the DN is.
        var both = code with { Read = VisionReadMode.Both, LayoutFile = @"C:\labels\layout.json", DnText = false };
        var withDigits = VisionReaderHost.Arguments(both, Camera(), Machine(counter: ""), layoutExists: true, out _)!;
        Assert.DoesNotContain("--code-type", withDigits);
        Assert.Equal(["--dn", "S###########"], withDigits.SkipWhile(a => a != "--dn").Take(2));
        Assert.Equal("text row + codes, DN", VisionReaderHost.ReadText(both));
    }

    [Theory]
    [InlineData("nope", "", false, VisionReadMode.Qr, "type of code")]
    [InlineData("qr", "S#;#", false, VisionReadMode.Qr, "pattern may use")]
    [InlineData("qr", "S###", false, VisionReadMode.Ocr, "looked for in the codes")]
    [InlineData("qr", "", true, VisionReadMode.Qr, "DN pattern before")]
    public void Bad_code_and_dn_settings_are_not_saved(string codeType, string dnMask, bool dnText, VisionReadMode read, string problem)
    {
        var settings = new VisionReaderSettings(false, 0, @"C:\labels\layout.json", 0, Read: read, CodeType: codeType, DnMask: dnMask, DnText: dnText);
        Assert.Contains(problem, settings.Problem());
    }

    [Fact]
    public void Decoder_checks_and_text_options_are_passed_only_when_set()
    {
        var code = new VisionReaderSettings(true, 0, "", 0, VisionCameraSource.Cognex, "192.168.3.100", VisionReadMode.Qr, "",
            CodeType: "code128", Decoder: "aggressive", TimeoutMilliseconds: 300, ExpectCodes: 2, CodeFormat: "####################",
            MinGrade: 2, RejectOnCheckFail: true, DotPrint: true, TextFields: "Batch=#######; Date=##.##.####");
        Assert.Null(code.Problem());
        var arguments = VisionReaderHost.Arguments(code, Camera(), Machine(counter: ""), layoutExists: false, out _)!;
        Assert.Equal(
            ["--decoder", "aggressive", "--timeout-ms", "300", "--expect-codes", "2", "--min-grade", "2",
             "--code-format", "####################", "--dot-print", "--text-field", "Batch=#######",
             "--text-field", "Date=##.##.####", "--on-fail", "reject"],
            arguments.SkipWhile(a => a != "--decoder").TakeWhile(a => a != "--host"));
        Assert.Equal("Code 128, checks (reject)", VisionReaderHost.ReadText(code));

        var row = new VisionReaderSettings(true, 0, @"C:\labels\layout.json", 0, Read: VisionReadMode.Ocr,
            OcrChars: "custom", OcrCustom: "THA0123456789", OcrFormat: "THA#######");
        var rowArguments = VisionReaderHost.Arguments(row, Camera(), Machine(), layoutExists: true, out _)!;
        Assert.Equal(["--ocr-chars", "custom", "--ocr-custom", "THA0123456789", "--ocr-format", "THA#######"],
            rowArguments.SkipWhile(a => a != "--ocr-chars").Take(6));
        Assert.DoesNotContain("--decoder", rowArguments);
        Assert.DoesNotContain("--on-fail", rowArguments); // record only is the reader's default
        Assert.Equal("text row, checks", VisionReaderHost.ReadText(row));

        var plain = VisionReaderHost.Arguments(code with
        {
            Decoder = "balanced", TimeoutMilliseconds = 0, ExpectCodes = 0, CodeFormat = "", MinGrade = 0, DotPrint = false, TextFields = "",
        }, Camera(), Machine(counter: ""), layoutExists: false, out _)!;
        Assert.DoesNotContain(plain, a => a is "--decoder" or "--timeout-ms" or "--expect-codes" or "--min-grade" or "--code-format"
            or "--dot-print" or "--text-field" or "--on-fail");
    }

    [Theory]
    [InlineData(VisionReadMode.Ocr, "ExpectCodes", "need the codes")]
    [InlineData(VisionReadMode.Both, "CodeFormat", "choose Read: Code")]
    [InlineData(VisionReadMode.Qr, "OcrFormat", "checks the text row")]
    [InlineData(VisionReadMode.Qr, "Decoder", "decoder mode")]
    [InlineData(VisionReadMode.Qr, "Custom", "Custom needs")]
    [InlineData(VisionReadMode.Qr, "TextFields", "Not usable")]
    [InlineData(VisionReadMode.Qr, "TwiceNamed", "given twice")]
    [InlineData(VisionReadMode.Qr, "Reserved", "Not usable")]
    public void Check_and_text_settings_that_do_not_fit_are_not_saved(VisionReadMode read, string what, string problem)
    {
        var settings = new VisionReaderSettings(false, 0, @"C:\labels\layout.json", 0, Read: read);
        settings = what switch
        {
            "ExpectCodes" => settings with { ExpectCodes = 1 },
            "CodeFormat" => settings with { CodeFormat = "#" },
            "OcrFormat" => settings with { OcrFormat = "#" },
            "Decoder" => settings with { Decoder = "max" },
            "Custom" => settings with { OcrChars = "custom", OcrCustom = "" },
            "TextFields" => settings with { TextFields = "Batch" },
            "TwiceNamed" => settings with { TextFields = "Batch=#; batch=##" },
            _ => settings with { TextFields = "Check=#" },
        };
        Assert.Contains(problem, settings.Problem());
    }

    [Fact]
    public void Saved_settings_from_before_the_codes_read_as_a_qr_code_without_dn()
    {
        var folder = Path.Combine(Path.GetTempPath(), "st-vision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, VisionReaderStore.FileName),
                """{"Enabled":false,"Camera":0,"LayoutFile":"","LatencyMilliseconds":0,"Source":1,"CognexAddress":"192.168.3.100","Read":1,"QrKey":"t"}""");
            var loaded = new VisionReaderStore(folder).Load();
            Assert.Equal(("qr", "", false, "t"), (loaded.CodeType, loaded.DnMask, loaded.DnText, loaded.QrKey));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("", "IP address")]
    [InlineData("127.0.0.1", "IP address")]
    [InlineData("192.168.3", "IP address")]
    [InlineData("camera.local", "IP address")]
    public void A_cognex_camera_needs_its_ip_address(string address, string problem)
    {
        var settings = new VisionReaderSettings(false, 0, "", 0, VisionCameraSource.Cognex, address, VisionReadMode.Qr);
        Assert.Contains(problem, settings.Problem());
    }

    [Theory]
    [InlineData("t", true)]
    [InlineData("", true)]
    [InlineData("serial_no.2-x", true)]
    [InlineData("t;x", false)]
    [InlineData("t x", false)]
    [InlineData("中", false)]
    public void The_qr_code_part_is_a_parameter_name(string key, bool valid)
    {
        var settings = new VisionReaderSettings(false, 0, "", 0, Read: VisionReadMode.Qr, QrKey: key);
        Assert.Equal(valid, settings.Problem() is null);
    }

    [Fact]
    public void Settings_saved_before_the_cognex_camera_read_as_a_usb_camera_reading_digits()
    {
        var store = new VisionReaderStore(_folder);
        var layout = Path.Combine(_folder, "layout.json").Replace("\\", "\\\\");
        File.WriteAllText(store.FilePath, $"{{\"Enabled\":true,\"Camera\":1,\"LayoutFile\":\"{layout}\",\"LatencyMilliseconds\":40}}");

        var loaded = store.Load();

        Assert.True(loaded.Enabled);
        Assert.Equal((VisionCameraSource.Usb, "", VisionReadMode.Ocr, ""), (loaded.Source, loaded.CognexAddress, loaded.Read, loaded.QrKey));
        var cognex = loaded with { Source = VisionCameraSource.Cognex, CognexAddress = "192.168.3.100", Read = VisionReadMode.Both, QrKey = "t" };
        Assert.Null(store.Save(cognex));
        Assert.Equal(cognex, store.Load());
    }

    private VisionReaderHost Host(string? program, VisionReaderSettings settings, out string log)
    {
        var store = new VisionReaderStore(_folder);
        Assert.Null(store.Save(settings));
        var logs = Path.Combine(_folder, "logs");
        log = Path.Combine(logs, "vision-reader.log");
        return new VisionReaderHost(() => program, store, () => Camera(), () => Machine(), logs, NullLogger<VisionReaderHost>.Instance);
    }

    private string Script(string name, string body)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "@echo off\r\n" + body + "\r\n");
        return path;
    }

    private string Layout()
    {
        var path = Path.Combine(_folder, "layout.json");
        File.WriteAllText(path, "{}");
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for: {what}");
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Switched_on_it_runs_with_its_command_line_logged_and_switched_off_it_is_ended()
    {
        var program = Script("reader.cmd", "echo reader up %*\r\nping -n 60 127.0.0.1 >nul");
        var settings = new VisionReaderSettings(true, 2, Layout(), 25);
        await using var host = Host(program, settings, out var log);

        await host.ApplyAsync();
        await WaitUntilAsync(() => File.Exists(log) && ReadShared(log).Contains("reader up serve", StringComparison.Ordinal), "the reader's output");

        Assert.Equal(VisionReaderState.Running, host.Status.State);
        Assert.Contains("--webcam 2", ReadShared(log));
        Assert.Contains("--latency-ms 25", ReadShared(log));

        Assert.Null(host.Store.Save(settings with { Enabled = false }));
        await host.ApplyAsync();
        Assert.Equal(VisionReaderState.Off, host.Status.State);
    }

    [Fact]
    public async Task A_reader_that_stops_by_itself_is_started_again()
    {
        var program = Script("reader.cmd", "echo run>>\"%~dp0runs.txt\"\r\nexit /b 3");
        await using var host = Host(program, new VisionReaderSettings(true, 0, Layout(), 0), out _);
        var states = new List<VisionReaderState>();
        host.StatusChanged += (_, status) => { lock (states) { states.Add(status.State); } };

        await host.ApplyAsync();
        var runs = Path.Combine(_folder, "runs.txt");
        await WaitUntilAsync(() => File.Exists(runs) && File.ReadAllLines(runs).Length >= 2, "a second start");

        lock (states)
        {
            Assert.Contains(VisionReaderState.Restarting, states);
        }
    }

    [Fact]
    public async Task Without_the_program_or_its_layout_it_says_why_and_starts_nothing()
    {
        await using (var missing = Host(null, new VisionReaderSettings(true, 0, Layout(), 0), out _))
        {
            await missing.ApplyAsync();
            Assert.Equal(VisionReaderState.Problem, missing.Status.State);
            Assert.Contains("not installed", missing.Status.Text);
        }

        var program = Script("reader.cmd", "echo should not run>\"%~dp0ran.txt\"");
        await using var noLayout = Host(program, new VisionReaderSettings(true, 0, Path.Combine(_folder, "gone.json"), 0), out _);
        await noLayout.ApplyAsync();
        Assert.Equal(VisionReaderState.Problem, noLayout.Status.State);
        Assert.Contains("does not exist", noLayout.Status.Text);
        Assert.False(File.Exists(Path.Combine(_folder, "ran.txt")));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
