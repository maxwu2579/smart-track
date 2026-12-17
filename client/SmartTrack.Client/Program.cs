using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Logging;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

internal static class Program
{
    private const string Title = "Smart Track V2";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--collect-diagnostics", StringComparer.Ordinal))
        {
            return CollectDiagnostics(args);
        }
        ApplicationConfiguration.Initialize();
        // The start screen comes first and stays until the main window is up; a start error closes it before its message.
        var splash = Splash.Show();

        IHost host;
        try
        {
            host = BuildHost(new ClientLaunch(TestBench: args.Contains("--test-bench", StringComparer.OrdinalIgnoreCase)));
            // Resolving the options runs binding and validation before any window opens.
            _ = host.Services.GetRequiredService<IOptions<ClientOptions>>().Value;
            _ = host.Services.GetRequiredService<IOptions<CameraOptions>>().Value;
            _ = host.Services.GetRequiredService<IOptions<PlcOptions>>().Value;
        }
        catch (Exception ex) when (ex is OptionsValidationException or InvalidOperationException or InvalidDataException)
        {
            var reason = ex is OptionsValidationException validation
                ? string.Join(Environment.NewLine, validation.Failures)
                : "The settings files could not be read or contain unknown or malformed values.";
            splash.Dismiss();
            MessageBox.Show(
                $"Smart Track V2 cannot start because its configuration is invalid.{Environment.NewLine}{Environment.NewLine}{reason}",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        // Same-machine production: the station credential is read once, before any window opens. A missing or
        // unreadable credential stops the start; the message never contains the credential.
        try
        {
            _ = host.Services.GetRequiredService<StationCredential>();
        }
        catch (StationCredentialUnavailableException ex)
        {
            host.Dispose();
            splash.Dismiss();
            MessageBox.Show(
                $"Smart Track V2 cannot start.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        // One client per state folder, before anything reads it or any window opens.
        // Held until the host is disposed at the end of this method, on this thread.
        try
        {
            _ = host.Services.GetRequiredService<StateDirectoryLock>();
        }
        catch (StateDirectoryUnavailableException ex)
        {
            host.Dispose();
            splash.Dismiss();
            MessageBox.Show(
                $"Smart Track V2 cannot start.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        // One client per computer may own the real PLC Reject output, whatever its state folder. Only when real PLC
        // writes are selected (the same condition that selects the MX Component driver); held until the end of Main.
        RealPlcOutputLock? plcOutput = null;
        if (host.Services.GetRequiredService<IOptions<PlcOptions>>().Value is { UsesRealPlc: true, RealDeviceWriteApproved: true })
        {
            try
            {
                plcOutput = RealPlcOutputLock.Acquire();
            }
            catch (RealPlcOutputUnavailableException ex)
            {
                host.Dispose();
                splash.Dismiss();
                MessageBox.Show(
                    $"Smart Track V2 cannot start.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                    Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 3;
            }
        }

        // Disposing the host disposes the file logger, which flushes queued entries,
        // and releases the ownership of the state folder.
        using (plcOutput)
        using (host)
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SmartTrack.Client");
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                logger.LogError(e.Exception, "Unhandled UI error");
                splash.Dismiss();
                MessageBox.Show(
                    "An unexpected error occurred. Details were written to the local log.",
                    Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            var environment = host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName;
            var camera = host.Services.GetRequiredService<CameraFeed>().Active;
            var plc = host.Services.GetRequiredService<IOptions<PlcOptions>>().Value;
            logger.LogInformation("Client starting. Version={Version} Bits={Bits} State={State} Environment={Environment} TestEntry={TestEntry} CameraMode={CameraMode} PlcMode={PlcMode} CameraApproved={CameraApproved} PlcWriteApproved={PlcWriteApproved}",
                typeof(Program).Assembly.GetName().Version, Environment.Is64BitProcess ? 64 : 32,
                host.Services.GetRequiredService<StateDirectoryLock>().Directory, environment,
                host.Services.GetRequiredService<ClientLaunch>().TestBench, camera.Mode, plc.Mode,
                camera.RealDeviceConnectionApproved, plc.RealDeviceWriteApproved);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                logger.LogCritical(e.ExceptionObject as Exception, "Unhandled process error");
                // Fatal shutdown may not drain the asynchronous file writer otherwise.
                foreach (var provider in host.Services.GetServices<ILoggerProvider>().OfType<FileLoggerProvider>())
                {
                    provider.Dispose();
                }
            };
            TaskScheduler.UnobservedTaskException += (_, e) => logger.LogError(e.Exception, "Unobserved background error");

            // Same-machine start: the launcher opened this client while the backend starts. The window is built meanwhile
            // (it asks nothing of the backend before it is shown); the start screen (its own thread) stays until the
            // backend is ready too, so the window does not open showing the backend unreachable.
            var startupWait = host.Services.GetRequiredService<IOptions<ClientOptions>>().Value.StartupWaitSeconds;
            var started = Environment.TickCount64;
            var backendReady = startupWait > 0
                ? Task.Run(() => host.Services.GetRequiredService<BackendStartupWait>()
                    .WaitAsync(TimeSpan.FromSeconds(startupWait), TimeSpan.FromMilliseconds(150)))
                : null;

            try
            {
                var mainForm = host.Services.GetRequiredService<MainForm>();
                var built = Environment.TickCount64 - started;
                if (backendReady is not null)
                {
                    var ready = backendReady.GetAwaiter().GetResult();
                    logger.LogInformation("Start: window built in {Built} ms; backend {State} after {Waited} ms.",
                        built, ready ? "ready" : "not ready", Environment.TickCount64 - started);
                }
                else
                {
                    logger.LogInformation("Start: window built in {Built} ms.", built);
                }

                mainForm.Shown += (_, _) =>
                {
                    splash.Finish();
                    // The machine's alarm history is recorded while Smart Track runs, whatever page is shown.
                    host.Services.GetRequiredService<SmartTrack.ClientCore.Machine.MachineAlarmWatch>().Start();
                    // The machine lock (licence code) is kept while Smart Track runs; each write of D240..D242 is logged and audited.
                    var machineLock = host.Services.GetRequiredService<SmartTrack.ClientCore.Machine.MachineLockWatch>();
                    machineLock.Wrote += (_, written) =>
                    {
                        logger.LogInformation("Machine lock: {Writes} {Result}. {Message}",
                            string.Join(", ", written.Writes.Select(write => $"{write.Device}={write.Value}")), written.Ok ? "written" : "not written", written.Message);
                        var year = written.Writes.Where(write => write.Device == SmartTrack.ClientCore.Machine.MachineLock.YearRegister).Select(write => (long?)write.Value).FirstOrDefault();
                        if (year is not null
                            && host.Services.GetService<SmartTrack.ClientCore.Api.AuditReporter>() is { } audit
                            && host.Services.GetService<SmartTrack.ClientCore.Production.ProductionConsole>()?.Factory is { } factory)
                        {
                            audit.ReportMachineWrite(factory.Id, SmartTrack.ClientCore.Machine.MachineLock.YearRegister, "lock", year, written.Ok, false);
                        }
                    };
                    machineLock.Start();
                    // The USB camera reader, when switched on (Settings › Camera): ready before production starts.
                    _ = host.Services.GetRequiredService<SmartTrack.ClientCore.Production.VisionReaderHost>().ApplyAsync();
                };
                Application.Run(mainForm);
            }
            finally
            {
                splash.Dismiss();
                logger.LogInformation("Client stopped. Version={Version} Bits={Bits}", typeof(Program).Assembly.GetName().Version, Environment.Is64BitProcess ? 64 : 32);
            }
        }

        return 0;
    }

    private static int CollectDiagnostics(string[] args)
    {
        string? Argument(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        try
        {
            var state = Path.GetFullPath(Argument("--state-directory") ?? ProfileSaveGuard.DefaultDirectory);
            var installation = Path.GetFullPath(Argument("--installation-root") ?? Path.Combine(AppContext.BaseDirectory, ".."));
            var snapshot = DiagnosticsOffline.Read(state, installation);
            snapshot.Values.TryAdd("Version", typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown");
            var result = DiagnosticsCollector.Export(snapshot, DiagnosticsCollector.Directories(state, installation, Argument("--program-data-root")), state,
                Argument("--output-directory"));
            if (!args.Contains("--no-dialog", StringComparer.Ordinal))
            {
                MessageBox.Show($"Diagnostics exported:\n{result.Path}", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return 0;
        }
        catch
        {
            if (!args.Contains("--no-dialog", StringComparer.Ordinal))
            {
                MessageBox.Show("Diagnostics could not be exported. Check the desktop and state directory permissions.", Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
    }

    private static IHost BuildHost(ClientLaunch launch)
    {
        // Loads appsettings.json, appsettings.{Environment}.json and environment variables.
        // The environment comes from DOTNET_ENVIRONMENT and defaults to Production.
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration[$"{ClientOptions.SectionName}:{nameof(ClientOptions.Environment)}"] =
            builder.Environment.EnvironmentName;

        var fileLogOptions = new FileLoggerOptions();
        builder.Configuration.GetSection(FileLoggerOptions.SectionName).Bind(fileLogOptions);
        // Logs go to a per-user local folder, outside any cloud-synced directory: the state folder's "logs"
        // when one is configured (so an acceptance installation keeps its own), otherwise the default.
        var stateDirectory = builder.Configuration[$"{ClientOptions.SectionName}:{nameof(ClientOptions.StateDirectory)}"];
        fileLogOptions.Directory = !string.IsNullOrEmpty(stateDirectory) && Path.IsPathFullyQualified(stateDirectory)
            ? Path.Combine(stateDirectory, "logs")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartTrackV2", "logs");
        var failures = fileLogOptions.Validate();
        if (failures.Count > 0)
        {
            throw new OptionsValidationException(
                FileLoggerOptions.SectionName, typeof(FileLoggerOptions), failures);
        }

        builder.Logging.ClearProviders();
        builder.Logging.AddDebug();
        builder.Services.AddSingleton<FileLogStatus>();
        // Registered through a factory so the container owns and disposes the provider.
        builder.Services.AddSingleton<ILoggerProvider>(provider =>
            new FileLoggerProvider(fileLogOptions, provider.GetRequiredService<FileLogStatus>()));

        builder.Services.AddSmartTrackClientCore(builder.Configuration);
        builder.Services.AddSingleton(launch);
        builder.Services.AddTransient<ProductionConsoleView>();
        builder.Services.AddTransient<ProductProfilesView>();
        builder.Services.AddTransient<BatchesView>();
        builder.Services.AddTransient<FixedFieldsView>();
        builder.Services.AddTransient<HistoryView>();
        builder.Services.AddTransient<ExportTemplatesView>();
        builder.Services.AddTransient<AuditLogView>();
        builder.Services.AddTransient<SapMappingsView>();
        builder.Services.AddTransient<ProductionDataView>();
        builder.Services.AddTransient<CameraSettingsView>();
        builder.Services.AddTransient<ImageArchiveSettingsView>();
        builder.Services.AddTransient<MachineView>();
        builder.Services.AddTransient<MachineLinkView>();
        builder.Services.AddTransient<MachineProfilesView>();
        // The pages MainForm builds when they are first opened (Ui.DeferredPage).
        builder.Services.AddTransient(typeof(PageFactory<>));
        builder.Services.AddTransient<MainForm>();
        return builder.Build();
    }
}

/// <summary>
/// How the client was started. The separate test entry (<c>SmartTrack.Client.exe --test-bench</c>, or
/// <c>Start-SmartTrack.ps1 -TestBench</c>) adds the Maintenance and Test Bench (FakeCamera / FakePLC controls) to the
/// window; the normal start has none. It changes nothing else: device modes, approvals and gates stay as configured.
/// </summary>
public sealed record ClientLaunch(bool TestBench);
