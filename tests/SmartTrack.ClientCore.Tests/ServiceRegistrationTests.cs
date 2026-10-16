using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Tests;

public class ServiceRegistrationTests
{
    private static ServiceProvider Build(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build();
        return new ServiceCollection()
            .AddLogging()
            .AddSmartTrackClientCore(configuration)
            .BuildServiceProvider();
    }

    [Fact]
    public void Options_are_bound_from_the_SmartTrack_section()
    {
        using var provider = Build(
            ("SmartTrack:Environment", "Test"),
            ("SmartTrack:ApiBaseUrl", "http://backend.example.invalid/base"),
            ("SmartTrack:HttpTimeoutSeconds", "25"));

        var options = provider.GetRequiredService<IOptions<ClientOptions>>().Value;

        Assert.Equal("Test", options.Environment);
        Assert.Equal("http://backend.example.invalid/base", options.ApiBaseUrl);
        Assert.Equal(25, options.HttpTimeoutSeconds);
        Assert.NotNull(provider.GetRequiredService<BackendHealthClient>());
    }

    [Fact]
    public void The_history_export_client_has_its_own_configured_timeout()
    {
        using var provider = Build(
            ("SmartTrack:Environment", "Test"),
            ("SmartTrack:ApiBaseUrl", "http://127.0.0.1:8000"),
            ("SmartTrack:HistoryExportTimeoutSeconds", "240"));

        Assert.Equal(TimeSpan.FromSeconds(240), provider.GetRequiredService<HistoryExportClient>().Timeout);
        Assert.Equal(10, provider.GetRequiredService<IOptions<ClientOptions>>().Value.HttpTimeoutSeconds);
    }

    [Fact]
    public void The_default_history_export_timeout_allows_the_measured_100_000_row_export()
    {
        using var provider = Build(("SmartTrack:Environment", "Test"), ("SmartTrack:ApiBaseUrl", "http://127.0.0.1:8000"));

        Assert.True(provider.GetRequiredService<HistoryExportClient>().Timeout >= TimeSpan.FromSeconds(180));
    }

    [Fact]
    public void Invalid_configuration_fails_when_options_are_resolved()
    {
        using var provider = Build(("SmartTrack:Environment", "Development"));

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ClientOptions>>().Value);

        Assert.Contains(ex.Failures, failure => failure.Contains("ApiBaseUrl"));
    }

    [Fact]
    public void Unknown_setting_is_rejected()
    {
        using var provider = Build(
            ("SmartTrack:Environment", "Development"),
            ("SmartTrack:ApiBaseUrl", "http://localhost:8000"),
            ("SmartTrack:DatabaseConnectionString", "synthetic"));

        Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IOptions<ClientOptions>>().Value);
    }
}
