using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Machine;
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
        // The Machine page (the labeller's HMI, read only): simulated values unless "Machine": { "Source": "MxComponent" }.
        services.AddOptions<MachineOptions>().Bind(configuration.GetSection(MachineOptions.SectionName));
        // Settings > Machine connection saves machine-settings.json in the state folder; it wins over the startup values.
        services.AddSingleton(provider => new MachineSettingsStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new MachineProfileStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new MachinePageChoiceStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        // Smart Track's own recipes, for a machine without its HMI (machine-recipes\<profile>.json).
        services.AddSingleton(provider => new MachineRecipeStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        // The image archive (Settings › Image archive, image-archive.json): a copy of each camera picture kept with its
        // scan, cleaned by age and size. Display only: it never affects a scan, a decision or a Reject.
        services.AddSingleton(provider => new ImageArchiveSettingsStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new ImageArchive(provider.GetRequiredService<ImageArchiveSettingsStore>(),
            provider.GetRequiredService<TimeProvider>(), provider.GetService<Microsoft.Extensions.Logging.ILogger<ImageArchive>>()));
        // The HMI-like password levels of the Machine page (passwords hashed in machine-passwords.json).
        services.AddSingleton(provider => new MachinePasswordStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new MachineAccess(provider.GetRequiredService<MachinePasswordStore>(), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<MachineSettingsStore>().Load(provider.GetRequiredService<IOptions<MachineOptions>>().Value);
            var time = provider.GetRequiredService<TimeProvider>();
            var profile = provider.GetRequiredService<MachineProfileStore>().Find(options.ProfileId);
            var directory = provider.GetRequiredService<StateDirectoryLock>().Directory;
            return new MachineMonitor(MachineMonitor.CreateReader(options, time), time, options, profile, new MachineMemory(directory));
        });
        // The alarm history (machine-alarm-history.json), fed by every reading and, while the page is not shown, by its own.
        services.AddSingleton(provider => new MachineAlarmHistory(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new MachineAlarmWatch(provider.GetRequiredService<MachineMonitor>(),
            provider.GetRequiredService<MachineAlarmHistory>(), provider.GetRequiredService<TimeProvider>()));
        // The machine lock (licence code from the supplier; machine-lock.json), checked against the PLC clock while Smart Track runs.
        services.AddSingleton(provider => new MachineLockStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new MachineLockWatch(provider.GetRequiredService<MachineMonitor>(),
            provider.GetRequiredService<MachineLockStore>(), provider.GetRequiredService<TimeProvider>(), MachineLock.ThisMachineId()));
        // PLC field settings saved from System & PLC for this installation (driver mode, logical station, M device;
        // ON-only fixed), in the client state folder. Applied once at start-up, before validation; explicit startup
        // values win, and a saved MX Component mode applies only with the separate startup write approval.
        var plcSection = configuration.GetSection(PlcOptions.SectionName);
        services.TryAddSingleton(new PlcStartupKeys(
            plcSection[nameof(PlcOptions.Mode)] is not null,
            plcSection[nameof(PlcOptions.LogicalStationNumber)] is not null,
            plcSection[nameof(PlcOptions.RejectDevice)] is not null,
            plcSection[nameof(PlcOptions.RejectSignalBehaviour)] is not null,
            plcSection[nameof(PlcOptions.FieldInterfaceConfirmed)] is not null,
            plcSection[nameof(PlcOptions.RejectTimeWindowMilliseconds)] is not null));
        services.TryAddSingleton(provider =>
        {
            var directory = provider.GetRequiredService<IOptions<ClientOptions>>().Value.StateDirectory;
            var folder = directory.Length > 0 ? directory : ProfileSaveGuard.DefaultDirectory;
            return new PlcFieldConfiguration(
                provider.GetRequiredService<PlcStartupKeys>(), new PlcSettingsStore(folder), new PlcEngineeringStore(folder));
        });
        services.AddSingleton<IPostConfigureOptions<PlcOptions>, PlcFieldSettingsPostConfigure>();

        // Same-machine production: the station credential (DPAPI, read once) is added to every business
        // request. The health check is not a business request and carries no credential.
        services.AddSingleton<StationCredential>();
        services.AddTransient<StationCredentialHandler>();
        services.AddHttpClient<BackendHealthClient>(Configure);
        services.AddHttpClient<BackendStartupWait>(Configure);
        services.AddHttpClient<FakeScanApiClient>(Configure)
            .AddHttpMessageHandler<StationCredentialHandler>()
            .RedactLoggedHeaders(_ => true);
        services.AddHttpClient<AdminApiClient>(Configure)
            .AddHttpMessageHandler<StationCredentialHandler>()
            .RedactLoggedHeaders(_ => true);
        // Clearing production data waits for a database backup: a long client timeout; every other SAP request has
        // its own short timeout (SapApiClient.RequestTimeout).
        services.AddHttpClient<SapApiClient>((provider, httpClient) =>
        {
            Configure(provider, httpClient);
            httpClient.Timeout = TimeSpan.FromMinutes(10);
        }).AddHttpMessageHandler<StationCredentialHandler>()
          .RedactLoggedHeaders(_ => true);
        // A named client: AuditReporter itself is one singleton (its send loop), not a transient typed client.
        services.AddHttpClient(nameof(AuditReporter), Configure)
            .AddHttpMessageHandler<StationCredentialHandler>()
            .RedactLoggedHeaders(_ => true);
        services.AddSingleton(provider => new AuditReporter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(AuditReporter)),
            provider.GetRequiredService<IOptions<ClientOptions>>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditReporter>>()));
        // Phase 1.1G-M3-3B: the History Excel export has its own, longer, bounded timeout.
        services.AddHttpClient<HistoryExportClient>((provider, httpClient) =>
        {
            Configure(provider, httpClient);
            httpClient.Timeout = TimeSpan.FromSeconds(
                provider.GetRequiredService<IOptions<ClientOptions>>().Value.HistoryExportTimeoutSeconds);
        }).AddHttpMessageHandler<StationCredentialHandler>()
          .RedactLoggedHeaders(_ => true);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BackendLink>();
        services.AddSingleton<CameraLineLog>();
        services.AddSingleton<CameraConnectionTester>();
        services.AddSingleton<FakeCamera>();
        // One guard and one FakePLC for the whole process: the guard is what makes
        // a driver call happen at most once, so there must never be two of them.
        services.AddSingleton<DispatchAttemptGuard>();
        services.AddSingleton<FakePlc>();
        // Phase 2: the real Reject driver only with Plc:Mode=MxComponent AND the Owner's write approval;
        // otherwise the FakePLC. Either way one driver for the whole process.
        // MX Component: found in the COM registration (read-only) and created on one dedicated STA thread only when
        // a Reject or production start needs it and every write condition is met (PlcOptions.WriteBlockReason).
        services.TryAddSingleton<IComRegistrationSource, WindowsComRegistrationSource>();
        services.TryAddSingleton<IMxComponentSessionFactory, ComMxComponentSessionFactory>();
        // After an uncertain real write, no further Reject is written until an operator resumes. Kept in the
        // state folder so a restart stays blocked.
        services.TryAddSingleton(provider => RejectInterlock.InStateFolder(
            provider.GetRequiredService<StateDirectoryLock>(), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new MxComponentRejectDriver(
            provider.GetRequiredService<IOptions<PlcOptions>>(),
            provider.GetRequiredService<IMxComponentSessionFactory>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MxComponentRejectDriver>>(),
            provider.GetRequiredService<RejectInterlock>()));
        // MX Component selected: always the real driver, which writes only when every write condition is met and
        // otherwise reports DISPATCH_FAILED. The FakePLC only when Fake is selected: never a simulated success for MX.
        services.AddSingleton<IRejectDriver>(provider =>
            provider.GetRequiredService<IOptions<PlcOptions>>().Value.UsesRealPlc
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
        // Settings › PLC › Test: one SetDevice(M bit, 1) through the same MX Component driver (device gate, STA session,
        // interlock) as production, only while production is fully stopped. Logged in the state folder.
        services.AddSingleton(provider => new PlcManualTest(
            provider.GetRequiredService<IOptions<PlcOptions>>(),
            provider.GetRequiredService<MxComponentRejectDriver>(),
            provider.GetRequiredService<IMxComponentSessionFactory>(),
            provider.GetRequiredService<ProductionConsole>(),
            provider.GetRequiredService<StateDirectoryLock>().Directory,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PlcManualTest>>()));
        // Camera settings saved from the window: mode, address and port only, in the
        // client's state folder. The startup configuration's explicit values win; the
        // real-device approval comes from the startup configuration alone.
        var cameraSection = configuration.GetSection(CameraOptions.SectionName);
        services.TryAddSingleton(new CameraStartupKeys(
            cameraSection[nameof(CameraOptions.Mode)] is not null,
            cameraSection[nameof(CameraOptions.Host)] is not null,
            cameraSection[nameof(CameraOptions.Port)] is not null));
        services.TryAddSingleton(provider => new CameraSettingsStore(provider.GetRequiredService<StateDirectoryLock>()));
        services.TryAddSingleton(provider => new CameraSourceConfiguration(
            provider.GetRequiredService<IOptions<CameraOptions>>(),
            provider.GetRequiredService<CameraStartupKeys>(),
            provider.GetRequiredService<CameraSettingsStore>()));
        // Phase 2: the real Camera for the Console. One per process; inactive unless configured and approved.
        services.AddSingleton(provider => new CameraFeed(
            provider.GetRequiredService<CameraSourceConfiguration>(),
            provider.GetRequiredService<ProductionConsole>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CameraFeed>>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SickCameraTcpAdapter>>(),
            provider.GetRequiredService<CameraLineLog>(),
            provider.GetRequiredService<AuditReporter>(),
            // Trigger mode: the bottle counter named in Settings › Machine link, read through its own MX Component control.
            () => provider.GetRequiredService<MachineMonitor>().Options,
            new MxBottleCounterSource(),
            // Trigger mode: one row of times per bottle, for measuring the line (no Barcode, no camera text).
            new BottleTimingLog(
                Path.Combine(provider.GetRequiredService<StateDirectoryLock>().Directory, "timing"),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<BottleTimingLog>>())));
        // The USB camera reader (vision) on this PC: started with Smart Track when switched on in Settings › Camera.
        services.AddSingleton(provider => new VisionReaderStore(provider.GetRequiredService<StateDirectoryLock>().Directory));
        services.AddSingleton(provider => new VisionReaderHost(
            VisionReaderHost.InstalledProgram,
            provider.GetRequiredService<VisionReaderStore>(),
            () =>
            {
                var camera = provider.GetRequiredService<CameraSourceConfiguration>().Resolve();
                camera.ImagePreview = provider.GetRequiredService<IOptions<CameraOptions>>().Value.ImagePreview;
                return camera;
            },
            () => provider.GetRequiredService<MachineMonitor>().Options,
            Path.Combine(provider.GetRequiredService<StateDirectoryLock>().Directory, "logs"),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<VisionReaderHost>>()));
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
