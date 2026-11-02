using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Tests;

public class NovaLiveViewAddressTests
{
    [Fact]
    public void Explicit_url_wins_and_missing_host_disables()
    {
        Assert.Equal("http://127.0.0.1:8765/", NovaLiveViewAddress.Resolve("http://127.0.0.1:8765/", "192.0.2.1")!.AbsoluteUri);
        Assert.Null(NovaLiveViewAddress.Resolve("", ""));
        Assert.Equal("http://192.0.2.1/", NovaLiveViewAddress.Resolve("", "192.0.2.1")!.AbsoluteUri);
        Assert.Equal("http://[::1]/", NovaLiveViewAddress.Resolve("", "::1")!.AbsoluteUri);
    }
    [Theory]
    [InlineData("file:///C:/test.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://user:password@127.0.0.1/")]
    [InlineData("relative")]
    public void Invalid_urls_are_refused(string url) => Assert.Null(NovaLiveViewAddress.Resolve(url, ""));

    [Theory]
    [InlineData("http://127.0.0.1:8765/jobs", true)]
    [InlineData("https://127.0.0.1:8765/", true)]
    [InlineData("http://127.0.0.1:8766/", false)]
    [InlineData("https://example.com/", false)]
    [InlineData("http://127.0.0.1.evil.invalid:8765/", false)]
    [InlineData("file:///C:/test", false)]
    [InlineData("http://user@127.0.0.1:8765/", false)]
    public void Navigation_is_limited_to_one_host_and_port(string target, bool allowed) =>
        Assert.Equal(allowed, NovaLiveViewAddress.Allows(new Uri("http://127.0.0.1:8765/"), target));
}
