using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers ClientCore services. Called once from the client's composition root.</summary>
    public static IServiceCollection AddSmartTrackClientCore(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ClientOptions>()
            .Bind(
                configuration.GetSection(ClientOptions.SectionName),
                binder => binder.ErrorOnUnknownConfiguration = true);
        services.AddSingleton<IValidateOptions<ClientOptions>, ClientOptionsValidator>();

        services.AddHttpClient<BackendHealthClient>(Configure);
        services.AddHttpClient<FakeScanApiClient>(Configure);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BackendLink>();
        services.AddSingleton<FakeCamera>();
        // One guard and one FakePLC for the whole process: the guard is what makes
        // a driver call happen at most once, so there must never be two of them.
        services.AddSingleton<DispatchAttemptGuard>();
        services.AddSingleton<FakePlc>();
        services.AddSingleton<IRejectDriver>(provider => provider.GetRequiredService<FakePlc>());
        services.AddTransient<RejectDispatcher>();
        services.AddTransient<ScanProcessor>();
        services.AddTransient<RejectWarningsList>();

        return services;
    }

    private static void Configure(IServiceProvider provider, HttpClient httpClient)
    {
        var options = provider.GetRequiredService<IOptions<ClientOptions>>().Value;
        // The trailing slash keeps relative request paths under the configured base path.
        httpClient.BaseAddress = new Uri(options.ApiBaseUrl.TrimEnd('/') + "/");
        httpClient.Timeout = TimeSpan.FromSeconds(options.HttpTimeoutSeconds);
    }
}
