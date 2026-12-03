using System.Diagnostics;

namespace SmartTrack.ClientCore.Api;

/// <summary>
/// Same-machine start: the launcher opens the client while the backend is still starting (and applying its
/// migrations), so the start screen shows at once. Before the main window opens, the client waits here until the
/// backend is ready (GET api/v1/health/ready answers 200), for at most ClientOptions.StartupWaitSeconds. Readiness
/// only: no credential, no business request. When the time runs out the window opens anyway and shows the backend
/// status as usual; a backend that failed is reported by the launcher.
/// </summary>
public sealed class BackendStartupWait(HttpClient httpClient)
{
    public const string ReadyPath = "api/v1/health/ready";

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

    /// <summary>True as soon as the backend is ready; false when <paramref name="limit"/> runs out first.</summary>
    public async Task<bool> WaitAsync(TimeSpan limit, TimeSpan interval, CancellationToken cancellationToken = default)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                attempt.CancelAfter(Attempt);
                try
                {
                    using var response = await httpClient.GetAsync(ReadyPath, attempt.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        return true;
                    }
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // This attempt took too long; the next one follows.
                }
            }

            if (elapsed.Elapsed + interval >= limit)
            {
                return false;
            }

            await Task.Delay(interval, cancellationToken);
        }
    }
}
