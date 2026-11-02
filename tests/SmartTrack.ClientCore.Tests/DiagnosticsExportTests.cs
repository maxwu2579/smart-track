using System.IO.Compression;
using System.Text;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Logging;

namespace SmartTrack.ClientCore.Tests;

public sealed class DiagnosticsExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stv2-diagnostics-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private string Logs => Path.Combine(_root, "logs");
    private string State => Path.Combine(_root, "instance", "client-state");
    private string Desktop => Path.Combine(_root, "desktop");

    public DiagnosticsExportTests()
    {
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(State);
        Directory.CreateDirectory(Desktop);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private string Log(string name, string content, int age = 0)
    {
        var path = Path.Combine(Logs, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, _now.UtcDateTime.AddDays(-age));
        return path;
    }

    private DiagnosticsExport Export(DiagnosticsSnapshot? snapshot = null, string? desktop = null) =>
        DiagnosticsCollector.Export(snapshot ?? new DiagnosticsSnapshot(), [new("test", Logs)], State, desktop ?? Desktop, _now);

    [Theory]
    [InlineData("password=abc", "abc")]
    [InlineData("Password=hello world", "hello world")]
    [InlineData("\"password\": \"abc\"", "abc")]
    [InlineData("\"password\": \"first\nsecond\"", "second")]
    [InlineData("Password='abc def'", "abc def")]
    [InlineData("postgresql+psycopg://user:abc@localhost/db", "abc")]
    [InlineData("Authorization: Basic YWJjOmRlZg==", "YWJjOmRlZg")]
    [InlineData("\"Authorization\": \"Bearer abc\"", "abc")]
    [InlineData("Bearer short-secret", "short-secret")]
    [InlineData("API_KEY: abc", "abc")]
    [InlineData("access_token=abc", "abc")]
    [InlineData("ALTER ROLE demo PASSWORD 'abc';", "abc")]
    [InlineData("\\\"password\\\": \\\"abc\\\"", "abc")]
    [InlineData("\"Authorization\": \"abc\ncontinued\"", "continued")]
    [InlineData("raw stv2s_partial", "partial")]
    public void Labelled_secrets_are_removed(string input, string secret)
    {
        var result = DiagnosticsRedactor.Redact(input);
        Assert.DoesNotContain(secret, result);
        Assert.Contains("***", result);
    }

    [Fact]
    public void Station_keys_and_unlabelled_random_values_are_removed()
    {
        var stationKey = "stv2s_" + new string('a', 43);
        var random = "Qw5k7s9rT2v4x6Z8b0N3m5L7p9D1f3H5";
        var result = DiagnosticsRedactor.Redact($"key {stationKey} random {random}");
        Assert.DoesNotContain(stationKey, result);
        Assert.DoesNotContain(random, result);
        Assert.Equal("M420 station 1 HTTP 403", DiagnosticsRedactor.Redact("M420 station 1 HTTP 403"));
        Assert.Equal("Status=403 ErrorCode=synthetic_scan_refused", DiagnosticsRedactor.Redact("Status=403 ErrorCode=synthetic_scan_refused"));
        Assert.Equal("***", DiagnosticsRedactor.Redact(new string('a', 100000)));
    }

    [Theory]
    [InlineData("client-20261030-0001.log", true)]
    [InlineData("backend.log.3", true)]
    [InlineData("plc-manual-test.log", true)]
    [InlineData(".env", false)]
    [InlineData("pgpass", false)]
    [InlineData("backup.sql", false)]
    [InlineData("image.png", false)]
    [InlineData("client-secret.log", false)]
    [InlineData("backend.log.zip", false)]
    public void Only_owned_log_names_are_selected(string name, bool expected) =>
        Assert.Equal(expected, DiagnosticsCollector.IsLogName(name));

    [Fact]
    public void Archive_uses_seven_day_cutoff_and_sanitizes_all_text_without_altering_original()
    {
        var current = Log("client-20261030-0000.log", "password=abc\nscan PASS\n");
        Log("launcher.log", "boundary", 7);
        Log("backend.log.1", "old", 8);
        Log(".env", "DO_NOT_INCLUDE");
        Log("station.credential", "DO_NOT_INCLUDE");
        Log("image.png", "DO_NOT_INCLUDE");
        Log("backup.sql", "DO_NOT_INCLUDE");
        var export = Export();
        using var zip = ZipFile.OpenRead(export.Path);
        Assert.Equal(3, zip.Entries.Count);
        using var reader = new StreamReader(zip.GetEntry("logs/test/client-20261030-0000.log")!.Open());
        var text = reader.ReadToEnd();
        Assert.Contains("password=***", text);
        Assert.Contains("scan PASS", text);
        Assert.Contains("password=abc", File.ReadAllText(current));
        Assert.Contains(export.Notes, note => note.Contains("older than seven days"));
        Assert.All(zip.Entries, entry => Assert.True(entry.Name == "summary.txt" || DiagnosticsCollector.IsLogName(entry.Name)));
    }

    [Fact]
    public void Size_budget_prefers_latest_and_omits_older_file()
    {
        var latest = Log("backend.log", "", 0);
        var older = Log("backend.log.1", "", 1);
        using (var stream = File.OpenWrite(latest))
        {
            stream.SetLength(30 * 1024 * 1024);
        }
        using (var stream = File.OpenWrite(older))
        {
            stream.SetLength(25 * 1024 * 1024);
        }
        File.SetLastWriteTimeUtc(latest, _now.UtcDateTime);
        File.SetLastWriteTimeUtc(older, _now.UtcDateTime.AddDays(-1));
        var export = Export();
        using var zip = ZipFile.OpenRead(export.Path);
        Assert.NotNull(zip.GetEntry("logs/test/backend.log"));
        Assert.Null(zip.GetEntry("logs/test/backend.log.1"));
        Assert.True(zip.Entries.Where(e => e.Name != "summary.txt").Sum(e => e.Length) <= DiagnosticsCollector.MaxLogBytes);
        Assert.Contains(export.Notes, note => note.Contains("50 MB"));
    }

    [Fact]
    public void Locked_file_is_not_fatal_and_desktop_failure_falls_back_without_overwrite()
    {
        var path = Log("backend.log", "abc");
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var export = Export(desktop: Path.Combine(_root, "no-desktop"));
        var second = Export(desktop: Path.Combine(_root, "no-desktop"));
        Assert.NotEqual(export.Path, second.Path);
        Assert.StartsWith(Path.Combine(State, "diagnostics"), export.Path);
        Assert.Contains(export.Notes, note => note.Contains("unreadable"));
        Assert.Contains(export.Notes, note => note.Contains("Desktop not writable"));
        using var zip = ZipFile.OpenRead(export.Path);
        Assert.Single(zip.Entries);
    }

    [Fact]
    public void Summary_has_only_safe_settings_and_last_fifty_faults()
    {
        var snapshot = new DiagnosticsSnapshot();
        snapshot.Camera(new CameraOptions { Host = "127.0.0.1", ImagePreview = new() { Match = "ImageNumber" } });
        snapshot.Plc(new PlcOptions { LogicalStationNumber = 1, RejectDevice = "M420" });
        snapshot.Values["Password"] = "DO_NOT_INCLUDE";
        snapshot.Values["StationCredentialFile"] = "DO_NOT_INCLUDE";
        snapshot.Values["Camera.LiveView"] = "http://127.0.0.1/path?access_token=DO_NOT_INCLUDE#secret";
        snapshot.Faults.Add("oldest fault");
        snapshot.Faults.AddRange(Enumerable.Range(0, 50).Select(n => $"fault {n} password=abc"));
        var summary = snapshot.Summary(_now, []);
        Assert.DoesNotContain("DO_NOT_INCLUDE", summary);
        Assert.DoesNotContain("abc", summary);
        Assert.DoesNotContain("oldest fault", summary);
        Assert.Contains("ImagePreview.Match: ImageNumber", summary);
        Assert.Contains("PLC.RejectDevice: M420", summary);
        Assert.Contains("Camera.LiveView: http://127.0.0.1/path", summary);
        Assert.Contains("Camera.StartupApproved: False", summary);
    }

    [Fact]
    public void Offline_collection_does_not_treat_saved_approval_as_runtime_authority()
    {
        File.WriteAllText(Path.Combine(State, "camera-settings.json"), """
            {"Mode":"SickTcp","Host":"127.0.0.1","Port":8500,"RealDeviceConnectionApproved":true,"password":"DO_NOT_INCLUDE"}
            """);
        File.WriteAllText(Path.Combine(State, ".env"), "DO_NOT_INCLUDE");
        File.WriteAllText(Path.Combine(State, "plc-settings.json"), """
            {"Mode":"MxComponent","LogicalStationNumber":1,"RejectDevice":"M420","RealDeviceWriteApproved":true,"credential":"DO_NOT_INCLUDE"}
            """);
        var snapshot = DiagnosticsOffline.Read(State, _root);
        var summary = snapshot.Summary(_now, snapshot.Notes);
        Assert.Contains("Camera.Host: 127.0.0.1", summary);
        Assert.Contains("PLC.RejectDevice: M420", summary);
        Assert.Contains("Camera.StartupApproved: unknown", summary);
        Assert.Contains("PLC.StartupApproved: unknown", summary);
        Assert.DoesNotContain("DO_NOT_INCLUDE", summary);
    }

    [Fact]
    public void Utf16_log_and_secret_in_summary_are_sanitized()
    {
        var path = Log("launcher.log", "");
        File.WriteAllText(path, "Password=abc\nDone", Encoding.Unicode);
        File.SetLastWriteTimeUtc(path, _now.UtcDateTime);
        var snapshot = new DiagnosticsSnapshot();
        snapshot.Values["StateDirectory"] = "C:\\secret-stuff";
        var export = Export(snapshot);
        using var zip = ZipFile.OpenRead(export.Path);
        using var reader = new StreamReader(zip.GetEntry("logs/test/launcher.log")!.Open());
        Assert.Equal("Password=***\nDone", reader.ReadToEnd());
        using var summary = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        Assert.DoesNotContain("secret-stuff", summary.ReadToEnd());
    }
}
