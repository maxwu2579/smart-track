using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The History tab's ClientCore part against the real backend in another process and the
/// guarded test PostgreSQL (Phase 1.1G-M3-2). Scans are made through the Console with the
/// FakeCamera and FakePLC; History is then read through FakeScanApiClient and HistoryBrowser,
/// exactly as the tab reads it. The database is emptied before each test.
/// </summary>
[Collection(BackendCollection.Name)]
public class HistoryIntegrationTests(BackendProcess backend) : IAsyncLifetime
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

    private FakeStation Station() => FakeStation.Over(new SocketsHttpHandler(), baseAddress: backend.BaseAddress);

    /// <summary>F1 with P-A (50 / 12) and B1, created through the client; P-A and B1 selected, not started.</summary>
    private static async Task<(Guid Factory, Guid Product, Guid Batch)> ConfiguredAsync(FakeStation station)
    {
        Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await station.Editor.CreateFactoryAsync("F1", "Synthetic factory 1", None)).Ok);
        Assert.True((await station.Editor.CreateProductAsync("P-A", "Synthetic A", None)).Ok);
        var product = station.Console.Products.Single(p => p.Code == "P-A").Id;
        Assert.True((await station.Editor.SaveLimitsAsync(product, "50", "12", None)).Ok);
        Assert.True((await station.Editor.CreateBatchAsync("B1", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        var batch = station.Console.Batches.Single(b => b.Code == "B1").Id;
        Assert.True(station.Console.SelectBatch(batch).Ok);
        return (station.Console.Factory!.Id, product, batch);
    }

    private static async Task StartAsync(FakeStation station)
    {
        Assert.True(station.Console.LockBatch().Ok);
        var started = await station.Console.StartAsync(None);
        Assert.True(started.Ok, started.Message);
    }

    private static async Task<ConsoleScanResult> LineAsync(FakeStation station, string line)
    {
        var emission = station.Console.EmitFrame(line);
        Assert.NotNull(emission?.Scan);
        return await station.Console.ProcessAsync(emission.Scan, None);
    }

    private static HistoryBrowser Browser(FakeStation station) => new(station.Api.GetHistoryAsync);

    [PostgresFact]
    public async Task A_batch_view_shows_recorded_values_with_pinned_camera_and_fixed_columns_newest_first()
    {
        var station = Station();
        var (_, _, batch) = await ConfiguredAsync(station);
        Assert.True((await station.FixedFields.CreateAsync("BATCH", batch, "Line", "A", None)).Ok);
        await StartAsync(station);
        var pass = await LineAsync(station, "OCR=00114503;Score=85.50;Count=12;Brand=FromCamera;SAP=00114503");
        var red = await LineAsync(station, "OCR=SYN-H-RED;Score=1;Count=12");
        var noRead = await LineAsync(station, "OCR=;Score=0;Count=0");
        var browser = Browser(station);

        await browser.LoadFirstAsync(new HistoryQuery { BatchId = batch }, None);

        Assert.Equal(HistoryState.Loaded, browser.State);
        Assert.Equal(HistoryViewKind.Batch, browser.View);
        Assert.Equal(["CAMERA: Brand", "CAMERA: SAP", "FIXED: Line"], browser.Columns.Select(HistoryPresentation.Header));
        var rows = browser.Rows;
        Assert.Equal(
            [noRead.Scan.Observation.SourceEventId, red.Scan.Observation.SourceEventId, pass.Scan.Observation.SourceEventId],
            rows.Select(r => r.SourceEventId));
        var first = rows[2];
        Assert.Equal(("00114503", "85.50", "50", 12), (first.Barcode, first.CameraScore, first.ScoreThreshold, first.ExpectedCameraCount));
        // The History tab shows the same text.
        Assert.Equal(("00114503", "85.50", "50"), (HistoryPresentation.Cells(first)[5], HistoryPresentation.Cells(first)[6], HistoryPresentation.Cells(first)[8]));
        Assert.Equal(["FromCamera", "00114503", "A"], first.ColumnValues.Select(HistoryPresentation.Cell));
        Assert.Equal(ScanResult.Red, rows[1].Result);
        Assert.Equal([RedReason.LowScore], rows[1].Reasons);
        Assert.Equal(RejectState.Dispatched, rows[1].RejectRequestState);
        Assert.Contains("not a confirmed physical rejection", HistoryPresentation.Cells(rows[1])[12]);
        Assert.Equal([HistoryPresentation.Missing, HistoryPresentation.Missing, "A"], rows[1].ColumnValues.Select(HistoryPresentation.Cell));
        Assert.Equal((ScanResult.NoRead, "", (RejectState?)RejectState.Dispatched), (rows[0].Result, rows[0].Barcode, rows[0].RejectRequestState));
        Assert.Equal(2, station.Plc.InvocationCount); // the RED and the NO_READ
    }

    [PostgresFact]
    public async Task Without_a_batch_the_page_has_no_field_columns_and_every_value_is_labelled()
    {
        var station = Station();
        var (factory, _, _) = await ConfiguredAsync(station);
        Assert.True((await station.FixedFields.CreateAsync("FACTORY", factory, "Country", "Malaysia", None)).Ok);
        await StartAsync(station);
        await LineAsync(station, "OCR=SYN-H-ALL;Score=90;Count=12;Brand=FromCamera");
        var browser = Browser(station);

        await browser.LoadFirstAsync(new HistoryQuery(), None);

        Assert.Equal(HistoryViewKind.All, browser.View);
        Assert.Empty(browser.Columns);
        var cells = HistoryPresentation.Cells(Assert.Single(browser.Rows));
        Assert.Equal("CAMERA: Brand=FromCamera | FIXED: Country=Malaysia", cells[^1]);
        Assert.Equal("F1", cells[2]);
    }

    [PostgresFact]
    public async Task Paging_returns_every_scan_once_newest_first_and_a_newer_scan_only_after_refresh()
    {
        var station = Station();
        await ConfiguredAsync(station);
        await StartAsync(station);
        for (var n = 0; n < 5; n++)
        {
            await LineAsync(station, $"OCR=SYN-H-P{n};Score=90;Count=12");
        }

        var browser = Browser(station);
        await browser.LoadFirstAsync(new HistoryQuery { PageSize = 2 }, None);
        await LineAsync(station, "OCR=SYN-H-NEWER;Score=90;Count=12");
        while (browser.CanLoadMore)
        {
            await browser.LoadMoreAsync(None);
        }

        var barcodes = browser.Rows.Select(r => r.Barcode).ToList();
        Assert.Equal(["SYN-H-P4", "SYN-H-P3", "SYN-H-P2", "SYN-H-P1", "SYN-H-P0"], barcodes);
        Assert.Equal(HistoryState.Loaded, browser.State);
        await browser.RefreshAsync(None);
        Assert.Equal("SYN-H-NEWER", browser.Rows[0].Barcode);
    }

    [PostgresFact]
    public async Task The_barcode_filter_is_exact_case_sensitive_and_keeps_leading_zeros()
    {
        var station = Station();
        await ConfiguredAsync(station);
        await StartAsync(station);
        await LineAsync(station, "OCR=00114503;Score=90;Count=12");
        await LineAsync(station, "OCR=SYN-H-Case;Score=90;Count=12");
        var browser = Browser(station);

        async Task<List<string>> Find(string barcode)
        {
            await browser.LoadFirstAsync(new HistoryQuery { Barcode = barcode }, None);
            Assert.Equal(HistoryState.Loaded, browser.State);
            return [.. browser.Rows.Select(r => r.Barcode)];
        }

        Assert.Equal(["00114503"], await Find("00114503"));
        Assert.Empty(await Find("114503"));
        Assert.Equal(["SYN-H-Case"], await Find("SYN-H-Case"));
        Assert.Empty(await Find("syn-h-case"));
        Assert.Empty(await Find(" 00114503"));
    }

    [PostgresFact]
    public async Task A_scan_recorded_while_history_is_off_is_never_listed_and_its_reject_still_happened()
    {
        var station = Station();
        await ConfiguredAsync(station);
        await StartAsync(station);
        await LineAsync(station, "OCR=SYN-H-ON;Score=90;Count=12");
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });
        var off = await LineAsync(station, "OCR=SYN-H-OFF;Score=1;Count=12");
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = true });
        var browser = Browser(station);

        await browser.LoadFirstAsync(new HistoryQuery(), None);

        Assert.Equal(["SYN-H-ON"], browser.Rows.Select(r => r.Barcode));
        Assert.Equal(DispatchStatus.Dispatched, off.Outcome.Dispatch.Status);
        await browser.LoadFirstAsync(new HistoryQuery { Barcode = "SYN-H-OFF" }, None);
        Assert.Contains("never listed", browser.Message);
    }

    [PostgresFact]
    public async Task Older_scans_keep_the_threshold_they_were_judged_by_after_the_limits_change()
    {
        var station = Station();
        var (_, product, _) = await ConfiguredAsync(station);
        await StartAsync(station);
        await LineAsync(station, "OCR=SYN-H-V1;Score=55;Count=12");
        Assert.True(station.Console.Stop().Ok);
        Assert.True((await station.Editor.SaveLimitsAsync(product, "60.50", "12", None)).Ok);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        await LineAsync(station, "OCR=SYN-H-V2;Score=55;Count=12");
        var browser = Browser(station);

        await browser.LoadFirstAsync(new HistoryQuery { ProductId = product }, None);

        var byBarcode = browser.Rows.ToDictionary(r => r.Barcode);
        Assert.Equal(("50", 1, ScanResult.Pass), (byBarcode["SYN-H-V1"].ScoreThreshold, byBarcode["SYN-H-V1"].ProfileVersionNumber, byBarcode["SYN-H-V1"].Result));
        Assert.Equal(("60.50", 2, ScanResult.Red), (byBarcode["SYN-H-V2"].ScoreThreshold, byBarcode["SYN-H-V2"].ProfileVersionNumber, byBarcode["SYN-H-V2"].Result));
    }

    /// <summary>
    /// The decimal scale survives the whole round trip: Camera line, client, wire, backend, database,
    /// History API, History tab text. Before the M3-2 closure fix the client sent JSON numbers and the
    /// backend read 85.50 as 85.5; the client now sends <c>"85.50"</c> / <c>"60.50"</c> as strings.
    /// </summary>
    [PostgresFact]
    public async Task Score_and_threshold_keep_their_decimal_scale_end_to_end()
    {
        var station = Station();
        var (_, product, _) = await ConfiguredAsync(station);
        Assert.True((await station.Editor.SaveLimitsAsync(product, "60.50", "12", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        await StartAsync(station);
        await LineAsync(station, "OCR=SYN-H-SCALE;Score=85.50;Count=12");
        var browser = Browser(station);

        await browser.LoadFirstAsync(new HistoryQuery { ProductId = product }, None);

        var row = Assert.Single(browser.Rows);
        Assert.Equal(("85.50", "60.50"), (row.CameraScore, row.ScoreThreshold));
    }

    [PostgresFact]
    public async Task Integers_and_other_scales_round_trip_exactly_and_evaluation_is_unchanged()
    {
        var station = Station();
        var (_, product, _) = await ConfiguredAsync(station);  // threshold "50"
        await StartAsync(station);
        foreach (var score in new[] { "90", "50.0", "49.9999", "0.0001", "50" })
        {
            await LineAsync(station, $"OCR=SYN-H-S{score};Score={score};Count=12");
        }

        var browser = Browser(station);
        await browser.LoadFirstAsync(new HistoryQuery { ProductId = product }, None);

        var byBarcode = browser.Rows.ToDictionary(r => r.Barcode);
        Assert.Equal(["90", "50.0", "49.9999", "0.0001", "50"],
            new[] { "90", "50.0", "49.9999", "0.0001", "50" }.Select(s => byBarcode[$"SYN-H-S{s}"].CameraScore));
        // Comparison by value, as before: 50 and 50.0 meet a threshold of 50; 49.9999 does not.
        Assert.Equal([ScanResult.Pass, ScanResult.Pass, ScanResult.Red, ScanResult.Red, ScanResult.Pass],
            new[] { "90", "50.0", "49.9999", "0.0001", "50" }.Select(s => byBarcode[$"SYN-H-S{s}"].Result));
        Assert.All(browser.Rows, row => Assert.Equal("50", row.ScoreThreshold));
    }

    [PostgresFact]
    public async Task An_event_first_recorded_in_the_old_number_form_replays_from_the_new_string_form_unchanged()
    {
        var station = Station();
        var (_, product, batch) = await ConfiguredAsync(station);
        var captured = new DateTimeOffset(2026, 10, 16, 1, 2, 3, TimeSpan.Zero).AddTicks(4560);
        var eventId = Guid.NewGuid();
        // The old client form: camera_score as a JSON number (stored without its trailing zero).
        var first = await backend.PostAsync($"{Fake}/scan-events", new
        {
            source_event_id = eventId, product_id = product, batch_id = batch, barcode = "SYN-H-REPLAY",
            camera_score = 85.50m, camera_count = 12, captured_at = captured,
        });
        // The same event again, now from the client, which sends "85.50" as a string.
        var observation = new ScanObservation(eventId, product, batch, "SYN-H-REPLAY", 85.50m, 12, captured);

        var again = await station.Api.SubmitScanAsync(observation, None);

        Assert.False(first.GetProperty("replayed").GetBoolean());
        Assert.True(again.IsConfirmed, again.Message);
        Assert.True(again.Value!.Replayed);  // same fingerprint: decimals are compared by value
        Assert.Equal("PASS", first.GetProperty("result").GetString());
        Assert.Equal(ScanResult.Pass, again.Value.Result);
        var browser = Browser(station);
        await browser.LoadFirstAsync(new HistoryQuery { Barcode = "SYN-H-REPLAY" }, None);
        // The stored value is left as it was recorded (no rewrite of earlier History).
        Assert.Equal("85.5", Assert.Single(browser.Rows).CameraScore);
    }

    [PostgresFact]
    public async Task Invalid_filters_and_an_unknown_batch_are_shown_as_refusals_without_rows()
    {
        var station = Station();
        await ConfiguredAsync(station);
        var browser = Browser(station);

        await browser.LoadFirstAsync(new HistoryQuery { BatchId = Guid.NewGuid() }, None);
        var unknownBatch = (browser.State, browser.Message);
        var huge = new HistoryQuery
        {
            RecordedFrom = new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero),
            RecordedTo = new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero),
        };
        await browser.LoadFirstAsync(huge, None);

        Assert.Equal(HistoryState.Failed, unknownBatch.State);
        Assert.Contains("no longer exists", unknownBatch.Message);
        Assert.Equal(HistoryState.Loaded, browser.State);  // the widest legitimate UTC range is accepted
        Assert.Empty(browser.Rows);
    }

    // --- Excel export (Phase 1.1G-M3-3B) -----------------------------------------------------

    private HistoryExportClient Exporter() => new(
        new HttpClient(new SocketsHttpHandler()) { BaseAddress = backend.BaseAddress, Timeout = TimeSpan.FromSeconds(180) },
        Microsoft.Extensions.Options.Options.Create(new Configuration.ClientOptions
        {
            Environment = "Test", ApiBaseUrl = backend.BaseAddress.ToString(), FakeScanEnabled = true, HistoryExportTimeoutSeconds = 180,
        }),
        new BackendLink(TimeProvider.System),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<HistoryExportClient>.Instance);

    private static string SheetXml(string path)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }

    [PostgresFact]
    public async Task The_excel_export_holds_every_scan_of_the_applied_search_not_only_the_page_read()
    {
        var station = Station();
        var (_, product, batch) = await ConfiguredAsync(station);
        Assert.True((await station.Editor.SaveLimitsAsync(product, "60.50", "12", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        await StartAsync(station);
        await LineAsync(station, "OCR=00114503;Score=85.50;Count=12;SAP=00114503");
        await LineAsync(station, "OCR=SYN-X-2;Score=90;Count=12;SAP=7");
        await LineAsync(station, "OCR=SYN-X-3;Score=1;Count=12;SAP=8");
        var browser = Browser(station);
        await browser.LoadFirstAsync(new HistoryQuery { BatchId = batch, PageSize = 1 }, None);
        Assert.Single(browser.Rows);
        Assert.True(browser.HasMore);
        var folder = Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", "export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var destination = Path.Combine(folder, "history.xlsx");

            var result = await Exporter().ExportAsync(browser.Query!, destination, None);

            Assert.True(result.Saved, result.Message);
            Assert.Equal(3, result.Rows);
            Assert.Equal(new FileInfo(destination).Length, result.Bytes);
            var sheet = SheetXml(destination);
            Assert.Contains("<t>CAMERA: SAP</t>", sheet, StringComparison.Ordinal);
            Assert.Contains("<t>00114503</t>", sheet, StringComparison.Ordinal);
            Assert.Contains("<t>85.50</t>", sheet, StringComparison.Ordinal);
            Assert.Contains("<t>60.50</t>", sheet, StringComparison.Ordinal);
            Assert.DoesNotContain("<f>", sheet, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(folder, "*.partial"));
            // The Barcode filter of a search exports exactly that scan.
            var exact = await Exporter().ExportAsync(new HistoryQuery { Barcode = "00114503" }, Path.Combine(folder, "exact.xlsx"), None);
            Assert.Equal(1, exact.Rows);
            var none = await Exporter().ExportAsync(new HistoryQuery { Barcode = "114503" }, Path.Combine(folder, "none.xlsx"), None);
            Assert.Equal((true, 0L), (none.Saved, none.Rows!.Value));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [PostgresFact]
    public async Task Fake_scan_to_history_and_excel_flow_keeps_decisions_audit_and_dispatch_aligned()
    {
        var station = Station();
        var (_, product, batch) = await ConfiguredAsync(station);
        Assert.True((await station.Editor.SaveLimitsAsync(product, "60.50", "12", None)).Ok);
        Assert.True((await station.Console.SelectProductAsync(product, None)).Ok);
        Assert.True(station.Console.SelectBatch(batch).Ok);
        Assert.True((await station.FixedFields.CreateAsync("BATCH", batch, "Line", "A", None)).Ok);
        await StartAsync(station);

        // One ClientCore Console session: FakeCamera -> Backend decisions -> FakePLC.
        var pass = await LineAsync(station, "OCR=00114503;Score=85.50;Count=12;SAP=00114503");
        var lowScore = await LineAsync(station, "OCR=SYN-M34-LOW;Score=1;Count=12");
        var shortCount = await LineAsync(station, "OCR=SYN-M34-SHORT;Score=85.50;Count=11");
        var multipleRed = await LineAsync(station, "OCR=00114503;Score=1;Count=11");
        var noRead = await LineAsync(station, "OCR=;Score=0;Count=0");

        Assert.Equal(ScanStatus.Pass, pass.Outcome.Status);
        Assert.Equal((60.50m, 12), (pass.Outcome.Response!.MinCameraScore, pass.Outcome.Response.ExpectedCameraCount));
        Assert.Equal([RedReason.LowScore], lowScore.Outcome.Response!.Reasons);
        Assert.Equal([RedReason.CountTooShort], shortCount.Outcome.Response!.Reasons);
        Assert.Equal(
            [RedReason.Duplicate, RedReason.LowScore, RedReason.CountTooShort],
            multipleRed.Outcome.Response!.Reasons);
        Assert.Equal(ScanStatus.NoRead, noRead.Outcome.Status);
        Assert.Equal(DispatchStatus.Dispatched, noRead.Outcome.Dispatch.Status); // a NO_READ is rejected
        Assert.Equal(4, station.Plc.InvocationCount);

        // History OFF keeps the required decision/Reject/Barcode state, but no optional row.
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });
        var historyOffRed = await LineAsync(station, "OCR=SYN-M34-OFF;Score=1;Count=12");
        var whileOff = await backend.CountsAsync();
        var offReceipt = await backend.GetAsync($"{Fake}/scan-events/{historyOffRed.Scan.Observation.SourceEventId}");
        Assert.Equal(ScanStatus.Red, historyOffRed.Outcome.Status);
        Assert.False(historyOffRed.Outcome.Response!.HistoryRecorded);
        Assert.Equal("DISPATCHED", offReceipt.GetProperty("reject_request").GetProperty("state").GetString());
        Assert.Equal((5, 6, 6), (whileOff["scan_history"], whileOff["event_receipts"], whileOff["scan_decisions"]));
        Assert.Equal(4, whileOff["global_barcodes"]);
        Assert.Equal(5, whileOff["reject_requests"]); // with the NO_READ's
        Assert.Equal(5, station.Plc.InvocationCount);

        await backend.PutAsync($"{Fake}/history-setting", new { enabled = true });
        // History OFF did not release its global key; a new event is a separate DUPLICATE Reject.
        var duplicateAfterOff = await LineAsync(station, "OCR=SYN-M34-OFF;Score=90;Count=12");
        Assert.Equal([RedReason.Duplicate], duplicateAfterOff.Outcome.Response!.Reasons);
        Assert.Equal(DispatchStatus.Dispatched, duplicateAfterOff.Outcome.Dispatch.Status);
        Assert.Equal(6, station.Plc.InvocationCount);

        // Replaying a completed RED is read-only and cannot call FakePLC or insert history again.
        var replay = await station.Processor.ProcessAsync(historyOffRed.Scan.Observation, None);
        Assert.True(replay.Response!.Replayed);
        Assert.Equal(DispatchStatus.NotDispatchedReplay, replay.Dispatch.Status);
        Assert.Equal(6, station.Plc.InvocationCount);

        var counts = await backend.CountsAsync();
        Assert.Equal((7, 7, 6, 6, 4), (
            counts["event_receipts"], counts["scan_decisions"], counts["scan_history"],
            counts["reject_requests"], counts["global_barcodes"]));

        foreach (var red in new[] { lowScore, shortCount, multipleRed, historyOffRed, duplicateAfterOff })
        {
            var stored = await backend.GetAsync($"{Fake}/scan-events/{red.Scan.Observation.SourceEventId}");
            Assert.Equal("RED", stored.GetProperty("result").GetString());
            Assert.Equal("DISPATCHED", stored.GetProperty("reject_request").GetProperty("state").GetString());
        }

        var browser = Browser(station);
        await browser.LoadFirstAsync(new HistoryQuery { BatchId = batch, PageSize = 1 }, None);
        Assert.Single(browser.Rows);
        Assert.True(browser.HasMore);
        while (browser.CanLoadMore)
        {
            await browser.LoadMoreAsync(None);
        }

        Assert.Equal(6, browser.Rows.Count);
        var byEvent = browser.Rows.ToDictionary(row => row.SourceEventId);
        Assert.DoesNotContain(historyOffRed.Scan.Observation.SourceEventId, byEvent.Keys);
        var passHistory = byEvent[pass.Scan.Observation.SourceEventId];
        Assert.Equal(("00114503", "85.50", "60.50", 12),
            (passHistory.Barcode, passHistory.CameraScore, passHistory.ScoreThreshold, passHistory.ExpectedCameraCount));
        Assert.Equal(["00114503", "A"], passHistory.ColumnValues.Select(HistoryPresentation.Cell));
        Assert.Equal(ScanResult.NoRead, byEvent[noRead.Scan.Observation.SourceEventId].Result);

        var folder = Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", "m34-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var destination = Path.Combine(folder, "history.xlsx");
            var exported = await Exporter().ExportAsync(browser.Query!, destination, None);

            Assert.True(exported.Saved, exported.Message);
            Assert.Equal(6, exported.Rows);
            var sheet = SheetXml(destination);
            Assert.Contains("CAMERA: SAP", sheet, StringComparison.Ordinal);
            Assert.Contains("FIXED: Line", sheet, StringComparison.Ordinal);
            Assert.Contains("00114503", sheet, StringComparison.Ordinal);
            Assert.Contains("85.50", sheet, StringComparison.Ordinal);
            Assert.Contains("60.50", sheet, StringComparison.Ordinal);
            Assert.Contains("COUNT_TOO_SHORT", sheet, StringComparison.Ordinal);
            Assert.Contains("LOW_SCORE", sheet, StringComparison.Ordinal);
            Assert.Contains("DUPLICATE", sheet, StringComparison.Ordinal);
            Assert.DoesNotContain(historyOffRed.Scan.Observation.SourceEventId.ToString(), sheet, StringComparison.Ordinal);
            Assert.Contains(duplicateAfterOff.Scan.Observation.SourceEventId.ToString(), sheet, StringComparison.Ordinal);
            Assert.DoesNotContain("<f>", sheet, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [PostgresFact]
    public async Task An_excel_export_of_an_unknown_batch_is_refused_and_the_chosen_file_is_kept()
    {
        var station = Station();
        await ConfiguredAsync(station);
        var folder = Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", "export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var destination = Path.Combine(folder, "history.xlsx");
            await File.WriteAllTextAsync(destination, "previous");

            var result = await Exporter().ExportAsync(new HistoryQuery { BatchId = Guid.NewGuid() }, destination, None);

            Assert.Equal((HistoryExportOutcome.Refused, 404), (result.Outcome, result.StatusCode));
            Assert.Contains("no longer exists", result.Message, StringComparison.Ordinal);
            Assert.Equal("previous", await File.ReadAllTextAsync(destination));
            Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
