using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Tests;

public class ClientOptionsValidatorTests
{
    private static readonly ClientOptionsValidator Validator = new();

    private static ClientOptions Valid() => new()
    {
        Environment = "Development",
        ApiBaseUrl = "http://localhost:8000",
        HttpTimeoutSeconds = 10,
    };

    [Fact]
    public void Valid_development_options_pass()
    {
        Assert.True(Validator.Validate(null, Valid()).Succeeded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Staging")]
    public void Unknown_environment_is_rejected(string environment)
    {
        var options = Valid();
        options.Environment = environment;

        Assert.True(Validator.Validate(null, options).Failed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    [InlineData("ftp://api.example.invalid")]
    [InlineData("https://api.example.invalid/?debug=1")]
    [InlineData("https://api.example.invalid/#fragment")]
    public void Invalid_api_base_url_is_rejected(string apiBaseUrl)
    {
        var options = Valid();
        options.ApiBaseUrl = apiBaseUrl;

        Assert.True(Validator.Validate(null, options).Failed);
    }

    [Fact]
    public void Url_with_credentials_is_rejected_without_echoing_them()
    {
        var options = Valid();
        options.ApiBaseUrl = "https://synthetic-user:synthetic-pw@api.example.invalid";

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.DoesNotContain("synthetic-pw", result.FailureMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(301)]
    public void Timeout_outside_range_is_rejected(int seconds)
    {
        var options = Valid();
        options.HttpTimeoutSeconds = seconds;

        Assert.True(Validator.Validate(null, options).Failed);
    }

    [Fact]
    public void Production_requires_https()
    {
        var options = Valid();
        options.Environment = "Production";
        options.ApiBaseUrl = "http://api.example.invalid";
        Assert.True(Validator.Validate(null, options).Failed);

        options.ApiBaseUrl = "https://api.example.invalid";
        Assert.True(Validator.Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("http://127.0.0.1:18090", true)]
    [InlineData("http://[::1]:18090", true)]
    [InlineData("http://localhost:18090", false)]
    [InlineData("http://192.168.1.20:18090", false)]
    [InlineData("http://0.0.0.0:18090", false)]
    public void Production_allows_plain_http_to_a_literal_loopback_address_only(string url, bool allowed)
    {
        var options = Valid();
        options.Environment = "Production";
        options.ApiBaseUrl = url;

        Assert.Equal(allowed, Validator.Validate(null, options).Succeeded);
    }

    [Fact]
    public void The_station_credential_file_must_be_fully_qualified_and_excludes_the_fake_endpoints()
    {
        var options = Valid();
        options.StationCredentialFile = "station.credential";
        Assert.True(Validator.Validate(null, options).Failed);

        options.StationCredentialFile = @"C:\SmartTrack\client-state\station.credential";
        Assert.True(Validator.Validate(null, options).Succeeded);
        Assert.True(options.StationApiEnabled && options.BusinessApiEnabled);

        options.FakeScanEnabled = true;
        Assert.True(Validator.Validate(null, options).Failed);
    }

    [Fact]
    public void Without_a_station_credential_or_fake_endpoints_there_is_no_business_api()
    {
        var options = Valid();
        Assert.False(options.BusinessApiEnabled);
        options.FakeScanEnabled = true;
        Assert.True(options.BusinessApiEnabled && !options.StationApiEnabled);
    }

    [Fact]
    public void All_failures_are_reported_together()
    {
        var options = new ClientOptions { Environment = "", ApiBaseUrl = "", HttpTimeoutSeconds = 0 };

        var result = Validator.Validate(null, options);

        Assert.Equal(3, result.Failures?.Count());
    }
}
