using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

public sealed class ImageNumberMatcherTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ticks;
        public void Advance(int milliseconds) => _ticks += milliseconds;
    }

    private static PreviewImage Image(int number, byte value = 1, int length = 1) =>
        new(Enumerable.Repeat(value, length).ToArray(), $"nova_im_{number}.png", DateTimeOffset.Now);

    private static CameraField[] Fields(string value, string name = "Img") => [new(4, name, value)];

    [Fact]
    public void Image_before_result_is_consumed_and_duplicate_uses_latest()
    {
        using var matcher = new ImageNumberMatcher("Img", 3000);
        matcher.Image(Image(7, 1));
        matcher.Image(Image(7, 2));
        var result = matcher.Result(Fields("7"), "SYN-1", DateTimeOffset.Now);
        Assert.Equal((byte)2, result.Image!.Bytes[0]);
        Assert.Equal((0, 0L), matcher.BufferSize);
    }

    [Fact]
    public void Result_first_matches_only_its_number_and_a_late_image_of_the_shown_result_is_shown()
    {
        var clock = new Clock();
        using var matcher = new ImageNumberMatcher("Img", 3000, clock);
        matcher.Result(Fields("5"), "SYN", DateTimeOffset.Now);
        Assert.Null(matcher.Image(Image(6)).Image);
        Assert.NotNull(matcher.Image(Image(5)).Image);
        matcher.Result(Fields("8"), "SYN", DateTimeOffset.Now);
        clock.Advance(3000);
        Assert.Equal("Image #8 not received", matcher.Poll().Status);
        Assert.Null(matcher.Image(Image(9)).Image);
        var late = matcher.Image(Image(8));
        Assert.NotNull(late.Image);
        Assert.EndsWith("arrived late", late.Status);
    }

    [Fact]
    public void A_late_image_of_an_earlier_result_is_never_shown_for_the_current_one()
    {
        var clock = new Clock();
        using var matcher = new ImageNumberMatcher("Img", 3000, clock);
        matcher.Result(Fields("1"), "first", DateTimeOffset.Now);
        clock.Advance(3000);
        matcher.Poll();
        matcher.Result(Fields("2"), "second", DateTimeOffset.Now);
        clock.Advance(3000);
        Assert.Equal("Image #2 not received", matcher.Poll().Status);
        Assert.Null(matcher.Image(Image(1)).Image);
    }

    [Fact]
    public void New_result_cancels_old_wait_and_dispose_discards_all_state()
    {
        var clock = new Clock();
        var matcher = new ImageNumberMatcher("Img", 3000, clock);
        matcher.Result(Fields("1"), "old", DateTimeOffset.Now);
        clock.Advance(2000);
        matcher.Result(Fields("2"), "new", DateTimeOffset.Now);
        clock.Advance(1001);
        Assert.Contains("Waiting for image #2", matcher.Image(Image(1)).Status);
        matcher.Dispose();
        var closed = matcher.Current;
        Assert.Same(closed, matcher.Image(Image(2)));
        Assert.Same(closed, matcher.Result(Fields("2"), "new", DateTimeOffset.Now));
        Assert.Equal((0, 0L), matcher.BufferSize);
    }

    [Fact]
    public void Expiration_and_count_limits_drop_oldest()
    {
        var clock = new Clock();
        using var matcher = new ImageNumberMatcher("Img", 3000, clock);
        for (var n = 0; n <= 30; n++)
        {
            matcher.Image(Image(n));
        }

        Assert.Equal(30, matcher.BufferSize.Count);
        Assert.Null(matcher.Result(Fields("0"), "SYN", DateTimeOffset.Now).Image);
        clock.Advance(30000);
        matcher.Poll();
        Assert.Equal((0, 0L), matcher.BufferSize);
    }

    [Fact]
    public void Byte_limit_drops_oldest_even_below_count_limit()
    {
        using var matcher = new ImageNumberMatcher("Img", 3000);
        for (var n = 0; n < 4; n++)
        {
            matcher.Image(Image(n, 1, (int)FolderImageSource.MaxBytes));
        }

        Assert.Equal((3, ImageNumberMatcher.MaxBufferBytes), matcher.BufferSize);
        Assert.Null(matcher.Result(Fields("0"), "SYN", DateTimeOffset.Now).Image);
    }

    [Theory]
    [InlineData("nova_im_1053.jpg", 1053)]
    [InlineData("a_007.png", 7)]
    [InlineData("a_0.BMP", 0)]
    [InlineData("a_2147483647.png", int.MaxValue)]
    [InlineData("a_2147483648.png", null)]
    [InlineData("abc.png", null)]
    public void File_number_is_trailing_ascii_decimal(string path, int? expected) =>
        Assert.Equal(expected, ImageNumberMatcher.FileNumber(path));

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1.0")]
    [InlineData("2147483648")]
    public void Invalid_result_numbers_are_not_used(string value)
    {
        using var matcher = new ImageNumberMatcher("Img", 3000);
        Assert.Equal("No image number in this result", matcher.Result(Fields(value), "SYN", DateTimeOffset.Now).Status);
        Assert.Null(matcher.Result(Fields("7", "img"), "SYN", DateTimeOffset.Now).Number);
        Assert.Null(matcher.Result([], "SYN", DateTimeOffset.Now).Number);
    }

    [Theory]
    [InlineData("latest", "Img", 3000)]
    [InlineData("ImageNumber", "1bad", 3000)]
    [InlineData("ImageNumber", "Img", 499)]
    [InlineData("ImageNumber", "Img", 10001)]
    public void Invalid_preview_configuration_is_refused(string match, string field, int timeout)
    {
        var options = new CameraOptions
        {
            ImagePreview = new ImagePreviewOptions { Match = match, NumberField = field, MatchTimeoutMilliseconds = timeout },
        };
        Assert.True(new CameraOptionsValidator().Validate(Options.DefaultName, options).Failed);
    }
}
