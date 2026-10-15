using System.Text.Json;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// A synthetic Camera line through the Console, against the real backend in another
/// process and real PostgreSQL (Phase 1.1G-M1). FakeCamera and FakePLC only; the
/// database is the guarded test database, emptied before each test.
/// </summary>
[Collection(BackendCollection.Name)]
public class CameraTraceabilityIntegrationTests(BackendProcess backend) : IAsyncLifetime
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

    private FakeStation Station(HttpMessageHandler? handler = null) =>
        FakeStation.Over(handler ?? new SocketsHttpHandler(), baseAddress: backend.BaseAddress);

    /// <summary>Through the client only: F1, Product P-50-12 (50/12), Batch B1; locked and started.</summary>
    private static async Task<Guid> RunningAsync(FakeStation station)
    {
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None)).Ok);
        Assert.True((await station.Editor.CreateProductAsync("P-50-12", "Synthetic wide", None)).Ok);
        var product = station.Console.Products.Single(p => p.Code == "P-50-12").Id;
        Assert.True((await station.Editor.SaveLimitsAsync(product, "50", "12", None)).Ok);
        Assert.True((await station.Editor.CreateBatchAsync("B1", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        var batch = station.Console.Batches.Single(b => b.Code == "B1").Id;
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True(station.Console.LockBatch().Ok);
        var started = await station.Console.StartAsync(None);
        Assert.True(started.Ok, started.Message);
        return batch;
    }

    private static async Task<ConsoleScanResult> LineAsync(FakeStation station, string line)
    {
        var emission = station.Console.EmitFrame(line);
        Assert.NotNull(emission?.Scan);
        return await station.Console.ProcessAsync(emission.Scan, None);
    }

    private async Task<List<string>> ColumnsAsync(Guid batch) =>
        [.. (await backend.GetAsync($"api/v1/batches/{batch}/fields")).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("display_name").GetString()!)];

    [PostgresFact]
    public async Task A_red_camera_line_with_malformed_extras_is_red_dispatched_once_and_its_fields_are_stored()
    {
        var station = Station();
        var batch = await RunningAsync(station);

        var red = await LineAsync(station, "OCR=SYN-G-RED;Score=40;Count=12;SAP=00114503;Batch=1113527;Model=100 Plus;batch=X;Flag");
        var pass = await LineAsync(station, "OCR=SYN-G-PASS;Score=90;Count=12;sap=00114504;MODEL=200;Line=A");

        Assert.Equal(ScanStatus.Red, red.Outcome.Status);
        Assert.False(red.Outcome.ProtocolFault);
        Assert.Equal(DispatchStatus.Dispatched, red.Outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        var stored = await backend.GetAsync($"{Fake}/scan-events/{red.Scan.Observation.SourceEventId}");
        Assert.Equal("DISPATCHED", stored.GetProperty("reject_request").GetProperty("state").GetString());
        Assert.Equal(
            """[{"position":4,"name":"SAP","value":"00114503"},{"position":6,"name":"Model","value":"100 Plus"}]""",
            JsonSerializer.Serialize(stored.GetProperty("camera_fields")));
        Assert.Equal(3, stored.GetProperty("camera_field_issues").GetArrayLength());
        // The scan's Batch is the Console's, whatever the Camera's "Batch" said.
        Assert.Equal(batch, stored.GetProperty("batch_id").GetGuid());
        Assert.Equal(ScanStatus.Pass, pass.Outcome.Status);
        // One column per name ignoring case; the first committed spelling is kept; discovery order.
        Assert.Equal(["Model", "SAP", "Line"], await ColumnsAsync(batch));
        Assert.Contains("INCOMPLETE TRACEABILITY: 3 Camera field issue(s)", ScanRow.From(red.Outcome).Traceability);
    }

    [PostgresFact]
    public async Task A_lost_answer_to_a_camera_line_is_replayed_with_identical_content_and_dispatched_once()
    {
        var losing = new LosingHandler(
            request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/scan-events", StringComparison.Ordinal),
            losses: 1);
        var station = Station(losing);
        await RunningAsync(station);
        var before = await backend.CountsAsync();

        var red = await LineAsync(station, "OCR=SYN-G-LOST;Score=40;Count=12;SAP=00114503;Flag");

        var after = await backend.CountsAsync();
        Assert.Equal(1, losing.Lost);
        Assert.Equal(ScanStatus.Red, red.Outcome.Status);
        Assert.True(red.Outcome.Response!.Replayed);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal(before["scan_history"] + 1, after["scan_history"]);
        Assert.Equal(before["event_receipts"] + 1, after["event_receipts"]);
        Assert.Equal(before["batch_field_catalog"] + 1, after["batch_field_catalog"]);
    }

    [PostgresFact]
    public async Task With_history_off_nothing_optional_is_kept_and_the_operator_is_told_so()
    {
        var station = Station();
        var batch = await RunningAsync(station);
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });

        var result = await LineAsync(station, "OCR=SYN-G-OFF;Score=40;Count=12;SAP=00114503;Flag");

        Assert.Equal(ScanStatus.Red, result.Outcome.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        var stored = await backend.GetAsync($"{Fake}/scan-events/{result.Scan.Observation.SourceEventId}");
        Assert.False(stored.GetProperty("traceability_recorded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, stored.GetProperty("camera_fields").ValueKind);
        Assert.Equal(JsonValueKind.Null, stored.GetProperty("camera_field_issues").ValueKind);
        Assert.Empty(await ColumnsAsync(batch));
        var counts = await backend.CountsAsync();
        Assert.Equal(0, counts["scan_history"]);
        Assert.Equal(1, counts["reject_requests"]);
        Assert.Contains(ScanRow.NotRecordedWhileHistoryOff, ScanRow.From(result.Outcome).Traceability);
    }

    [PostgresFact]
    public async Task Sols_counterexample_an_unpaired_surrogate_in_sap_is_red_from_the_backend_and_dispatched_once()
    {
        // P1-3: limits 50 / 12; Score 1 is LOW_SCORE. The SAP value is a real U+D800 code unit.
        var station = Station();
        await RunningAsync(station);
        var line = "OCR=SYN-CRITICAL-RED;Score=1;Count=12;SAP=" + '\uD800';
        Assert.Contains(line, c => char.IsSurrogate(c));

        var result = await LineAsync(station, line);

        Assert.Equal(ScanStatus.Red, result.Outcome.Status);
        Assert.False(result.Outcome.ProtocolFault);
        Assert.Equal(["LOW_SCORE"], result.Outcome.Response!.Reasons.Select(ScanRow.ReasonText));
        Assert.Equal(DispatchStatus.Dispatched, result.Outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        var stored = await backend.GetAsync($"{Fake}/scan-events/{result.Scan.Observation.SourceEventId}");
        Assert.Equal("RED", stored.GetProperty("result").GetString());
        Assert.Equal("DISPATCHED", stored.GetProperty("reject_request").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, stored.GetProperty("camera_fields").ValueKind);
        Assert.Equal(
            """[{"position":4,"name":"SAP","code":"VALUE_INVALID_ENCODING"}]""",
            JsonSerializer.Serialize(stored.GetProperty("camera_field_issues")));
        Assert.Contains("INCOMPLETE TRACEABILITY: 1 Camera field issue(s): position 4 VALUE_INVALID_ENCODING (SAP).",
            ScanRow.From(result.Outcome).Traceability);
    }

    [PostgresFact]
    public async Task A_core_fault_line_reaches_nothing_and_plain_scans_still_work()
    {
        var station = Station();
        await RunningAsync(station);
        var before = await backend.CountsAsync();

        var fault = station.Console.EmitFrame("OCR=SYN-G-F;Score=abc;Count=12;SAP=1");
        var plain = station.Console.Emit("SYN-G-PLAIN", 90m, 12);
        var result = await station.Console.ProcessAsync(plain!, None);

        Assert.NotNull(fault?.Fault);
        Assert.Equal(ScanStatus.Pass, result.Outcome.Status);
        var after = await backend.CountsAsync();
        Assert.Equal(before["event_receipts"] + 1, after["event_receipts"]);
        Assert.Equal(before["batch_field_catalog"], after["batch_field_catalog"]);
    }
}
