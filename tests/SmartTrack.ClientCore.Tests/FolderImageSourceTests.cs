using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

public sealed class FolderImageSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stv2-preview-" + Guid.NewGuid().ToString("N"));
    private string Folder => Path.Combine(_root, "images");
    public FolderImageSourceTests() => Directory.CreateDirectory(Folder);
    private FolderImageSource Source() => new(Folder, Path.Combine(_root, "app"), Path.Combine(_root, "state"));
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Numbered_mode_delivers_each_file_and_deletes_only_processed_images()
    {
        File.WriteAllBytes(Path.Combine(Folder, "nova_im_1.png"), [1]);
        File.WriteAllBytes(Path.Combine(Folder, "nova_im_2.png"), [2]);
        File.WriteAllBytes(Path.Combine(Folder, "without_number.jpg"), [3]);
        File.WriteAllText(Path.Combine(Folder, "keep.txt"), "keep");
        var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var source = new FolderImageSource(Folder, Path.Combine(_root, "app"), Path.Combine(_root, "state"), true))
        {
            source.ImageReceived += image => received.Enqueue(image.FileName);
            source.StatusChanged += status =>
            {
                if (status.Contains("without a valid number"))
                {
                    complete.TrySetResult();
                }
            };
            source.Start();
            await complete.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await source.DisposeAsync();
        }

        Assert.Equal(new[] { "nova_im_1.png", "nova_im_2.png" }, received.ToArray());
        Assert.Single(Directory.GetFiles(Folder));
        Assert.True(File.Exists(Path.Combine(Folder, "keep.txt")));
    }

    [Fact]
    public async Task Latest_only_deletes_processed_and_older_but_not_newer_or_other_extensions()
    {
        var old = Path.Combine(Folder, "old.JPG");
        var latest = Path.Combine(Folder, "latest.png");
        var ignored = Path.Combine(Folder, "keep.txt");
        var newer = Path.Combine(Folder, "newer.png");
        File.WriteAllBytes(old, [1]); File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-1));
        File.WriteAllBytes(latest, [2]); File.WriteAllText(ignored, "keep");
        await using (var source = Source())
        {
            var seen = new TaskCompletionSource<PreviewImage>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.ImageReceived += image =>
            {
                if (image.FileName != "latest.png") return;
                File.WriteAllBytes(newer, [3]);
                File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddMinutes(1));
                seen.TrySetResult(image);
            };
            source.Start();
            Assert.Equal(new byte[] { 2 }, (await seen.Task.WaitAsync(TimeSpan.FromSeconds(8))).Bytes);
            await source.DisposeAsync();
        }
        Assert.False(File.Exists(old)); Assert.False(File.Exists(latest));
        Assert.True(File.Exists(ignored)); Assert.True(File.Exists(newer));
    }

    [Fact]
    public async Task Locked_half_written_image_is_not_read_until_closed_and_stable()
    {
        var path = Path.Combine(Folder, "writing.png");
        var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await writer.WriteAsync(new byte[] { 1 }); await writer.FlushAsync();
        await using var source = Source();
        var seen = new TaskCompletionSource<PreviewImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ImageReceived += image => seen.TrySetResult(image);
        source.Start(); await Task.Delay(500);
        Assert.False(seen.Task.IsCompleted);
        await writer.WriteAsync(new byte[] { 2 }); await writer.DisposeAsync();
        Assert.Equal(new byte[] { 1, 2 }, (await seen.Task.WaitAsync(TimeSpan.FromSeconds(8))).Bytes);
    }

    private static byte[] Png() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 7, 7,
        0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    [Fact]
    public void Image_end_markers_are_recognised_and_truncated_files_are_not()
    {
        var png = Png();
        Assert.True(ImageFileCheck.LooksComplete("a.PNG", png));
        Assert.False(ImageFileCheck.LooksComplete("a.png", png[..^1]));
        Assert.False(ImageFileCheck.LooksComplete("a.jpg", png));

        byte[] jpeg = [0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9];
        Assert.True(ImageFileCheck.LooksComplete("a.jpeg", jpeg));
        Assert.False(ImageFileCheck.LooksComplete("a.jpg", jpeg[..^1]));

        var bmp = new byte[20];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M'; bmp[2] = 20;
        Assert.True(ImageFileCheck.LooksComplete("a.bmp", bmp));
        Assert.False(ImageFileCheck.LooksComplete("a.bmp", bmp[..^1]));
        Assert.False(ImageFileCheck.LooksComplete("a.bmp", [1, 2, 3]));
    }

    [Fact]
    public async Task Complete_image_is_delivered_without_the_stability_wait()
    {
        await using var source = new FolderImageSource(Folder, Path.Combine(_root, "app"), Path.Combine(_root, "state"), true);
        var seen = new TaskCompletionSource<PreviewImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ImageReceived += image => seen.TrySetResult(image);
        source.Start();
        await Task.Delay(300); // let the first, empty pass finish
        var clock = System.Diagnostics.Stopwatch.StartNew();
        File.WriteAllBytes(Path.Combine(Folder, "nova_im_5.png"), Png());
        var image = await seen.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal("nova_im_5.png", image.FileName);
        Assert.True(clock.Elapsed < FolderImageSource.StableDelay, $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Image_is_read_soon_after_the_writer_closes_it_without_a_further_write()
    {
        var path = Path.Combine(Folder, "nova_im_6.png");
        var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        await writer.WriteAsync(Png()); await writer.FlushAsync();
        await using var source = new FolderImageSource(Folder, Path.Combine(_root, "app"), Path.Combine(_root, "state"), true);
        var seen = new TaskCompletionSource<PreviewImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ImageReceived += image => seen.TrySetResult(image);
        source.Start(); await Task.Delay(400);
        Assert.False(seen.Task.IsCompleted);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await writer.DisposeAsync();
        await seen.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(500), $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Oversize_is_skipped_and_dispose_stops_delivery()
    {
        using (var file = File.Create(Path.Combine(Folder, "large.bmp"))) file.SetLength(FolderImageSource.MaxBytes + 1);
        var source = Source(); var count = 0;
        var status = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.StatusChanged += text => { if (text.Contains("20 MB")) status.TrySetResult(); };
        source.ImageReceived += _ => Interlocked.Increment(ref count);
        source.Start(); await status.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await source.DisposeAsync();
        File.WriteAllBytes(Path.Combine(Folder, "later.png"), [1]); await Task.Delay(300);
        Assert.Equal(0, count); Assert.True(File.Exists(Path.Combine(Folder, "large.bmp")));
    }

    [Fact]
    public void Protected_folders_and_state_ancestors_are_refused()
    {
        Assert.NotNull(FolderImageSource.FolderProblem(Path.GetPathRoot(Folder)!, "", ""));
        Assert.NotNull(FolderImageSource.FolderProblem(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "", ""));
        Assert.NotNull(FolderImageSource.FolderProblem(Folder, "", Path.Combine(Folder, "state")));
        Assert.NotNull(FolderImageSource.FolderProblem(Folder, Folder, ""));
        Assert.NotNull(FolderImageSource.FolderProblem("relative", "", ""));
        Assert.Null(FolderImageSource.FolderProblem(Folder, "", Path.Combine(_root, "state")));
    }
}
