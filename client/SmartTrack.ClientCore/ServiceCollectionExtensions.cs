using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;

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

        services.AddHttpClient<BackendHealthClient>((provider, httpClient) =>
        {
            var options = provider.GetRequiredService<IOptions<ClientOptions>>().Value;
            // The trailing slash keeps relative request paths under the configured base path.
            httpClient.BaseAddress = new Uri(options.ApiBaseUrl.TrimEnd('/') + "/");
            httpClient.Timeout = TimeSpan.FromSeconds(options.HttpTimeoutSeconds);
        });

        return services;
    }
}
