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
            ["serve", "--webcam", "1", "--layout", @"C:\labels\layout.json", "--host", "127.0.0.1", "--port", "2111",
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
