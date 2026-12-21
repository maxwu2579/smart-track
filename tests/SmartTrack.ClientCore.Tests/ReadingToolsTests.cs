using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

public sealed class ReadingToolsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "st-tools-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static ReadingToolSet Set(params ReadingTool[] tools) => new(640, 480, tools);

    private static ReadingTool Carton => new("Carton", ReadingToolKind.Code, 20, 20, 470, 150, CodeType: "code128",
        Pattern: "####################", Barcode: true);

    private static ReadingTool Batch => new("Batch", ReadingToolKind.Text, 20, 220, 260, 70, Chars: "digits", Pattern: "#######");

    [Fact]
    public void Tools_are_checked_as_the_reader_checks_them()
    {
        Assert.Null(Set(Carton, Batch).Problem());
        Assert.Contains("picture", new ReadingToolSet(0, 0, [Carton]).Problem());
        Assert.Contains("1 to 8", Set().Problem());
        Assert.Contains("1 to 8", Set([.. Enumerable.Range(0, 9).Select(i => Batch with { Name = $"T{i}", Barcode = i == 0 })]).Problem());
        Assert.Contains("Tool name", Set(Carton with { Name = "Check" }).Problem());
        Assert.Contains("Tool name", Set(Carton with { Name = "1st" }).Problem());
        Assert.Contains("inside the picture", Set(Carton with { X = 600 }).Problem());
        Assert.Contains("inside the picture", Set(Carton with { Width = 4 }).Problem());
        Assert.Contains("Custom", Set(Carton, Batch with { Chars = "custom" }).Problem());
        Assert.Contains("pattern", Set(Carton, Batch with { Pattern = "a;b" }).Problem());
        Assert.Contains("own name", Set(Carton, Batch with { Name = "carton" }).Problem());
        Assert.Contains("barcode", Set(Carton with { Barcode = false }, Batch).Problem());
        Assert.Contains("barcode", Set(Carton, Batch with { Barcode = true }).Problem());
    }

    [Fact]
    public void Saving_writes_the_readers_file_and_keeps_the_version_in_force_until_then()
    {
        var store = new ReadingToolsStore(_folder);
        Assert.Null(store.Load());
        Assert.Null(store.Save(Set(Carton, Batch), null, new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero)));
        Assert.Equal(0, store.HistoryCount);
        var json = File.ReadAllText(store.FilePath);
        Assert.Contains("\"version\": 1", json);
        Assert.Contains("\"code_type\": \"code128\"", json);
        Assert.Contains("\"dot_print\": false", json);

        var loaded = store.Load()!;
        Assert.Equal((640, 480), (loaded.Width, loaded.Height));
        Assert.Equal([Carton, Batch], loaded.Tools);

        Assert.Null(store.Save(Set(Carton, Batch with { Pattern = "THA#######" }), null, new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero)));
        Assert.Equal(1, store.HistoryCount);
        var kept = Directory.GetFiles(store.HistoryDirectory).Single();
        Assert.EndsWith("reading-tools-until-20261221-093000Z.json", kept);
        Assert.Equal("#######", ReadingToolsStore.Parse(File.ReadAllText(kept))!.Tools[1].Pattern);
        Assert.Equal("THA#######", store.Load()!.Tools[1].Pattern);
    }

    [Fact]
    public void Bad_tools_are_not_saved_and_a_bad_file_reads_as_none()
    {
        var store = new ReadingToolsStore(_folder);
        Assert.Contains("barcode", store.Save(Set(Batch), null, DateTimeOffset.UtcNow));
        Assert.False(File.Exists(store.FilePath));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(store.FilePath, "not json");
        Assert.Null(store.Load());
        File.WriteAllText(store.FilePath, ReadingToolsStore.Serialize(Set(Carton with { X = 9999 })));
        Assert.Null(store.Load());
    }

    [Fact]
    public void Changes_name_each_tool_and_what_changed()
    {
        Assert.Equal(["First reading tools: Carton (code), Batch (text)."], Set(Carton, Batch).ChangesFrom(null));
        var changes = Set(Carton with { X = 30 }, new ReadingTool("Date", ReadingToolKind.Text, 320, 220, 300, 70, Required: false))
            .ChangesFrom(Set(Carton, Batch));
        Assert.Equal(
            ["Removed Batch.", "Carton: box 20,20 470x150 → 30,20 470x150.", "Added Date (text)."],
            changes);
        Assert.Equal(["Batch: pattern ####### → (none); required yes → no."],
            Set(Carton, Batch with { Pattern = "", Required = false }).ChangesFrom(Set(Carton, Batch)));
        Assert.Empty(Set(Carton, Batch).ChangesFrom(Set(Carton, Batch)));
    }

    [Fact]
    public void A_try_answer_is_read_and_a_bad_answer_says_so()
    {
        var trial = ReadingToolsTrial.Parse("loading...\n{\"ok\": true, \"check\": \"FAIL: Batch format\", \"milliseconds\": 812.4, "
            + "\"picture\": {\"width\": 640, \"height\": 480}, \"tools\": ["
            + "{\"name\": \"Carton\", \"value\": \"11332211139066892629\", \"passed\": true, \"problem\": \"\", \"grade\": 4, \"info\": \"len 20\", \"barcode\": true},"
            + "{\"name\": \"Batch\", \"value\": \"\", \"passed\": false, \"problem\": \"format\", \"grade\": null, \"info\": \"\", \"barcode\": false}]}\n");
        Assert.True(trial.Ok);
        Assert.Equal("FAIL: Batch format", trial.Check);
        Assert.Equal(new ReadingToolTrial("Carton", "11332211139066892629", true, "", 4, "len 20", true), trial.Tools[0]);
        Assert.Equal(new ReadingToolTrial("Batch", "", false, "format", null, "", false), trial.Tools[1]);

        Assert.Equal("the picture cannot be read", ReadingToolsTrial.Parse("{\"ok\": false, \"error\": \"the picture cannot be read\"}").Error);
        Assert.False(ReadingToolsTrial.Parse("").Ok);
        Assert.False(ReadingToolsTrial.Parse("Traceback (most recent call last)").Ok);
    }

    [Fact]
    public void A_try_uses_the_readers_decoder_settings()
    {
        var settings = VisionReaderSettings.Off with { Read = VisionReadMode.Tools, Decoder = "aggressive", TimeoutMilliseconds = 300, MinGrade = 2 };
        Assert.Equal(["try", "p.png", "--tools", "t.json", "--decoder", "aggressive", "--timeout-ms", "300", "--min-grade", "2"],
            ReadingToolsTrial.TryArguments("p.png", "t.json", settings));
        Assert.Equal(["try", "p.png", "--tools", "t.json"], ReadingToolsTrial.TryArguments("p.png", "t.json", VisionReaderSettings.Off));
    }

    [Fact]
    public void The_check_field_names_the_tools_that_failed_and_why()
    {
        var failed = ReadingToolCheck.Failed("FAIL: Batch not read, Carton format, Date grade 1");
        Assert.Equal("not read", failed["batch"]);
        Assert.Equal("format", failed["Carton"]);
        Assert.Equal("grade 1", failed["Date"]);
        Assert.Empty(ReadingToolCheck.Failed("OK"));
        Assert.Empty(ReadingToolCheck.Failed(null));
    }

    [Fact]
    public void The_reader_reads_with_the_saved_tools_and_only_the_options_that_apply()
    {
        var settings = new VisionReaderSettings(true, 0, "", 40, Read: VisionReadMode.Tools, Decoder: "aggressive", MinGrade: 2,
            RejectOnCheckFail: true);
        Assert.Null(settings.Problem());
        Assert.False(settings.NeedsLayout);
        var camera = new CameraOptions { Mode = CameraOptions.SickTcpMode, Host = "127.0.0.1", Port = 2111 };
        var machine = new MachineOptions { Source = MachineOptions.MxComponent, BottleCounter = "D200" };

        Assert.Null(VisionReaderHost.Arguments(settings, camera, machine, false, out var problem));
        Assert.Contains("no reading tools", problem);

        var arguments = VisionReaderHost.Arguments(settings, camera, machine, false, out problem, @"C:\state\reading-tools.json");
        Assert.Null(problem);
        Assert.Equal(
            ["serve", "--webcam", "0", "--read", "tools", "--tools", @"C:\state\reading-tools.json", "--decoder", "aggressive",
             "--min-grade", "2", "--on-fail", "reject", "--host", "127.0.0.1", "--port", "2111", "--trigger", "command", "--latency-ms", "40"],
            arguments);
        Assert.Equal("reading tools (reject)", VisionReaderHost.ReadText(settings));

        Assert.Contains("each tool says", (settings with { DnMask = "S###" }).Problem());
        Assert.Contains("each tool says", (settings with { TextFields = "Lot=#" }).Problem());
        Assert.Contains("each tool says", (settings with { ExpectCodes = 2 }).Problem());
    }
}
