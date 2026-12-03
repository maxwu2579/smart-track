using Microsoft.Extensions.Options;

namespace SmartTrack.ClientCore.Configuration;

/// <summary>
/// Rejects invalid client configuration at startup. Failure messages name the
/// setting but never repeat its value.
/// </summary>
public sealed class ClientOptionsValidator : IValidateOptions<ClientOptions>
{
    private static readonly string[] KnownEnvironments = ["Development", "Test", "Production"];

    public ValidateOptionsResult Validate(string? name, ClientOptions options)
    {
        var failures = new List<string>();

        if (!KnownEnvironments.Contains(options.Environment, StringComparer.OrdinalIgnoreCase))
        {
            failures.Add("Environment must be Development, Test or Production.");
        }

        if (string.IsNullOrWhiteSpace(options.ApiBaseUrl))
        {
            failures.Add("ApiBaseUrl is required.");
        }
        else if (!Uri.TryCreate(options.ApiBaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            failures.Add("ApiBaseUrl must be an absolute http or https URL.");
        }
        else
        {
            if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                failures.Add("ApiBaseUrl must not contain credentials, a query string or a fragment.");
            }

            // Same-machine deployment: plain http only to a literal loopback address (never a host name such
            // as localhost, whose meaning is decided outside this application).
            if (uri.Scheme != Uri.UriSchemeHttps
                && string.Equals(options.Environment, "Production", StringComparison.OrdinalIgnoreCase)
                && !(uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 && uri.IsLoopback))
            {
                failures.Add("ApiBaseUrl must use https in Production, unless it is a loopback address (127.0.0.1 or [::1]) on this computer.");
            }
        }

        if (options.HttpTimeoutSeconds is < 1 or > 300)
        {
            failures.Add("HttpTimeoutSeconds must be between 1 and 300.");
        }

        if (options.StartupWaitSeconds is < 0 or > 600)
        {
            failures.Add("StartupWaitSeconds must be between 0 and 600.");
        }

        if (options.HttpRetryCount is < 0 or > 5)
        {
            failures.Add("HttpRetryCount must be between 0 and 5.");
        }

        if (options.HttpRetryDelayMilliseconds is < 0 or > 5000)
        {
            failures.Add("HttpRetryDelayMilliseconds must be between 0 and 5000.");
        }

        if (options.HistoryExportTimeoutSeconds is < 30 or > 1800)
        {
            failures.Add("HistoryExportTimeoutSeconds must be between 30 and 1800.");
        }

        if (options.StateDirectory.Length > 0 && !Path.IsPathFullyQualified(options.StateDirectory))
        {
            failures.Add("StateDirectory must be empty or a fully qualified path.");
        }

        if (options.StationCredentialFile.Length > 0 && !Path.IsPathFullyQualified(options.StationCredentialFile))
        {
            failures.Add("StationCredentialFile must be empty or a fully qualified path.");
        }

        if (options.FakeScanEnabled && options.StationApiEnabled)
        {
            failures.Add("FakeScanEnabled and StationCredentialFile cannot both be set: choose the internal Fake endpoints or the station API.");
        }

        if (options.FakeScanEnabled)
        {
            // The Fake endpoints have no authentication: never in Production, and
            // never against a backend on another machine.
            if (string.Equals(options.Environment, "Production", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add("FakeScanEnabled cannot be true in Production.");
            }

            if (Uri.TryCreate(options.ApiBaseUrl, UriKind.Absolute, out var fakeUri) && !fakeUri.IsLoopback)
            {
                failures.Add("FakeScanEnabled requires ApiBaseUrl to be a loopback address.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
