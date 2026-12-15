using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// SICK-format results from a local fake Camera server (127.0.0.1) through the real
/// TCP adapter, the operator Console, the real backend in another process and real
/// PostgreSQL. The business rules are the backend's and are unchanged; FakePLC only.
/// </summary>
[Collection(BackendCollection.Name)]
public class SickCameraIntegrationTests(BackendProcess backend) : IAsyncLifetime
{
    private const string Fake = "api/v1/internal/fake";
    private static readonly CancellationToken None = CancellationToken.None;

    public async Task InitializeAsync()
    {
        if (BackendProcess.Configured)
        {
            await backend.ResetAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [PostgresFact]
    public async Task Sick_results_are_decided_by_the_unchanged_rules_and_a_disconnection_records_nothing()
    {
        var station = FakeStation.Over(new SocketsHttpHandler(), baseAddress: backend.BaseAddress);
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None)).Ok);
        Assert.True((await station.Editor.CreateProductAsync("P-50-12", "Synthetic wide", None)).Ok);
        var product = station.Console.Products.Single(p => p.Code == "P-50-12").Id;
        Assert.True((await station.Editor.SaveLimitsAsync(product, "50", "12", None)).Ok);
        Assert.True((await station.Editor.CreateBatchAsync("B1", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(station.Console.Batches.Single(b => b.Code == "B1").Id).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);

        using var server = new FakeSickCameraServer();
        await using var adapter = SickCameraTcpAdapterTests.Adapter(server.Port);
        adapter.Start();
        using var connection = await server.AcceptAsync();
        await FakeSickCameraServer.SendAsync(connection,
            "OCR=00114503;Score=85;Count=12\n"      // PASS
            + "OCR=SYN-EQ;Score=50;Count=12\n"      // PASS: equal to the threshold is not LOW_SCORE
            + "OCR=SYN-LOW;Score=49.99;Count=12\n"  // RED LOW_SCORE
            + "OCR=SYN-SHORT;Score=85;Count=11\n"   // RED COUNT_TOO_SHORT
            + "OCR=00114503;Score=90;Count=12\n"    // RED DUPLICATE
            + "OCR=;Score=0;Count=0\n");            // NO_READ
        var results = await SickCameraTcpAdapterTests.PumpAsync(adapter, station.Console, 6);

        Assert.Equal(
            [ScanStatus.Pass, ScanStatus.Pass, ScanStatus.Red, ScanStatus.Red, ScanStatus.Red, ScanStatus.NoRead],
            results.Select(r => r.Outcome.Status));
        Assert.Equal(
            [[], [], [RedReason.LowScore], [RedReason.CountTooShort], [RedReason.Duplicate], []],
            results.Select(r => r.Outcome.Response!.Reasons.ToArray()));
        Assert.Equal(
            [DispatchStatus.NotRequired, DispatchStatus.NotRequired, DispatchStatus.Dispatched,
             DispatchStatus.Dispatched, DispatchStatus.Dispatched, DispatchStatus.Dispatched],
            results.Select(r => r.Outcome.Dispatch.Status));
        Assert.Equal(4, station.Plc.InvocationCount); // the three RED and the NO_READ

        var stored = await backend.GetAsync($"{Fake}/scan-events/{results[0].Scan.Observation.SourceEventId}");
        Assert.Equal("PASS", stored.GetProperty("result").GetString());
        var counts = await backend.CountsAsync();
        Assert.Equal((6, 4), (counts["event_receipts"], counts["reject_requests"]));

        // The Camera goes away: a connection event, no scan, nothing recorded.
        FakeSickCameraServer.Reset(connection);
        var down = await SickCameraTcpAdapterTests.ReadUntilAsync(
            adapter, e => e is CameraConnectionEvent { State: CameraConnectionState.Disconnected });
        Assert.Empty(down.OfType<CameraFrameEvent>());
        Assert.Equal(6, (await backend.CountsAsync())["event_receipts"]);
        Assert.Equal(4, station.Plc.InvocationCount);
    }
}
