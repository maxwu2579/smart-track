using System.Net;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Tests;

public class BackendStartupWaitTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(10);

    [Fact]
    public async Task Waits_until_the_backend_answers_ready()
    {
        var calls = 0;
        var handler = new Handler(_ => ++calls switch
        {
            1 => throw new HttpRequestException("not listening"),
            2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        });

        var ready = await Create(handler).WaitAsync(TimeSpan.FromSeconds(10), Interval);

        Assert.True(ready);
        Assert.Equal(3, calls);
        Assert.All(handler.Requests, r => Assert.Equal("http://127.0.0.1:8765/api/v1/health/ready", r.RequestUri!.ToString()));
        Assert.All(handler.Requests, r => Assert.Empty(r.Headers));
    }

    [Fact]
    public async Task Gives_up_when_the_time_runs_out()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var ready = await Create(handler).WaitAsync(TimeSpan.FromMilliseconds(100), Interval);

        Assert.False(ready);
        Assert.NotEmpty(handler.Requests);
    }

    [Fact]
    public async Task A_slow_attempt_is_abandoned_and_the_next_one_is_sent()
    {
        var calls = 0;
        var handler = new Handler(_ => ++calls == 1 ? null : new HttpResponseMessage(HttpStatusCode.OK));

        var ready = await Create(handler).WaitAsync(TimeSpan.FromSeconds(10), Interval);

        Assert.True(ready);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(601)]
    public void Startup_wait_outside_range_is_rejected(int seconds)
    {
        var options = new ClientOptions { Environment = "Development", ApiBaseUrl = "http://127.0.0.1:8765", StartupWaitSeconds = seconds };

        Assert.True(new ClientOptionsValidator().Validate(null, options).Failed);
    }

    [Fact]
    public void No_startup_wait_unless_asked_for()
    {
        var options = new ClientOptions { Environment = "Development", ApiBaseUrl = "http://127.0.0.1:8765" };

        Assert.Equal(0, options.StartupWaitSeconds);
        Assert.False(new ClientOptionsValidator().Validate(null, options).Failed);
    }

    private static BackendStartupWait Create(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8765/") });

    /// <summary>A null answer never comes back: the attempt runs until it is cancelled (2 s).</summary>
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = respond(request);
            if (response is null)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return response!;
        }
    }
}
