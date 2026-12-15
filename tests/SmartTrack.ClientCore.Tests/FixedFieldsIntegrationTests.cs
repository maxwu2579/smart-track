using System.Text.Json;
using System.Collections.Concurrent;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Operator fixed fields through the client against the real backend in another
/// process and real PostgreSQL (Phase 1.1G-M2). FakeCamera and FakePLC only; the
/// guarded test database is emptied before each test.
/// </summary>
[Collection(BackendCollection.Name)]
public class FixedFieldsIntegrationTests(BackendProcess backend) : IAsyncLifetime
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

    private sealed class RequestCaptureHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public ConcurrentQueue<SentRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue(new SentRequest(request.Method, request.RequestUri!.PathAndQuery, body));
            return await base.SendAsync(request, cancellationToken);
        }
    }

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

    [PostgresFact]
    public async Task Fields_at_three_scopes_resolve_batch_over_product_over_factory_and_stay_apart_from_camera_fields()
    {
        var station = Station();
        var (factory, product, batch) = await ConfiguredAsync(station);
        var editor = station.FixedFields;
        Assert.True((await editor.CreateAsync("FACTORY", factory, "Country", "Malaysia", None)).Ok);
        Assert.True((await editor.CreateAsync("FACTORY", factory, "Brand", "Company A", None)).Ok);
        Assert.True((await editor.CreateAsync("PRODUCT", product, "Brand", "MOTUL", None)).Ok);
        Assert.True((await editor.CreateAsync("BATCH", batch, "Brand", "Special", None)).Ok);
        Assert.True((await editor.CreateAsync("BATCH", batch, "Line", "A", None)).Ok);
        var duplicate = await editor.CreateAsync("BATCH", batch, "LINE", "B", None);
        var reserved = await editor.CreateAsync("BATCH", batch, "Batch", "B", None);
        var effective = await editor.EffectiveAsync(product, batch, None);
        await StartAsync(station);

        var red = await LineAsync(station, "OCR=SYN-M2-I1;Score=1;Count=12;Brand=FromCamera;SAP=00114503");

        Assert.Equal(5, editor.Fields.Count);
        Assert.True(editor.Confirmed);
        Assert.False(duplicate.Ok);
        Assert.Contains("409", duplicate.Message);
        Assert.False(reserved.Ok);
        Assert.Equal(["Brand=Special", "Country=Malaysia", "Line=A"], effective.Value!.Items.Select(f => $"{f.Name}={f.Value}"));
        Assert.Equal(ScanStatus.Red, red.Outcome.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        var row = ScanRow.From(red.Outcome);
        Assert.Equal("CAMERA: Brand=FromCamera; SAP=00114503 | FIXED: Brand=Special; Country=Malaysia; Line=A", row.TraceabilityColumn());
        var stored = await backend.GetAsync($"{Fake}/scan-events/{red.Scan.Observation.SourceEventId}");
        Assert.Equal("FromCamera", stored.GetProperty("camera_fields")[0].GetProperty("value").GetString());
        Assert.Equal(
            ["Brand=Special/BATCH", "Country=Malaysia/FACTORY", "Line=A/BATCH"],
            stored.GetProperty("fixed_fields").EnumerateArray().Select(f =>
                $"{f.GetProperty("name").GetString()}={f.GetProperty("value").GetString()}/{f.GetProperty("scope").GetString()}"));
        var catalogue = (await backend.GetAsync($"api/v1/batches/{batch}/fields")).GetProperty("items").EnumerateArray()
            .Select(i => $"{i.GetProperty("source").GetString()}:{i.GetProperty("display_name").GetString()}").ToList();
        Assert.Equal(["CAMERA:Brand", "CAMERA:SAP", "FIXED:Brand", "FIXED:Country", "FIXED:Line"], catalogue);
    }

    [PostgresFact]
    public async Task A_change_after_a_scan_applies_to_later_scans_only_and_the_console_blocks_edits_while_running()
    {
        var station = Station();
        var (_, product, _) = await ConfiguredAsync(station);
        Assert.True((await station.FixedFields.CreateAsync("PRODUCT", product, "Brand", "MOTUL", None)).Ok);
        await StartAsync(station);
        var first = await LineAsync(station, "OCR=SYN-M2-I2;Score=90;Count=12");

        var whileRunning = await station.FixedFields.ChangeAsync(station.FixedFields.Fields[0], "Brand", "CASTROL", true, None);
        Assert.True(station.Console.Stop().Ok);
        var renamed = await station.FixedFields.ChangeAsync(station.FixedFields.Fields[0], "Marque", "CASTROL", true, None);
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var second = await LineAsync(station, "OCR=SYN-M2-I3;Score=90;Count=12");
        var firstAgain = await backend.GetAsync($"{Fake}/scan-events/{first.Scan.Observation.SourceEventId}");

        Assert.False(whileRunning.Ok);
        Assert.Equal(FixedFieldEditor.RunningRefusal, whileRunning.Message);
        Assert.True(renamed.Ok, renamed.Message);
        Assert.Equal("Brand=MOTUL", ScanRow.From(first.Outcome).FixedFields);
        Assert.Equal("Marque=CASTROL", ScanRow.From(second.Outcome).FixedFields);
        // The first scan's stored snapshot is unchanged by the later rename and value change (D10).
        Assert.Equal("Brand", firstAgain.GetProperty("fixed_fields")[0].GetProperty("name").GetString());
        Assert.Equal("MOTUL", firstAgain.GetProperty("fixed_fields")[0].GetProperty("value").GetString());
        Assert.Equal(1, firstAgain.GetProperty("fixed_fields")[0].GetProperty("version").GetInt32());
    }

    [PostgresFact]
    public async Task A_stale_change_from_another_window_is_refused_and_the_list_is_read_again()
    {
        var first = Station();
        var (_, product, _) = await ConfiguredAsync(first);
        Assert.True((await first.FixedFields.CreateAsync("PRODUCT", product, "Brand", "MOTUL", None)).Ok);
        var second = Station();
        Assert.True((await second.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);
        var seenBySecond = second.FixedFields.Fields[0];

        Assert.True((await first.FixedFields.ChangeAsync(first.FixedFields.Fields[0], "Brand", "CASTROL", true, None)).Ok);
        var stale = await second.FixedFields.ChangeAsync(seenBySecond, "Brand", "SHELL", true, None);

        Assert.False(stale.Ok);
        Assert.Contains("changed elsewhere since it was read", stale.Message);
        Assert.Equal("CASTROL", second.FixedFields.Fields[0].Value);
        Assert.Equal(2, second.FixedFields.Fields[0].VersionNumber);
    }

    [PostgresFact]
    public async Task A_dirty_v1_draft_survives_reload_and_uses_v1_for_the_stale_write()
    {
        var first = Station();
        var (factory, _, _) = await ConfiguredAsync(first);
        Assert.True((await first.FixedFields.CreateAsync("FACTORY", factory, "Brand", "MOTUL", None)).Ok);

        var second = Station();
        Assert.True((await second.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);
        var original = Assert.Single(second.FixedFields.Fields);
        second.FixedFields.SelectField(original.Id);
        second.FixedFields.UpdateSelectedDraft("Brand", "SHELL", true);

        Assert.True((await first.FixedFields.ChangeAsync(original, "Brand", "CASTROL", true, None)).Ok);
        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);

        var draft = second.FixedFields.SelectedDraft!;
        Assert.Equal(original.Id, draft.FieldId);
        Assert.Equal(1, draft.ExpectedVersion);
        Assert.Equal("SHELL", draft.Value);
        Assert.True(draft.IsStale);
        var save = await second.FixedFields.SaveSelectedAsync(null, None);

        Assert.False(save.Ok);
        Assert.Contains("changed elsewhere", save.Message);
        var current = await backend.GetAsync($"api/v1/factories/{factory}/custom-fields");
        Assert.Equal(2, current[0].GetProperty("version_number").GetInt32());
        Assert.Equal("CASTROL", current[0].GetProperty("value").GetString());
    }

    [PostgresFact]
    public async Task A_clean_draft_reloads_the_confirmed_v2_values_before_a_successful_v3_edit()
    {
        var first = Station();
        var (factory, _, _) = await ConfiguredAsync(first);
        Assert.True((await first.FixedFields.CreateAsync("FACTORY", factory, "Brand", "MOTUL", None)).Ok);

        var second = Station();
        Assert.True((await second.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);
        var original = Assert.Single(second.FixedFields.Fields);
        second.FixedFields.SelectField(original.Id);
        Assert.True((await first.FixedFields.ChangeAsync(original, "Brand", "CASTROL", true, None)).Ok);

        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);
        Assert.Equal(2, second.FixedFields.SelectedDraft!.ExpectedVersion);
        Assert.Equal("CASTROL", second.FixedFields.SelectedDraft!.Value);
        Assert.False(second.FixedFields.SelectedDraft.IsStale);
        second.FixedFields.UpdateSelectedDraft("Brand", "SHELL", true);

        var save = await second.FixedFields.SaveSelectedAsync(null, None);
        Assert.True(save.Ok, save.Message);
        var current = await backend.GetAsync($"api/v1/factories/{factory}/custom-fields");
        Assert.Equal(3, current[0].GetProperty("version_number").GetInt32());
        Assert.Equal("SHELL", current[0].GetProperty("value").GetString());
    }

    [PostgresFact]
    public async Task Reload_then_save_with_no_local_edits_cannot_restore_the_old_v1_value()
    {
        var first = Station();
        var (factory, _, _) = await ConfiguredAsync(first);
        Assert.True((await first.FixedFields.CreateAsync("FACTORY", factory, "Brand", "MOTUL", None)).Ok);

        var capture = new RequestCaptureHandler(new SocketsHttpHandler());
        var second = Station(capture);
        Assert.True((await second.Console.LoadFactoriesAsync(None)).Ok);
        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);
        var original = Assert.Single(second.FixedFields.Fields);
        second.FixedFields.SelectField(original.Id);
        Assert.True((await first.FixedFields.ChangeAsync(original, "Brand", "CASTROL", true, None)).Ok);

        Assert.True((await second.FixedFields.LoadAsync(None)).Ok);
        Assert.Equal(2, second.FixedFields.SelectedDraft!.ExpectedVersion);
        Assert.Equal("CASTROL", second.FixedFields.SelectedDraft!.Value);
        Assert.False(second.FixedFields.SelectedDraft.IsDirty);
        var save = await second.FixedFields.SaveSelectedAsync(null, None);

        Assert.True(save.Ok, save.Message);
        var request = Assert.Single(capture.Requests, request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/versions", StringComparison.Ordinal));
        Assert.Equal(2, request.Json.GetProperty("expected_version").GetInt32());
        Assert.Equal("CASTROL", request.Json.GetProperty("value").GetString());
        var current = await backend.GetAsync($"api/v1/factories/{factory}/custom-fields");
        Assert.Equal(2, current[0].GetProperty("version_number").GetInt32());
        Assert.Equal("CASTROL", current[0].GetProperty("value").GetString());
    }

    [PostgresFact]
    public async Task A_create_whose_answer_is_lost_is_reported_not_known_sent_once_and_the_backend_state_is_shown()
    {
        var losing = new LosingHandler(
            request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/custom-fields", StringComparison.Ordinal),
            losses: 1);
        var station = Station(losing);
        var (factory, _, _) = await ConfiguredAsync(station);

        var created = await station.FixedFields.CreateAsync("FACTORY", factory, "Country", "Malaysia", None);

        Assert.False(created.Ok);
        Assert.Contains("NOT KNOWN whether the fixed field was created", created.Message);
        Assert.Equal(1, losing.Lost);
        // It was stored by the backend; the list now shows the backend's state, read again.
        Assert.True(station.FixedFields.Confirmed);
        Assert.Equal("Country", Assert.Single(station.FixedFields.Fields).Name);
    }

    [PostgresFact]
    public async Task History_off_records_no_fixed_snapshot_and_a_no_read_with_history_on_does()
    {
        var station = Station();
        var (_, _, batch) = await ConfiguredAsync(station);
        Assert.True((await station.FixedFields.CreateAsync("BATCH", batch, "Line", "A", None)).Ok);
        await StartAsync(station);

        var noRead = await LineAsync(station, "OCR=;Score=0;Count=0");
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });
        var off = await LineAsync(station, "OCR=SYN-M2-OFF;Score=1;Count=12");

        Assert.Equal(ScanStatus.NoRead, noRead.Outcome.Status);
        Assert.Equal("Line=A", ScanRow.From(noRead.Outcome).FixedFields);
        Assert.Equal(ScanStatus.Red, off.Outcome.Status);
        Assert.Equal(DispatchStatus.Dispatched, off.Outcome.Dispatch.Status);
        Assert.Null(off.Outcome.Response!.FixedFields);
        Assert.Equal("", ScanRow.From(off.Outcome).FixedFields);
        var counts = await backend.CountsAsync();
        Assert.Equal(1, counts["scan_history"]);
        Assert.Equal(1, counts["custom_fields"]);
        Assert.Equal(2, counts["reject_requests"]); // the RED and the NO_READ
    }

    [PostgresFact]
    public async Task Fixed_fields_survive_a_new_client_and_a_fault_line_records_nothing()
    {
        var station = Station();
        var (factory, _, _) = await ConfiguredAsync(station);
        Assert.True((await station.FixedFields.CreateAsync("FACTORY", factory, "Country", "Malaysia", None)).Ok);
        await StartAsync(station);
        var before = await backend.CountsAsync();

        var fault = station.Console.EmitFrame("OCR=SYN-M2-F;Score=abc;Count=12");
        var restarted = Station();
        Assert.True((await restarted.Console.LoadFactoriesAsync(None)).Ok);
        var loaded = await restarted.FixedFields.LoadAsync(None);

        Assert.NotNull(fault?.Fault);
        Assert.Equal(before["scan_history"], (await backend.CountsAsync())["scan_history"]);
        Assert.True(loaded.Ok);
        Assert.Equal("Country=Malaysia", string.Join(";", restarted.FixedFields.Fields.Select(f => $"{f.Name}={f.Value}")));
    }
}
