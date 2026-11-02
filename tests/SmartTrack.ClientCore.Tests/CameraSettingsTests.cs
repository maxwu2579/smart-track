using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Camera Settings saved from the window: validation, saving and reloading, the
/// effective mode and endpoint, the stopped-only lifecycle boundary and the
/// real-device approval gate. Local fake SICK servers on 127.0.0.1 and the
/// in-memory backend only; no real Camera, no PLC.
/// </summary>
public class CameraSettingsTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed class Rig : IAsyncDisposable
    {
        public Rig(CameraOptions? startup = null, CameraStartupKeys? keys = null, string? settingsFile = null)
        {
            var factory = Backend.AddFactory("F1");
            Product = Backend.AddProduct(factory, "P-50-12");
            Batch = Backend.AddBatch(factory, "B1");
            Station = FakeStation.Over(Backend);
            SettingsFile = settingsFile ?? Path.Combine(FakeStation.NewStateDirectory(), CameraSettingsStore.FileName);
            Configuration = new CameraSourceConfiguration(
                Options.Create(startup ?? new CameraOptions()), keys ?? CameraStartupKeys.None, new CameraSettingsStore(SettingsFile));
            Feed = new CameraFeed(
                Configuration, Station.Console, TimeProvider.System,
                NullLogger<CameraFeed>.Instance, NullLogger<SickCameraTcpAdapter>.Instance);
        }

        public ConsoleBackend Backend { get; } = new();
        public Guid Product { get; }
        public Guid Batch { get; }
        public FakeStation Station { get; }
        public string SettingsFile { get; }
        public CameraSourceConfiguration Configuration { get; }
        public CameraFeed Feed { get; }

        public async Task PrepareAsync()
        {
            Assert.True((await Station.Console.LoadFactoriesAsync(None)).Ok);
            Assert.True((await Station.Console.SelectProductAsync(Product, None)).Ok);
            Assert.True(Station.Console.SelectBatch(Batch).Ok);
            Assert.True(Station.Console.LockBatch().Ok);
        }

        public async Task StartProductionAsync()
        {
            await PrepareAsync();
            Assert.True((await Station.Console.StartAsync(None)).Ok);
            await Feed.StartAsync();
        }

        public ValueTask DisposeAsync() => Feed.DisposeAsync();
    }

    /// <summary>A startup configuration that approves a real connection but names no endpoint.</summary>
    private static CameraOptions Approved() => new()
    {
        RealDeviceConnectionApproved = true, ConnectTimeoutSeconds = 2, ReconnectDelayMilliseconds = 100,
        MaxReconnectDelayMilliseconds = 400,
    };

    private static string Port(FakeSickCameraServer server) => server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Socket?> TryAcceptAsync(FakeSickCameraServer server, TimeSpan within)
    {
        var accept = server.AcceptAsync();
        var finished = await Task.WhenAny(accept, Task.Delay(within));
        return finished == accept ? await accept : null;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for: {what}");
            }

            await Task.Delay(20);
        }
    }

    // --- 1. saving and reloading -------------------------------------------------------------------

    [Fact]
    public async Task Saved_settings_are_reloaded_after_a_restart_and_never_hold_the_approval()
    {
        string file;
        await using (var first = new Rig(Approved()))
        {
            var result = first.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", "23500");
            Assert.True(result.Ok, result.Message);
            file = first.SettingsFile;
        }

        var text = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("Approved", text, StringComparison.OrdinalIgnoreCase);

        // "Restart": a new configuration and feed over the same file.
        await using var second = new Rig(Approved(), settingsFile: file);
        Assert.Equal(SavedCameraSettingsState.Loaded, second.Configuration.Saved.State);
        Assert.Equal(CameraOptions.SickTcpMode, second.Feed.Active.Mode);
        Assert.Equal("127.0.0.1", second.Feed.Active.Host);
        Assert.Equal(23500, second.Feed.Active.Port);
        Assert.Equal(CameraFeedState.Stopped, second.Feed.Status.State);
        Assert.Contains("127.0.0.1:23500", second.Feed.Status.Text);
    }

    [Fact]
    public async Task Without_saved_settings_the_fake_camera_is_the_default_and_its_workflow_is_unchanged()
    {
        await using var rig = new Rig();

        Assert.Equal(SavedCameraSettingsState.None, rig.Configuration.Saved.State);
        Assert.Equal(CameraFeedState.Fake, rig.Feed.Status.State);
        Assert.True(rig.Feed.AllowsFakeInput);
        Assert.False(rig.Feed.UsesRealCamera);
        Assert.Null(rig.Feed.StartBlocker);
        Assert.False(File.Exists(rig.SettingsFile));

        // The FakeCamera scan flow, as from Emit Scan.
        await rig.StartProductionAsync();
        var scan = rig.Station.Console.Emit("PASS-SETTINGS-1", 90m, 12);   // the fake backend decides PASS for "PASS…"
        Assert.NotNull(scan);
        var result = await rig.Station.Console.ProcessAsync(scan, None);
        Assert.Equal(ScanStatus.Pass, result.Outcome.Status);
    }

    // --- 2. invalid values -------------------------------------------------------------------------

    [Theory]
    [InlineData("SickTcp", "camera.local", "8500")]
    [InlineData("SickTcp", "", "8500")]
    [InlineData("SickTcp", "192.168.3.100", "")]
    [InlineData("SickTcp", "192.168.3.100", "0")]
    [InlineData("SickTcp", "192.168.3.100", "65536")]
    [InlineData("SickTcp", "192.168.3.100", "85a0")]
    [InlineData("SickTcp", "192.168.3.100", "-1")]
    [InlineData("SickTcp", "192.168.3.100", "+8500")]
    [InlineData("SickTcp", "0.0.0.0", "8500")]
    [InlineData("SickTcp", "255.255.255.255", "8500")]
    [InlineData("SickTcp", "224.0.0.1", "8500")]
    [InlineData("SickTcp", "192.168.3.1000", "8500")]
    [InlineData("sicktcp", "192.168.3.100", "8500")]
    [InlineData(null, "192.168.3.100", "8500")]
    [InlineData("Fake", "not an address", "")]
    [InlineData("Fake", "", "99999")]
    public async Task Invalid_values_are_refused_and_nothing_is_saved_or_changed(string? mode, string host, string port)
    {
        await using var rig = new Rig(Approved());

        var result = rig.Feed.SaveAndApply(mode, host, port);

        Assert.False(result.Ok);
        Assert.NotEmpty(result.Problems);
        Assert.False(File.Exists(rig.SettingsFile));
        Assert.Equal(CameraOptions.FakeMode, rig.Feed.Active.Mode);
        Assert.Equal(CameraFeedState.Fake, rig.Feed.Status.State);
    }

    [Theory]
    [InlineData("SickTcp", "192.168.3.100", "8500")]
    [InlineData("SickTcp", "127.0.0.1", "23500")]
    [InlineData("SickTcp", "::1", "1")]
    [InlineData("Fake", "", "")]
    [InlineData("Fake", "192.168.3.100", "8500")]
    public void Valid_values_are_accepted(string mode, string host, string port)
    {
        Assert.Empty(CameraConnectionSettings.Validate(mode, host, port, out var settings));
        Assert.NotNull(settings);
    }

    // --- 3. switching while stopped ----------------------------------------------------------------

    [Fact]
    public async Task Switching_between_fake_and_sick_tcp_while_stopped_applies_at_once_and_never_connects_by_itself()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Approved());
        var statuses = new List<CameraFeedStatus>();
        rig.Feed.StatusChanged += (_, s) => statuses.Add(s);

        Assert.True(rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(server)).Ok);
        Assert.True(rig.Feed.UsesRealCamera);
        Assert.False(rig.Feed.AllowsFakeInput);
        Assert.Equal(CameraFeedState.Stopped, rig.Feed.Status.State);
        Assert.Null(await TryAcceptAsync(server, TimeSpan.FromMilliseconds(700)));

        Assert.True(rig.Feed.SaveAndApply(CameraOptions.FakeMode, "127.0.0.1", Port(server)).Ok);
        Assert.False(rig.Feed.UsesRealCamera);
        Assert.True(rig.Feed.AllowsFakeInput);
        Assert.Equal(CameraFeedState.Fake, rig.Feed.Status.State);
        Assert.Equal([CameraFeedState.Stopped, CameraFeedState.Fake], statuses.Select(s => s.State));

        // Fake mode keeps the address for a later switch, and Start connects nothing.
        Assert.Equal("127.0.0.1", rig.Configuration.Saved.Settings!.Host);
        await rig.StartProductionAsync();
        Assert.Null(await TryAcceptAsync(server, TimeSpan.FromMilliseconds(700)));
    }

    // --- 4. refused while production is active or transitioning -----------------------------------

    [Fact]
    public async Task Changes_are_refused_while_production_runs_and_the_connection_keeps_its_endpoint()
    {
        using var server = new FakeSickCameraServer();
        using var other = new FakeSickCameraServer();
        await using var rig = new Rig(Approved());
        Assert.True(rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(server)).Ok);
        var before = await File.ReadAllTextAsync(rig.SettingsFile);

        await rig.StartProductionAsync();
        using var connection = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "connected");

        Assert.False(rig.Feed.CanApply);
        var refused = rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(other));
        Assert.False(refused.Ok);
        Assert.Contains("production is stopped", refused.Message);
        Assert.False(rig.Feed.SaveAndApply(CameraOptions.FakeMode, "", "").Ok);
        Assert.Equal(before, await File.ReadAllTextAsync(rig.SettingsFile));
        Assert.Equal(server.Port, rig.Feed.Active.Port);
        Assert.Null(await TryAcceptAsync(other, TimeSpan.FromMilliseconds(500)));

        // Stopped again: allowed, and the next start uses the new endpoint.
        Assert.True(rig.Station.Console.Stop().Ok);
        await rig.Feed.StopAsync();
        Assert.True(rig.Feed.CanApply);
        Assert.True(rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(other)).Ok);
        Assert.True((await rig.Station.Console.StartAsync(None)).Ok);
        await rig.Feed.StartAsync();
        using var second = await other.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.Text.Contains($":{other.Port}: CONNECTED"), "connected to the new endpoint");
    }

    [Fact]
    public async Task Changes_are_refused_while_production_is_starting()
    {
        await using var rig = new Rig(Approved());
        await rig.PrepareAsync();
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        rig.Backend.Before = async request =>
        {
            if (request.Method == HttpMethod.Get && request.Path.Contains("barcode-profile", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task;
            }
        };

        var start = rig.Station.Console.StartAsync(None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rig.Station.Console.IsStarting);

        Assert.False(rig.Feed.CanApply);
        Assert.False(rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", "23500").Ok);
        Assert.False(File.Exists(rig.SettingsFile));

        release.SetResult();
        await start;
    }

    // --- 5. the approval gate ---------------------------------------------------------------------

    [Fact]
    public async Task Sick_tcp_without_the_approval_is_blocked_shown_and_never_connects_or_falls_back_to_fake_input()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(new CameraOptions());   // no approval in the startup configuration

        var result = rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(server));

        Assert.True(result.Ok);   // saved: the choice is kept, but it cannot be used
        Assert.Contains("BLOCKED", result.Message);
        Assert.Equal(CameraFeedState.Blocked, rig.Feed.Status.State);
        Assert.Contains("approval", rig.Feed.Status.Text);
        Assert.True(rig.Feed.RequestsRealCamera);
        Assert.False(rig.Feed.UsesRealCamera);
        Assert.False(rig.Feed.AllowsFakeInput);
        Assert.Contains("approval", rig.Feed.StartBlocker);

        // Even if started anyway, the feed connects nothing.
        await rig.Feed.StartAsync();
        Assert.Null(await TryAcceptAsync(server, TimeSpan.FromMilliseconds(700)));
        Assert.Equal(CameraFeedState.Blocked, rig.Feed.Status.State);

        // Restarting keeps it blocked: the saved file never gives the approval.
        await using var restarted = new Rig(new CameraOptions(), settingsFile: rig.SettingsFile);
        Assert.Equal(CameraFeedState.Blocked, restarted.Feed.Status.State);
        Assert.False(restarted.Feed.UsesRealCamera);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"Format\":1,\"Mode\":\"SickTcp\",\"Host\":\"127.0.0.1\",\"Port\":23500,\"RealDeviceConnectionApproved\":true}")]
    [InlineData("{\"Format\":1,\"Mode\":\"SickTcp\",\"Host\":\"camera.local\",\"Port\":23500}")]
    [InlineData("{\"Format\":2,\"Mode\":\"Fake\",\"Host\":\"\",\"Port\":null}")]
    public async Task An_unreadable_or_tampered_settings_file_blocks_the_camera_until_saved_again(string content)
    {
        var file = Path.Combine(FakeStation.NewStateDirectory(), CameraSettingsStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, content);

        await using var rig = new Rig(Approved(), settingsFile: file);

        Assert.Equal(SavedCameraSettingsState.Unreadable, rig.Configuration.Saved.State);
        Assert.Equal(CameraFeedState.Blocked, rig.Feed.Status.State);
        Assert.False(rig.Feed.UsesRealCamera);
        Assert.False(rig.Feed.AllowsFakeInput);
        Assert.NotNull(rig.Feed.StartBlocker);

        Assert.True(rig.Feed.SaveAndApply(CameraOptions.FakeMode, "", "").Ok);
        Assert.Equal(CameraFeedState.Fake, rig.Feed.Status.State);
        Assert.Null(rig.Feed.StartBlocker);
    }

    // --- 6. the adapter uses the effective endpoint -------------------------------------------------

    [Fact]
    public async Task Start_connects_to_the_saved_endpoint()
    {
        using var saved = new FakeSickCameraServer();
        await using var rig = new Rig(Approved());
        Assert.True(rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(saved)).Ok);

        await rig.StartProductionAsync();

        using var connection = await saved.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "connected");
        Assert.Equal($"Camera 127.0.0.1:{saved.Port}: CONNECTED", rig.Feed.Status.Text);
    }

    [Fact]
    public async Task Values_set_by_the_startup_configuration_take_precedence_over_saved_values()
    {
        using var startupServer = new FakeSickCameraServer();
        using var savedServer = new FakeSickCameraServer();
        var startup = Approved();
        startup.Mode = CameraOptions.SickTcpMode;
        startup.Host = "127.0.0.1";
        startup.Port = startupServer.Port;
        await using var rig = new Rig(startup, new CameraStartupKeys(Mode: true, Host: true, Port: true));

        var result = rig.Feed.SaveAndApply(CameraOptions.FakeMode, "127.0.0.1", Port(savedServer));

        Assert.True(result.Ok);
        Assert.Contains("startup configuration", result.Message);
        Assert.Equal(CameraOptions.FakeMode, rig.Configuration.Saved.Settings!.Mode);
        Assert.Equal(CameraOptions.SickTcpMode, rig.Feed.Active.Mode);
        Assert.Equal(startupServer.Port, rig.Feed.Active.Port);

        await rig.StartProductionAsync();
        using var connection = await startupServer.AcceptAsync();
        Assert.Null(await TryAcceptAsync(savedServer, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void The_startup_keys_are_read_from_the_configuration_and_the_saved_file_lives_in_the_state_folder()
    {
        var state = FakeStation.NewStateDirectory();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartTrack:Environment"] = "Development",
            ["SmartTrack:ApiBaseUrl"] = FakeStation.BaseUrl,
            ["SmartTrack:StateDirectory"] = state,
            ["Camera:RealDeviceConnectionApproved"] = "true",
            ["Camera:Port"] = "8500",
        }).Build();
        using var provider = new ServiceCollection().AddLogging().AddSmartTrackClientCore(configuration).BuildServiceProvider();

        var keys = provider.GetRequiredService<CameraStartupKeys>();
        var store = provider.GetRequiredService<CameraSettingsStore>();
        var feed = provider.GetRequiredService<CameraFeed>();

        Assert.Equal(new CameraStartupKeys(Mode: false, Host: false, Port: true), keys);
        Assert.Equal(Path.Combine(StateDirectoryLock.Canonical(state), CameraSettingsStore.FileName), store.FilePath);
        Assert.Equal(CameraFeedState.Fake, feed.Status.State);
        Assert.True(feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", "23500").Ok);
        Assert.Equal(8500, feed.Active.Port);   // the startup configuration's port wins
        Assert.Equal("127.0.0.1", feed.Active.Host);
        Assert.True(File.Exists(store.FilePath));
    }

    // --- 7. accurate states ------------------------------------------------------------------------

    [Fact]
    public async Task The_status_follows_connected_disconnected_reconnected_and_stopped()
    {
        using var server = new FakeSickCameraServer();
        await using var rig = new Rig(Approved());
        Assert.True(rig.Feed.SaveAndApply(CameraOptions.SickTcpMode, "127.0.0.1", Port(server)).Ok);
        Assert.Equal(CameraFeedState.Stopped, rig.Feed.Status.State);

        await rig.StartProductionAsync();
        var first = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "connected");

        FakeSickCameraServer.Reset(first);
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Disconnected, "disconnected");
        using var second = await server.AcceptAsync();
        await WaitUntilAsync(() => rig.Feed.Status.State == CameraFeedState.Connected, "reconnected");

        Assert.True(rig.Station.Console.Stop().Ok);
        await rig.Feed.StopAsync();
        Assert.Equal(CameraFeedState.Stopped, rig.Feed.Status.State);
        Assert.Contains("not connected (connects when production starts)", rig.Feed.Status.Text);
    }
}
