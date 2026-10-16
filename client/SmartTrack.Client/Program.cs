using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Logging;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

internal static class Program
{
    private const string Title = "Smart Track V2";

    [STAThread]
    private static int Main()
    {
        ApplicationConfiguration.Initialize();

        IHost host;
        try
        {
            host = BuildHost();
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
            MessageBox.Show(
                $"Smart Track V2 cannot start because its configuration is invalid.{Environment.NewLine}{Environment.NewLine}{reason}",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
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
            MessageBox.Show(
                $"Smart Track V2 cannot start.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        // Disposing the host disposes the file logger, which flushes queued entries,
        // and releases the ownership of the state folder.
        using (host)
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SmartTrack.Client");
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                logger.LogError(e.Exception, "Unhandled UI error");
                MessageBox.Show(
                    "An unexpected error occurred. Details were written to the local log.",
                    Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            var environment = host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName;
            logger.LogInformation("Client starting. Environment={Environment}", environment);
            Application.Run(host.Services.GetRequiredService<MainForm>());
            logger.LogInformation("Client stopped");
        }

        return 0;
    }

    private static IHost BuildHost()
    {
        // Loads appsettings.json, appsettings.{Environment}.json and environment variables.
        // The environment comes from DOTNET_ENVIRONMENT and defaults to Production.
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration[$"{ClientOptions.SectionName}:{nameof(ClientOptions.Environment)}"] =
            builder.Environment.EnvironmentName;

        var fileLogOptions = new FileLoggerOptions();
        builder.Configuration.GetSection(FileLoggerOptions.SectionName).Bind(fileLogOptions);
        // Logs go to a per-user local folder, outside any cloud-synced directory.
        fileLogOptions.Directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartTrackV2", "logs");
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
        builder.Services.AddTransient<ProductionConsoleView>();
        builder.Services.AddTransient<ProductProfilesView>();
        builder.Services.AddTransient<BatchesView>();
        builder.Services.AddTransient<FixedFieldsView>();
        builder.Services.AddTransient<HistoryView>();
        builder.Services.AddTransient<MainForm>();
        return builder.Build();
    }
}
