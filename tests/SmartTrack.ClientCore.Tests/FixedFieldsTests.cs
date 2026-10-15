using System.Net;
using System.Text.Json.Nodes;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Operator fixed fields in the client (Phase 1.1G-M2), without a real backend:
/// the local RUNNING restriction (D9), the response gate for the snapshot, and how
/// the live row labels Camera and Fixed values (D8). The workflow against the real
/// backend is in <see cref="FixedFieldsIntegrationTests"/>.
/// </summary>
public class FixedFieldsTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed class World
    {
        public ConsoleBackend Backend { get; } = new();
        public Guid Product { get; }
        public Guid Batch { get; }

        public World()
        {
            var factory = Backend.AddFactory("F1");
            Product = Backend.AddProduct(factory, "P-A");
            Batch = Backend.AddBatch(factory, "B1");
        }

        public async Task<FakeStation> SelectedAsync()
        {
            var station = FakeStation.Over(Backend);
            Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
            Assert.True((await station.Console.SelectProductAsync(Product, None)).Ok);
            Assert.True(station.Console.SelectBatch(Batch).Ok);
            Assert.True(station.Console.LockBatch().Ok);
            return station;
        }
    }

    private static CustomFieldResponse Field(Guid factory) => new()
    {
        Id = Guid.NewGuid(), FactoryId = factory, Scope = "FACTORY", TargetId = factory, Name = "Brand", Value = "MOTUL",
        Enabled = true, VersionNumber = 1, CreatedAt = DateTimeOffset.UtcNow,
    };

    private static List<SentRequest> FieldWrites(ConsoleBackend backend) =>
        [.. backend.Requests.Where(r => r.Method == HttpMethod.Post && (r.Path.EndsWith("/custom-fields", StringComparison.Ordinal) || r.Path.EndsWith("/versions", StringComparison.Ordinal)))];

    [Fact]
    public async Task While_production_runs_in_this_window_no_fixed_field_change_is_sent()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        Assert.True((await station.Console.StartAsync(None)).Ok);
        var factory = station.Console.Factory!.Id;

        var created = await station.FixedFields.CreateAsync("FACTORY", factory, "Brand", "MOTUL", None);
        var changed = await station.FixedFields.ChangeAsync(Field(factory), "Brand", "CASTROL", true, None);

        Assert.False(created.Ok);
        Assert.False(changed.Ok);
        Assert.Equal(FixedFieldEditor.RunningRefusal, created.Message);
        Assert.Equal(FixedFieldEditor.RunningRefusal, changed.Message);
        Assert.False(station.FixedFields.CanEdit);
        Assert.Empty(FieldWrites(world.Backend));
    }

    [Fact]
    public async Task After_stop_a_change_is_sent_again()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        Assert.True((await station.Console.StartAsync(None)).Ok);
        Assert.True(station.Console.Stop().Ok);

        await station.FixedFields.CreateAsync("FACTORY", station.Console.Factory!.Id, "Brand", "MOTUL", None);

        Assert.True(station.FixedFields.CanEdit);
        Assert.Single(FieldWrites(world.Backend));
    }

    [Fact]
    public async Task Reload_preserves_a_dirty_v1_draft_and_save_uses_v1_so_backend_refuses_it()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var factory = station.Console.Factory!.Id;
        var fieldId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Brand", "MOTUL");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        station.FixedFields.SelectField(fieldId);
        station.FixedFields.UpdateSelectedDraft("Brand", "SHELL", true);

        world.Backend.ChangeCustomFieldExternally(fieldId, "Brand", "CASTROL");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);

        var draft = station.FixedFields.SelectedDraft!;
        Assert.Equal(1, draft.ExpectedVersion);
        Assert.Equal("SHELL", draft.Value);
        Assert.True(draft.IsStale);

        var save = await station.FixedFields.SaveSelectedAsync(enabledOverride: null, None);
        var request = Assert.Single(world.Backend.To(HttpMethod.Post, $"/custom-fields/{fieldId}/versions"));
        Assert.Equal(1, request.Json.GetProperty("expected_version").GetInt32());
        Assert.False(save.Ok);
        Assert.Contains("changed elsewhere", save.Message);
        Assert.Equal("CASTROL", station.FixedFields.Fields.Single().Value);
        Assert.Equal(2, station.FixedFields.Fields.Single().VersionNumber);

        Assert.True(station.FixedFields.DiscardSelectedDraft());
        Assert.Equal(2, station.FixedFields.SelectedDraft!.ExpectedVersion);
        Assert.Equal("CASTROL", station.FixedFields.SelectedDraft.Value);
        Assert.False(station.FixedFields.SelectedDraft.IsDirty);
    }

    [Fact]
    public async Task Clean_reload_rebases_draft_to_v2_and_v2_edit_saves_as_v3()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var factory = station.Console.Factory!.Id;
        var fieldId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Brand", "MOTUL");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        station.FixedFields.SelectField(fieldId);

        world.Backend.ChangeCustomFieldExternally(fieldId, "Brand", "CASTROL");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        Assert.Equal(2, station.FixedFields.SelectedDraft!.ExpectedVersion);
        Assert.Equal("CASTROL", station.FixedFields.SelectedDraft!.Value);
        Assert.False(station.FixedFields.SelectedDraft!.IsStale);

        station.FixedFields.UpdateSelectedDraft("Brand", "SHELL", true);
        var saved = await station.FixedFields.SaveSelectedAsync(enabledOverride: null, None);

        Assert.True(saved.Ok, saved.Message);
        Assert.Equal("SHELL", station.FixedFields.Fields.Single().Value);
        Assert.Equal(3, station.FixedFields.Fields.Single().VersionNumber);
        var request = Assert.Single(world.Backend.To(HttpMethod.Post, $"/custom-fields/{fieldId}/versions"));
        Assert.Equal(2, request.Json.GetProperty("expected_version").GetInt32());
    }

    [Fact]
    public async Task Older_async_reload_cannot_replace_a_new_selection_or_its_draft()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var factory = station.Console.Factory!.Id;
        var firstId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Brand", "MOTUL");
        var secondId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Country", "Malaysia");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        station.FixedFields.SelectField(firstId);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = 0;
        world.Backend.Before = async request =>
        {
            if (request.Is(HttpMethod.Get, "/custom-fields") && Interlocked.CompareExchange(ref delayed, 1, 0) == 0)
            {
                entered.SetResult();
                await release.Task;
            }
        };

        var olderLoad = station.FixedFields.LoadAsync(None);
        await entered.Task;
        station.FixedFields.SelectField(secondId);
        station.FixedFields.UpdateSelectedDraft("Country", "Thailand", true);
        var newerLoad = await station.FixedFields.LoadAsync(None);
        release.SetResult();
        var olderResult = await olderLoad;

        Assert.True(newerLoad.Ok, newerLoad.Message);
        Assert.False(olderResult.Ok);
        Assert.Equal(secondId, station.FixedFields.SelectedFieldId);
        Assert.Equal("Thailand", station.FixedFields.SelectedDraft!.Value);
        Assert.Equal(1, station.FixedFields.SelectedDraft.ExpectedVersion);
    }

    [Fact]
    public async Task Reload_started_before_selecting_an_existing_draft_does_not_rebase_that_selection()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var factory = station.Console.Factory!.Id;
        var firstId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Brand", "MOTUL");
        var secondId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Country", "Malaysia");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        station.FixedFields.SelectField(secondId);
        station.FixedFields.SelectField(firstId);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Backend.Before = async request =>
        {
            if (request.Is(HttpMethod.Get, "/custom-fields"))
            {
                entered.TrySetResult();
                await release.Task;
            }
        };

        var loading = station.FixedFields.LoadAsync(None);
        await entered.Task;
        world.Backend.ChangeCustomFieldExternally(secondId, "Country", "Thailand");
        station.FixedFields.SelectField(secondId);
        release.SetResult();

        Assert.True((await loading).Ok);
        Assert.Equal(2, station.FixedFields.SelectedField!.VersionNumber);
        Assert.Equal(1, station.FixedFields.SelectedDraft!.ExpectedVersion);
        Assert.Equal("Malaysia", station.FixedFields.SelectedDraft.Value);
        Assert.True(station.FixedFields.SelectedDraft.IsStale);
    }

    [Fact]
    public async Task Reload_marks_a_disappeared_record_and_save_does_not_send_a_write()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var factory = station.Console.Factory!.Id;
        var fieldId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Brand", "MOTUL");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        station.FixedFields.SelectField(fieldId);
        station.FixedFields.UpdateSelectedDraft("Brand", "SHELL", true);
        world.Backend.RemoveCustomField(fieldId);

        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        Assert.True(station.FixedFields.SelectedDraft!.IsMissing);
        Assert.True(station.FixedFields.SelectedDraft.IsStale);
        Assert.Null(station.FixedFields.SelectedField);
        Assert.False((await station.FixedFields.SaveSelectedAsync(null, None)).Ok);
        Assert.Empty(world.Backend.To(HttpMethod.Post, $"/custom-fields/{fieldId}/versions"));
    }

    [Fact]
    public async Task Draft_save_remains_refused_while_production_is_running()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        var factory = station.Console.Factory!.Id;
        var fieldId = world.Backend.AddCustomField(factory, "FACTORY", factory, "Brand", "MOTUL");
        Assert.True((await station.FixedFields.LoadAsync(None)).Ok);
        station.FixedFields.SelectField(fieldId);
        station.FixedFields.UpdateSelectedDraft("Brand", "CASTROL", true);
        Assert.True((await station.Console.StartAsync(None)).Ok);

        var result = await station.FixedFields.SaveSelectedAsync(null, None);

        Assert.False(result.Ok);
        Assert.Equal(FixedFieldEditor.RunningRefusal, result.Message);
        Assert.Empty(world.Backend.To(HttpMethod.Post, $"/custom-fields/{fieldId}/versions"));
    }

    [Fact]
    public async Task An_unanswered_create_is_reported_as_not_known_and_nothing_is_shown_as_saved()
    {
        var world = new World();
        var station = await world.SelectedAsync();
        // The backend becomes unreachable: the create gets no answer (unknown outcome) and the
        // list cannot be read again, so the editor must show nothing as confirmed.
        world.Backend.Offline = true;

        var created = await station.FixedFields.CreateAsync("FACTORY", station.Console.Factory!.Id, "Brand", "MOTUL", None);

        Assert.False(created.Ok);
        Assert.Contains("NOT KNOWN whether the fixed field was created", created.Message);
        Assert.Contains("not sent a second time", created.Message);
        Assert.False(station.FixedFields.Confirmed);
        Assert.Empty(station.FixedFields.Fields);
        Assert.Single(FieldWrites(world.Backend));
    }

    // --- the response gate for the fixed-field snapshot ---------------------------------

    public static IEnumerable<object[]> FixedSnapshotProblems =>
    [
        ["fixed_fields: [null]"],
        ["fixed_fields while not recorded"],
        ["uncatalogued_fixed_field_names: [null]"],
    ];

    [Theory]
    [MemberData(nameof(FixedSnapshotProblems))]
    public async Task A_malformed_fixed_snapshot_is_unconfirmed_and_never_dispatched(string problem)
    {
        var handler = new RecordingHandler((request, _) =>
        {
            if (!request.Is(HttpMethod.Post, "/scan-events"))
            {
                return RedBackend()(request, 0);
            }

            var answer = JsonNode.Parse(Scan(request, "RED", "\"LOW_SCORE\"", rejectState: "PENDING", history: problem != "fixed_fields while not recorded"))!;
            var valid = new JsonObject
            {
                ["name"] = "Brand", ["value"] = "MOTUL", ["scope"] = "PRODUCT",
                ["custom_field_id"] = Guid.NewGuid().ToString(), ["version"] = 1,
            };
            switch (problem)
            {
                case "fixed_fields: [null]":
                    answer["fixed_fields"] = new JsonArray(valid, null);
                    break;
                case "fixed_fields while not recorded":
                    answer["fixed_fields"] = new JsonArray(valid);
                    break;
                default:
                    answer["uncatalogued_fixed_field_names"] = new JsonArray((JsonNode?)null);
                    break;
            }

            return Response(HttpStatusCode.Created, answer.ToJsonString());
        });
        var station = FakeStation.Over(handler, retries: 2);
        var observation = station.Camera.EmitScan(new FakeTestContext(Product, Guid.NewGuid()), "SYN-M2-GATE", 40m, 12);

        var outcome = await station.Processor.ProcessAsync(observation, None);

        Assert.Equal(ScanStatus.Unconfirmed, outcome.Status);
        Assert.True(outcome.ProtocolFault);
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-start"));
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-result"));
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task A_valid_fixed_snapshot_is_shown_labelled_apart_from_camera_fields_and_red_is_dispatched_once()
    {
        var handler = new RecordingHandler((request, _) =>
        {
            if (!request.Is(HttpMethod.Post, "/scan-events"))
            {
                return RedBackend()(request, 0);
            }

            var answer = JsonNode.Parse(Scan(request, "RED", "\"LOW_SCORE\"", rejectState: "PENDING"))!;
            answer["fixed_fields"] = new JsonArray(
                new JsonObject { ["name"] = "Brand", ["value"] = "Special", ["scope"] = "BATCH", ["custom_field_id"] = Guid.NewGuid().ToString(), ["version"] = 2 },
                new JsonObject { ["name"] = "Country", ["value"] = "Malaysia", ["scope"] = "FACTORY", ["custom_field_id"] = Guid.NewGuid().ToString(), ["version"] = 1 });
            return Response(HttpStatusCode.Created, answer.ToJsonString());
        });
        var station = FakeStation.Over(handler, retries: 2);
        var observation = station.Camera.EmitFrame(
            new FakeTestContext(Product, Guid.NewGuid()), "OCR=SYN-M2-ROW;Score=40;Count=12;Brand=FromCamera").Observation!;

        var outcome = await station.Processor.ProcessAsync(observation, None);
        var row = ScanRow.From(outcome);

        Assert.Equal(ScanStatus.Red, outcome.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal("Brand=FromCamera", row.Fields);
        Assert.Equal("Brand=Special; Country=Malaysia", row.FixedFields);
        Assert.Equal("CAMERA: Brand=FromCamera | FIXED: Brand=Special; Country=Malaysia", row.TraceabilityColumn());
    }

    private static readonly Guid Product = Guid.Parse("11111111-1111-4111-8111-111111111111");
}
