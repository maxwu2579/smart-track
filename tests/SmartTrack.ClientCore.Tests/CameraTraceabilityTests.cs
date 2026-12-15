using System.Text.Json;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// A synthetic Camera line through the operator Console (Phase 1.1G-M1): what is
/// sent, what is shown, and that the core scan flow is unchanged. In-memory
/// backend; the same flow against the real backend is in
/// <see cref="CameraTraceabilityIntegrationTests"/>.
/// </summary>
public class CameraTraceabilityTests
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
            Product = Backend.AddProduct(factory, "P-50-12");
            Batch = Backend.AddBatch(factory, "B1");
        }

        public async Task<FakeStation> RunningAsync(FakeStation? station = null)
        {
            station ??= FakeStation.Over(Backend);
            Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
            Assert.True((await station.Console.SelectProductAsync(Product, None)).Ok);
            Assert.True(station.Console.SelectBatch(Batch).Ok);
            Assert.True(station.Console.LockBatch().Ok);
            Assert.True((await station.Console.StartAsync(None)).Ok);
            return station;
        }
    }

    private static List<SentRequest> ScanPosts(ConsoleBackend backend) =>
        [.. backend.Requests.Where(request => request.Is(HttpMethod.Post, "/scan-events"))];

    private static async Task<ConsoleScanResult> LineAsync(FakeStation station, string line)
    {
        var emission = station.Console.EmitFrame(line);
        Assert.NotNull(emission);
        Assert.Null(emission.Fault);
        return await station.Console.ProcessAsync(emission.Scan!, None);
    }

    [Fact]
    public async Task A_camera_line_is_not_emitted_while_production_is_not_running()
    {
        var world = new World();
        var station = FakeStation.Over(world.Backend);

        Assert.Null(station.Console.EmitFrame("OCR=PASS-1;Score=90;Count=12"));
        Assert.Empty(ScanPosts(world.Backend));
    }

    [Fact]
    public async Task A_camera_line_is_submitted_for_the_consoles_product_and_batch_with_its_fields_and_issues()
    {
        var world = new World();
        var station = await world.RunningAsync();

        var result = await LineAsync(station, "OCR=PASS-L1;Score=90;Count=12;SAP=00114503;Batch=999;Model=100 Plus;Flag");

        var body = Assert.Single(ScanPosts(world.Backend)).Json;
        // The Camera's "Batch" is a field; the scan's Batch is the Console's.
        Assert.Equal(world.Batch, body.GetProperty("batch_id").GetGuid());
        Assert.Equal(world.Product, body.GetProperty("product_id").GetGuid());
        Assert.Equal("PASS-L1", body.GetProperty("barcode").GetString());
        Assert.Equal(
            """[{"position":4,"name":"SAP","value":"00114503"},{"position":5,"name":"Batch","value":"999"},{"position":6,"name":"Model","value":"100 Plus"}]""",
            body.GetProperty("camera_fields").GetRawText());
        // The name member is present, null included; never a value.
        Assert.Equal(
            """[{"position":7,"name":null,"code":"SEGMENT_WITHOUT_SEPARATOR"}]""",
            body.GetProperty("camera_field_issues").GetRawText());
        Assert.Equal(ScanStatus.Pass, result.Outcome.Status);
        var row = ScanRow.From(result.Outcome);
        Assert.Equal("SAP=00114503; Batch=999; Model=100 Plus", row.Fields);
        Assert.StartsWith("INCOMPLETE TRACEABILITY: 1 Camera field issue(s): position 7 SEGMENT_WITHOUT_SEPARATOR.", row.Traceability);
        Assert.DoesNotContain("NOT durably recorded", row.Traceability);
    }

    [Fact]
    public async Task A_plain_scan_still_sends_exactly_the_phase_1_1f_body()
    {
        var world = new World();
        var station = await world.RunningAsync();
        var scan = station.Console.Emit("PASS-PLAIN", 90m, 12);

        await station.Console.ProcessAsync(scan!, None);

        var members = Assert.Single(ScanPosts(world.Backend)).Json.EnumerateObject().Select(member => member.Name);
        Assert.Equal(
            ["source_event_id", "product_id", "batch_id", "barcode", "camera_score", "camera_count", "captured_at"],
            members);
    }

    [Fact]
    public async Task A_red_scan_with_malformed_extras_is_red_and_dispatched_exactly_once()
    {
        var world = new World();
        var station = await world.RunningAsync();

        var result = await LineAsync(station, "OCR=RED-L1;Score=40;Count=12;SAP=1;sap=2;S AP=3;Note=a\u0007b");

        Assert.Equal(ScanStatus.Red, result.Outcome.Status);
        Assert.Equal(DispatchStatus.Dispatched, result.Outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Empty(result.Scan.Observation.CameraFields);
        Assert.Equal(4, result.Scan.Observation.CameraFieldIssues.Count);
    }

    [Fact]
    public async Task A_lost_answer_resends_identical_bytes_and_the_red_replay_is_dispatched_once()
    {
        var world = new World();
        var lost = 0;
        world.Backend.After = request =>
            request.Is(HttpMethod.Post, "/scan-events") && Interlocked.Increment(ref lost) == 1
                ? throw new HttpRequestException("synthetic: answer lost after the backend's work")
                : Task.CompletedTask;
        var station = await world.RunningAsync();

        var result = await LineAsync(station, "OCR=RED-L2;Score=40;Count=12;SAP=00114503;Flag");

        var posts = ScanPosts(world.Backend);
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0].Body, posts[1].Body);
        Assert.Equal(ScanStatus.Red, result.Outcome.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Theory]
    [InlineData("OCR=X;Score=8,5;Count=12;SAP=1", CameraFrameFaults.ScoreInvalid)]
    [InlineData("SAP=1;Score=90;Count=12", CameraFrameFaults.CoreMissing)]
    [InlineData("OCR=X;OCR=Y;Score=90;Count=12", CameraFrameFaults.CoreDuplicated)]
    public async Task A_line_whose_core_cannot_be_read_is_a_counted_fault_and_nothing_is_submitted(string line, string code)
    {
        var world = new World();
        var station = await world.RunningAsync();

        var emission = station.Console.EmitFrame(line);

        Assert.NotNull(emission?.Fault);
        Assert.Null(emission.Scan);
        Assert.Contains(code, emission.Fault.Message);
        Assert.DoesNotContain("SAP=1", emission.Fault.Message);
        Assert.Equal(1, station.Console.Counters.Fault);
        Assert.Empty(ScanPosts(world.Backend));
        Assert.Equal("FAULT", ScanRow.From(emission.Fault).StatusText);
    }

    [Fact]
    public async Task With_history_off_the_row_says_the_fields_and_issues_are_not_durably_recorded()
    {
        var world = new World { Backend = { HistoryOff = true } };
        var station = await world.RunningAsync();

        var result = await LineAsync(station, "OCR=PASS-OFF;Score=90;Count=12;SAP=00114503;Flag");

        Assert.Equal(ScanStatus.Pass, result.Outcome.Status);
        var row = ScanRow.From(result.Outcome);
        Assert.Contains(ScanRow.NotRecordedWhileHistoryOff, row.Traceability);
        Assert.Contains("INCOMPLETE TRACEABILITY", row.Traceability);
        Assert.Contains("NOT durably recorded", row.Traceability);
    }

    [Fact]
    public async Task A_plain_scan_with_history_off_shows_no_traceability_warning()
    {
        var world = new World { Backend = { HistoryOff = true } };
        var station = await world.RunningAsync();
        var scan = station.Console.Emit("PASS-OFF-PLAIN", 90m, 12);

        var result = await station.Console.ProcessAsync(scan!, None);

        Assert.Equal("", ScanRow.From(result.Outcome).Traceability);
    }

    // --- the consistency gate ---------------------------------------------------------------

    private static ScanObservation Observation() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "X", 90m, 12, DateTimeOffset.UtcNow)
        {
            CameraFields = [new CameraField(4, "SAP", "00114503")],
            CameraFieldIssues = [new CameraFieldIssue(5, null, CameraFieldIssueCodes.SegmentWithoutSeparator)],
        };

    private static ScanEventResponse Response(ScanObservation observation, bool history, bool recorded,
        IReadOnlyList<CameraFieldView>? fields, IReadOnlyList<CameraFieldIssueView>? issues, IReadOnlyList<string>? uncatalogued = null) =>
        new()
        {
            SourceEventId = observation.SourceEventId,
            Result = ScanResult.Pass,
            Reasons = [],
            BarcodeClaim = BarcodeClaim.FirstOccurrence,
            ProductId = observation.ProductId,
            BatchId = observation.BatchId,
            ProfileVersionId = Guid.NewGuid(),
            MinCameraScore = 50m,
            ExpectedCameraCount = 12,
            HistoryRecorded = history,
            RecordedAt = DateTimeOffset.UtcNow,
            Replayed = false,
            TraceabilityRecorded = recorded,
            CameraFields = fields,
            CameraFieldIssues = issues,
            UncataloguedFieldNames = uncatalogued ?? [],
        };

    private static CameraFieldView Field(int position, string name, string value) => new() { Position = position, Name = name, Value = value };

    private static CameraFieldIssueView Issue(int position, string? name, string code) => new() { Position = position, Name = name, Code = code };

    [Fact]
    public void The_gate_accepts_an_exact_echo_and_a_not_recorded_answer()
    {
        var observation = Observation();
        var echo = Response(observation, true, true, [Field(4, "SAP", "00114503")], [Issue(5, null, "SEGMENT_WITHOUT_SEPARATOR")]);
        var off = Response(observation, false, false, null, null);

        Assert.Null(ScanResponseConsistency.Problem(observation, echo, 201));
        Assert.Null(ScanResponseConsistency.Problem(observation, off, 201));
    }

    [Fact]
    public void The_gate_refuses_any_echo_that_is_not_what_was_sent_and_names_no_value()
    {
        var o = Observation();
        var issues = new[] { Issue(5, null, "SEGMENT_WITHOUT_SEPARATOR") };
        ScanEventResponse[] wrong =
        [
            Response(o, true, true, [Field(4, "SAP", "114503")], issues),
            Response(o, true, true, [Field(4, "sap", "00114503")], issues),
            Response(o, true, true, [], issues),
            Response(o, true, true, [Field(4, "SAP", "00114503")], [Issue(5, null, "SEGMENT_EMPTY")]),
            Response(o, true, true, [Field(4, "SAP", "00114503")], issues, ["Other"]),
            Response(o, false, true, [Field(4, "SAP", "00114503")], issues),
            Response(o, false, false, [Field(4, "SAP", "00114503")], null),
        ];

        foreach (var response in wrong)
        {
            var problem = ScanResponseConsistency.Problem(o, response, 201);
            Assert.NotNull(problem);
            Assert.DoesNotContain("00114503", problem);
        }
    }

    /// <summary>The in-memory backend, with its scan answers altered on the way back.</summary>
    private sealed class TamperingHandler(ConsoleBackend backend) : DelegatingHandler(backend)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var answer = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/scan-events", StringComparison.Ordinal))
            {
                return answer;
            }

            var node = System.Text.Json.Nodes.JsonNode.Parse(await answer.Content.ReadAsStringAsync(cancellationToken))!;
            node["camera_fields"]![0]!["value"] = "tampered";
            return BackendJson.Response(answer.StatusCode, node.ToJsonString());
        }
    }

    [Fact]
    public async Task An_inconsistent_echo_is_a_protocol_fault_and_nothing_is_dispatched()
    {
        var world = new World();
        var station = await world.RunningAsync(FakeStation.Over(new TamperingHandler(world.Backend)));

        var result = await LineAsync(station, "OCR=RED-T1;Score=40;Count=12;SAP=00114503");

        Assert.Equal(ScanStatus.Unconfirmed, result.Outcome.Status);
        Assert.True(result.Outcome.ProtocolFault);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    // --- P1-3: unpaired surrogates through the actual Console path ----------------------------

    [Theory]
    [InlineData("OCR=RED-SURR-OK;Score=1;Count=12;SAP=00114503", 0)]
    [InlineData("OCR=RED-SURR-BAD;Score=1;Count=12;SAP=<D800>", 1)]
    public async Task A_red_line_is_red_and_dispatched_once_whether_or_not_its_extra_value_is_invalid_unicode(
        string line, int issues)
    {
        var world = new World();
        var station = await world.RunningAsync();

        var result = await LineAsync(station, Utf16.Expand(line));

        Assert.Equal(ScanStatus.Red, result.Outcome.Status);
        Assert.Equal(DispatchStatus.Dispatched, result.Outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Single(world.Backend.Requests, request => request.Is(HttpMethod.Post, "/dispatch-start"));
        Assert.Equal(issues, result.Scan.Observation.CameraFieldIssues.Count);
        var body = Assert.Single(ScanPosts(world.Backend)).Body;
        if (issues == 1)
        {
            Assert.Equal(new CameraFieldIssue(4, "SAP", CameraFieldIssueCodes.ValueInvalidEncoding), result.Scan.Observation.CameraFieldIssues[0]);
            Assert.DoesNotContain("camera_fields", body);
            Assert.Contains("INCOMPLETE TRACEABILITY: 1 Camera field issue(s): position 4 VALUE_INVALID_ENCODING (SAP).", ScanRow.From(result.Outcome).Traceability);
        }
    }

    [Theory]
    [InlineData("OCR=RED<D800>;Score=1;Count=12;SAP=1")]
    [InlineData("OCR=RED-X;Score=1<DC00>;Count=12;SAP=1")]
    [InlineData("OCR=RED-X;Score=1;Count=<D800>12;SAP=1")]
    public async Task Invalid_unicode_in_a_core_field_is_a_fault_with_no_submission_and_no_plc_call(string line)
    {
        var world = new World();
        var station = await world.RunningAsync();

        var emission = station.Console.EmitFrame(Utf16.Expand(line));

        Assert.Contains(CameraFrameFaults.CoreInvalidEncoding, emission!.Fault!.Message);
        Assert.Null(emission.Scan);
        Assert.Empty(ScanPosts(world.Backend));
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task A_no_read_line_with_an_invalid_extra_value_is_still_a_no_read()
    {
        var world = new World();
        var station = await world.RunningAsync();

        var result = await LineAsync(station, "OCR=;Score=0;Count=0;SAP=\uD800");

        Assert.Equal(ScanStatus.NoRead, result.Outcome.Status);
        Assert.Equal(1, station.Plc.InvocationCount); // a NO_READ is rejected
    }
}
