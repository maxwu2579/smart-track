using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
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
        // Phase 2: the Camera source. FakeCamera unless explicitly configured and approved.
        services.AddOptions<CameraOptions>()
            .Bind(
                configuration.GetSection(CameraOptions.SectionName),
                binder => binder.ErrorOnUnknownConfiguration = true);
        services.AddSingleton<IValidateOptions<CameraOptions>, CameraOptionsValidator>();
        // Phase 2: the Reject device. FakePLC unless explicitly configured and approved.
        services.AddOptions<PlcOptions>()
            .Bind(
                configuration.GetSection(PlcOptions.SectionName),
                binder => binder.ErrorOnUnknownConfiguration = true);
        services.AddSingleton<IValidateOptions<PlcOptions>, PlcOptionsValidator>();

        services.AddHttpClient<BackendHealthClient>(Configure);
        services.AddHttpClient<FakeScanApiClient>(Configure);
        // Phase 1.1G-M3-3B: the History Excel export has its own, longer, bounded timeout.
        services.AddHttpClient<HistoryExportClient>((provider, httpClient) =>
        {
            Configure(provider, httpClient);
            httpClient.Timeout = TimeSpan.FromSeconds(
                provider.GetRequiredService<IOptions<ClientOptions>>().Value.HistoryExportTimeoutSeconds);
        });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BackendLink>();
        services.AddSingleton<FakeCamera>();
        // One guard and one FakePLC for the whole process: the guard is what makes
        // a driver call happen at most once, so there must never be two of them.
        services.AddSingleton<DispatchAttemptGuard>();
        services.AddSingleton<FakePlc>();
        // Phase 2: the real Reject driver only with Plc:Mode=MxComponent AND the Owner's write approval;
        // otherwise the FakePLC. Either way one driver for the whole process.
        // MX Component is looked up in the COM registration only (read-only); no session is created in this build.
        services.TryAddSingleton<IComRegistrationSource, WindowsComRegistrationSource>();
        services.TryAddSingleton<IMxComponentSessionFactory, ComMxComponentSessionFactory>();
        services.AddSingleton<MxComponentRejectDriver>();
        services.AddSingleton<IRejectDriver>(provider =>
            provider.GetRequiredService<IOptions<PlcOptions>>().Value is { UsesRealPlc: true, RealDeviceWriteApproved: true }
                ? provider.GetRequiredService<MxComponentRejectDriver>()
                : provider.GetRequiredService<FakePlc>());
        services.AddTransient<RejectDispatcher>();
        services.AddTransient<ScanProcessor>();
        services.AddTransient<RejectWarningsList>();
        // One production context for the whole window: its three areas share it.
        // Ownership of the client state folder: taken when first resolved, held
        // until the container is disposed, refused if another client holds it
        // (StateDirectoryUnavailableException). Nothing reads the folder before.
        services.TryAddSingleton(provider =>
        {
            var directory = provider.GetRequiredService<IOptions<ClientOptions>>().Value.StateDirectory;
            return StateDirectoryLock.Acquire(directory.Length > 0 ? directory : ProfileSaveGuard.DefaultDirectory);
        });
        // The durable record of profile saves that are not settled. One per process.
        services.TryAddSingleton(provider => new ProfileSaveGuard(
            provider.GetRequiredService<StateDirectoryLock>(), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ProductionConsole>();
        // Phase 2: the real Camera for the Console. One per process; inactive unless configured and approved.
        services.AddSingleton<CameraFeed>();
        services.AddSingleton<ConfigurationEditor>();
        // Phase 1.1G-M2 operator fixed fields of the selected Factory.
        services.AddSingleton<FixedFieldEditor>();
        // Phase 1.1G-M3-2: one History sequence per History tab (read only).
        services.AddTransient(provider =>
            new History.HistoryBrowser(provider.GetRequiredService<FakeScanApiClient>().GetHistoryAsync));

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
