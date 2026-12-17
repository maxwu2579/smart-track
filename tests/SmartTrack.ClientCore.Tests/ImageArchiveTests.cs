using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

public sealed class ImageArchiveTests : IDisposable
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks;
        public DateTimeOffset Now { get; set; } = now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public void Advance(TimeSpan by)
        {
            _ticks += (long)by.TotalMilliseconds;
            Now += by;
        }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "st-archive-tests", Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Folder => Path.Combine(_root, "archive");

    private ImageArchive Archive(ImageArchiveScope scope = ImageArchiveScope.All, int? days = 7, int? gb = 50, bool enabled = true) =>
        new(new LoadedImageArchiveSettings(new ImageArchiveSettings(enabled, Folder, scope, days, gb), true, null), _clock);

    private static byte[] Bytes(int length = 100, byte value = 7) => Enumerable.Repeat(value, length).ToArray();

    private static string[] Files(string folder) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public void Picture_before_result_is_written_with_its_decision_and_found_by_event_id()
    {
        using var archive = Archive();
        var id = Guid.NewGuid();
        var at = _clock.Now;
        archive.OfferImage("usb_im_42.jpg", Bytes());
        archive.OfferResult(id, 42, "417017", at);
        archive.ProcessPending();
        Assert.Empty(Files(Folder)); // waits for the decision

        archive.OfferDecision(id, "PASS");
        archive.ProcessPending();
        var file = Assert.Single(Files(Folder));
        Assert.Contains("_PASS_417017_" + id.ToString("N") + ".jpg", Path.GetFileName(file));
        Assert.Equal(at.ToLocalTime().ToString("yyyy-MM-dd"), Path.GetFileName(Path.GetDirectoryName(file)));

        var found = archive.Find(id, at);
        Assert.True(found.Found);
        Assert.Equal(file, found.Path);
    }

    [Fact]
    public void Result_before_picture_pairs_by_number_only()
    {
        using var archive = Archive();
        var id = Guid.NewGuid();
        archive.OfferResult(id, 5, "A", _clock.Now);
        archive.OfferImage("usb_im_6.jpg", Bytes());
        archive.OfferDecision(id, "NO_READ");
        archive.ProcessPending();
        Assert.Empty(Files(Folder));

        archive.OfferImage("usb_im_5.png", Bytes());
        archive.ProcessPending();
        Assert.EndsWith("_NO_READ_A_" + id.ToString("N") + ".png", Assert.Single(Files(Folder)));
    }

    [Fact]
    public void A_pair_without_decision_is_written_as_undecided_after_the_wait()
    {
        using var archive = Archive();
        var id = Guid.NewGuid();
        archive.OfferResult(id, 1, "B", _clock.Now);
        archive.OfferImage("im_1.jpg", Bytes());
        archive.ProcessPending();
        Assert.Empty(Files(Folder));
        Assert.False(archive.Find(id, _clock.Now).Found);
        Assert.Contains("being saved", archive.Find(id, _clock.Now).Message);

        _clock.Advance(ImageArchive.DecisionWait);
        archive.ProcessPending();
        Assert.Contains("_UNDECIDED_B_", Assert.Single(Files(Folder)));
    }

    [Fact]
    public void Rejects_only_keeps_no_pass_and_says_why()
    {
        using var archive = Archive(ImageArchiveScope.RejectsOnly);
        var pass = Guid.NewGuid();
        var red = Guid.NewGuid();
        archive.OfferResult(pass, 1, "P", _clock.Now);
        archive.OfferImage("im_1.jpg", Bytes());
        archive.OfferDecision(pass, "PASS");
        archive.OfferResult(red, 2, "R", _clock.Now);
        archive.OfferImage("im_2.jpg", Bytes());
        archive.OfferDecision(red, "RED");
        archive.ProcessPending();

        Assert.Contains("_RED_R_", Assert.Single(Files(Folder)));
        Assert.Contains("RED and NO_READ", archive.Find(pass, _clock.Now, "PASS").Message);
    }

    [Fact]
    public void A_result_without_image_number_and_a_disabled_archive_keep_nothing()
    {
        using (var archive = Archive())
        {
            var id = Guid.NewGuid();
            archive.OfferResult(id, null, "X", _clock.Now);
            archive.OfferImage("im_3.jpg", Bytes());
            archive.OfferDecision(id, "PASS");
            archive.ProcessPending();
            Assert.Empty(Files(Folder));
            Assert.Contains("No picture", archive.Find(id, _clock.Now).Message);
        }

        using (var archive = Archive(enabled: false))
        {
            var id = Guid.NewGuid();
            archive.OfferResult(id, 3, "X", _clock.Now);
            archive.OfferImage("im_3.jpg", Bytes());
            archive.OfferDecision(id, "PASS");
            archive.ProcessPending();
            Assert.Empty(Files(Folder));
        }
    }

    [Fact]
    public void Unpaired_entries_expire_after_the_pair_window()
    {
        using var archive = Archive();
        var id = Guid.NewGuid();
        archive.OfferImage("im_9.jpg", Bytes());
        _clock.Advance(ImageArchive.PairWindow);
        archive.ProcessPending();
        archive.OfferResult(id, 9, "late", _clock.Now);
        archive.OfferDecision(id, "PASS");
        archive.ProcessPending();
        Assert.Empty(Files(Folder));
    }

    [Fact]
    public void Barcode_and_status_parts_are_safe_file_name_parts()
    {
        Assert.Equal("AB-12", ImageArchive.BarcodePart("A/B\\-1:2*"));
        Assert.Equal("EMPTY", ImageArchive.BarcodePart(""));
        Assert.Equal(40, ImageArchive.BarcodePart(new string('9', 99)).Length);
        Assert.Equal("NO_READ", ImageArchive.StatusPart("NO_READ"));
        Assert.Equal("UNDECIDED", ImageArchive.StatusPart("../x"));
    }

    private string Day(DateOnly date) => Path.Combine(Folder, date.ToString("yyyy-MM-dd"));

    private static string OwnName(int second, Guid? id = null) => $"1000{second:00}-000_PASS_X_{(id ?? Guid.NewGuid()):N}.jpg";

    [Fact]
    public void Cleanup_removes_old_days_and_only_the_archives_own_files()
    {
        using var archive = Archive(days: 3, gb: null);
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
        Directory.CreateDirectory(Day(today.AddDays(-4)));
        Directory.CreateDirectory(Day(today.AddDays(-3)));
        var oldOwn = Path.Combine(Day(today.AddDays(-4)), OwnName(1));
        var oldOther = Path.Combine(Day(today.AddDays(-4)), "notes.txt");
        var kept = Path.Combine(Day(today.AddDays(-3)), OwnName(2));
        var stray = Path.Combine(Folder, OwnName(3)); // not inside a date folder: never touched
        foreach (var file in new[] { oldOwn, oldOther, kept, stray })
        {
            File.WriteAllBytes(file, Bytes());
        }

        Assert.Equal(1, archive.Cleanup());
        Assert.False(File.Exists(oldOwn));
        Assert.True(File.Exists(oldOther));
        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(stray));
    }

    [Fact]
    public void Cleanup_keeps_the_size_under_the_limit_removing_the_oldest_first_and_empty_days()
    {
        using var archive = Archive(days: null, gb: 1);
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
        const int half = 600 * 1024 * 1024; // two of these exceed 1 GB
        var older = Path.Combine(Day(today.AddDays(-1)), OwnName(1));
        var newer = Path.Combine(Day(today), OwnName(2));
        foreach (var file in new[] { older, newer })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var stream = File.Create(file);
            stream.SetLength(half); // sparse-sized: the length is what counts
        }

        Assert.Equal(1, archive.Cleanup());
        Assert.False(File.Exists(older));
        Assert.False(Directory.Exists(Day(today.AddDays(-1))));
        Assert.True(File.Exists(newer));
        var usage = archive.Usage();
        Assert.Equal(1, usage.Files);
        Assert.Equal(today, usage.Oldest);
    }

    [Fact]
    public void Find_explains_a_picture_removed_by_age()
    {
        using var archive = Archive(days: 7);
        Directory.CreateDirectory(Folder);
        var message = archive.Find(Guid.NewGuid(), _clock.Now.AddDays(-10)).Message;
        Assert.Contains("older than 7 day", message);
    }

    [Fact]
    public void Settings_are_validated_saved_and_loaded()
    {
        var store = new ImageArchiveSettingsStore(_root);
        var loaded = store.Load();
        Assert.False(loaded.Saved);
        Assert.Equal(ImageArchiveSettings.DefaultRetentionDays, loaded.Settings.RetentionDays);

        Assert.NotNull(store.Save(new ImageArchiveSettings(true, "relative\\folder", ImageArchiveScope.All, 7, 50)));
        Assert.NotNull(store.Save(new ImageArchiveSettings(true, @"D:\", ImageArchiveScope.All, 7, 50)));
        Assert.NotNull(store.Save(new ImageArchiveSettings(true, Folder, ImageArchiveScope.All, 0, 50)));
        Assert.NotNull(store.Save(new ImageArchiveSettings(true, @"\\server\share\x", ImageArchiveScope.All, 7, 50)));

        var settings = new ImageArchiveSettings(false, Folder, ImageArchiveScope.RejectsOnly, 45, null);
        Assert.Null(store.Save(settings));
        var again = store.Load();
        Assert.True(again.Saved);
        Assert.Equal(settings, again.Settings);

        File.WriteAllText(store.FilePath, "{ broken");
        var broken = store.Load();
        Assert.False(broken.Saved);
        Assert.NotNull(broken.Problem);
    }
}
