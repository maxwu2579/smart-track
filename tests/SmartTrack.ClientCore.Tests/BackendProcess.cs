using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Runs only when the guarded PostgreSQL test database is configured, exactly
/// like the backend's own integration tests (STV2_TEST_DATABASE_URL and
/// SMARTTRACK_ENVIRONMENT=test). Otherwise the test is reported as skipped.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (!BackendProcess.Configured)
        {
            Skip = "PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set";
        }
    }
}

[CollectionDefinition(Name)]
public sealed class BackendCollection : ICollectionFixture<BackendProcess>
{
    public const string Name = "Real backend and PostgreSQL";
}

/// <summary>
/// The real backend, in its own process, on a loopback port, connected to the
/// guarded PostgreSQL test database (backend/tests/fake_backend_server.py).
///
/// The tests reach it only over HTTP, as the application does. The database is
/// checked, migrated, emptied and cleaned up by that script with the same guard
/// as the backend's integration tests; no credential is read or passed here
/// (the environment is inherited). The script's stdin and stdout are a small
/// control channel for row counts and for emptying the tables between tests.
/// </summary>
public sealed class BackendProcess : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(120);

    private readonly SemaphoreSlim _control = new(1, 1);
    private readonly ConcurrentQueue<string> _stderr = new();
    private Process? _process;

    public static bool Configured =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STV2_TEST_DATABASE_URL"));

    public Uri BaseAddress { get; private set; } = new("http://127.0.0.1:1/");

    public int ProcessId => _process?.Id ?? 0;

    /// <summary>Plain HTTP access for arranging test data through the backend's own endpoints.</summary>
    public HttpClient Http { get; private set; } = new();

    public async Task InitializeAsync()
    {
        if (!Configured)
        {
            return;
        }

        var backend = Path.Combine(RepositoryRoot(), "backend");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(backend, ".venv", "Scripts", "python.exe"),
            Arguments = "-m tests.fake_backend_server",
            WorkingDirectory = backend,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["PYTHONUNBUFFERED"] = "1";
        _process = Process.Start(start) ?? throw new InvalidOperationException("The backend process did not start.");
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                _stderr.Enqueue(e.Data);
                while (_stderr.Count > 200 && _stderr.TryDequeue(out string? _))
                {
                }
            }
        };
        _process.BeginErrorReadLine();

        var ready = await ReadUntilAsync("READY ", "REFUSED ");
        if (!ready.StartsWith("READY ", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The backend test server refused to start: {ready}");
        }

        BaseAddress = new Uri($"http://127.0.0.1:{int.Parse(ready["READY ".Length..])}/");
        Http = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        Http.Dispose();
        if (_process is null)
        {
            return;
        }

        try
        {
            var stopped = await CommandAsync("stop", "STOPPED");
            using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _process.WaitForExitAsync(exit.Token);
            Assert.Equal("STOPPED", stopped);
        }
        finally
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            _process.Dispose();
        }
    }

    /// <summary>Rows per application table, read from PostgreSQL by the backend process.</summary>
    public async Task<IReadOnlyDictionary<string, int>> CountsAsync()
    {
        var line = await CommandAsync("counts", "COUNTS ");
        return JsonSerializer.Deserialize<Dictionary<string, int>>(line["COUNTS ".Length..])!;
    }

    /// <summary>Empties every application table of the test database.</summary>
    public Task ResetAsync() => CommandAsync("reset", "RESET");

    public async Task<JsonElement> PostAsync(string path, object body)
    {
        using var response = await Http.PostAsJsonAsync(path, body);
        Assert.True(response.IsSuccessStatusCode, $"POST {path} returned {(int)response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<JsonElement> PutAsync(string path, object body)
    {
        using var response = await Http.PutAsJsonAsync(path, body);
        Assert.True(response.IsSuccessStatusCode, $"PUT {path} returned {(int)response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<JsonElement> GetAsync(string path)
    {
        using var response = await Http.GetAsync(path);
        Assert.True(response.IsSuccessStatusCode, $"GET {path} returned {(int)response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> CommandAsync(string command, string answerPrefix)
    {
        await _control.WaitAsync();
        try
        {
            await _process!.StandardInput.WriteLineAsync(command);
            await _process.StandardInput.FlushAsync();
            return await ReadUntilAsync(answerPrefix);
        }
        finally
        {
            _control.Release();
        }
    }

    private async Task<string> ReadUntilAsync(params string[] prefixes)
    {
        using var patience = new CancellationTokenSource(Patience);
        while (true)
        {
            string? line;
            try
            {
                line = await _process!.StandardOutput.ReadLineAsync(patience.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The backend test server did not answer. Last log lines:\n{Log()}");
            }

            if (line is null)
            {
                throw new InvalidOperationException($"The backend test server ended. Last log lines:\n{Log()}");
            }

            if (prefixes.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal)))
            {
                return line;
            }
        }
    }

    private string Log() => string.Join('\n', _stderr.TakeLast(30));

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SmartTrackV2.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root was not found.");
    }
}

/// <summary>
/// Sits between the client and the real backend and loses answers: the request
/// reaches the backend and is processed there, and only then the response is
/// dropped. This is "the HTTP response was lost after the commit", for real.
/// </summary>
internal sealed class LosingHandler(Func<HttpRequestMessage, bool> matches, int losses) : DelegatingHandler(new SocketsHttpHandler())
{
    private int _remaining = losses;
    private int _lost;

    public int Lost => Volatile.Read(ref _lost);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (matches(request) && Interlocked.Decrement(ref _remaining) >= 0)
        {
            // Read to the end first: the backend has finished its work.
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            response.Dispose();
            Interlocked.Increment(ref _lost);
            throw new HttpRequestException("synthetic: response lost after the backend answered");
        }

        return response;
    }
}
