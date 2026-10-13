using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// A 2xx scan answer that contradicts itself or the request must fail closed:
/// no confirmed result, no dispatch-start, no FakePLC call, no new event.
/// </summary>
public class ScanResponseConsistencyTests
{
    private const string Barcode = "SYN-PRIVATE-TEXT";
    private static readonly Guid Batch = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly string Other = Guid.NewGuid().ToString();
    private const string Low = "\"LOW_SCORE\"";

    /// <summary>The valid answer a case starts from.</summary>
    public enum Start
    {
        Pass,
        NoRead,
        NewRed,
        ReplayedRed,
    }

    private static (HttpStatusCode Status, string Body) Valid(Start start, SentRequest request) => start switch
    {
        Start.Pass => (HttpStatusCode.Created, Scan(request, "PASS")),
        Start.NoRead => (HttpStatusCode.Created, Scan(request, "NO_READ")),
        Start.NewRed => (HttpStatusCode.Created, Scan(request, "RED", Low, rejectState: "PENDING")),
        _ => (HttpStatusCode.OK, Scan(request, "RED", Low, replayed: true, rejectState: "PENDING")),
    };

    private static JsonNode PendingReject(JsonNode answer) => JsonNode.Parse(
        Reject(answer["source_event_id"]!.GetValue<Guid>(), "PENDING", barcode: Barcode))!;

    private static void Set(JsonNode answer, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var node = answer;
        foreach (var part in parts[..^1])
        {
            node = node[part]!;
        }

        node[parts[^1]] = value;
    }

    private static JsonArray Array(params string[] values) => new([.. values.Select(v => (JsonNode)v)]);

    // name, start, change, whether the answer is still parseable (then it is the
    // consistency gate that refuses it, and it is sent exactly once)
    private static readonly (string Name, Start Start, Action<JsonNode> Change, bool Parseable)[] Cases =
    [
        // 1-2: PASS
        ("PASS with a PENDING Reject Request", Start.Pass, a => a["reject_request"] = PendingReject(a), true),
        ("PASS with RED reasons", Start.Pass, a => a["reasons"] = Array("LOW_SCORE"), true),
        ("PASS with all RED reasons and a request", Start.Pass, a =>
        {
            a["reasons"] = Array("LOW_SCORE", "COUNT_TOO_SHORT");
            a["reject_request"] = PendingReject(a);
        }, true),
        ("PASS with a DUPLICATE claim", Start.Pass, a => a["barcode_claim"] = "DUPLICATE", true),
        ("PASS with no Barcode claim", Start.Pass, a => a["barcode_claim"] = "NOT_APPLICABLE", true),
        // 3: NO_READ
        ("NO_READ with a Reject Request", Start.NoRead, a => a["reject_request"] = PendingReject(a), true),
        ("NO_READ with RED reasons", Start.NoRead, a => a["reasons"] = Array("COUNT_TOO_SHORT"), true),
        ("NO_READ with a Barcode claim", Start.NoRead, a => a["barcode_claim"] = "FIRST_OCCURRENCE", true),
        // 4: RED without a usable Reject Request
        ("RED with a null Reject Request", Start.NewRed, a => a["reject_request"] = null, true),
        ("RED without the reject_request member", Start.NewRed, a => a.AsObject().Remove("reject_request"), true),
        ("RED with an empty Reject Request object", Start.NewRed, a => a["reject_request"] = new JsonObject(), false),
        ("RED with a Reject Request that is not an object", Start.NewRed, a => a["reject_request"] = "PENDING", false),
        ("RED with a Reject Request missing its state", Start.NewRed, a => a["reject_request"]!.AsObject().Remove("state"), false),
        // 5: RED reasons
        ("RED with empty reasons", Start.NewRed, a => { a["reasons"] = Array(); a["reject_request"]!["reasons"] = Array(); }, true),
        ("RED with null reasons", Start.NewRed, a => a["reasons"] = null, false),
        ("RED without the reasons member", Start.NewRed, a => a.AsObject().Remove("reasons"), false),
        ("RED with an unknown reason", Start.NewRed, a => a["reasons"] = Array("TOO_DARK"), false),
        ("RED with a repeated reason", Start.NewRed, a => a["reasons"] = Array("LOW_SCORE", "LOW_SCORE"), true),
        ("RED with reasons out of order", Start.NewRed, a =>
        {
            a["reasons"] = Array("COUNT_TOO_SHORT", "LOW_SCORE");
            a["reject_request"]!["reasons"] = Array("COUNT_TOO_SHORT", "LOW_SCORE");
        }, true),
        ("RED with DUPLICATE but a first-occurrence claim", Start.NewRed, a =>
        {
            a["reasons"] = Array("DUPLICATE");
            a["reject_request"]!["reasons"] = Array("DUPLICATE");
        }, true),
        ("RED with a DUPLICATE claim but no DUPLICATE reason", Start.NewRed, a => a["barcode_claim"] = "DUPLICATE", true),
        ("RED with no Barcode claim", Start.NewRed, a => a["barcode_claim"] = "NOT_APPLICABLE", true),
        ("RED whose request has other reasons", Start.NewRed, a => a["reject_request"]!["reasons"] = Array("COUNT_TOO_SHORT"), true),
        ("RED whose request has null reasons", Start.NewRed, a => a["reject_request"]!["reasons"] = null, false),
        // 6: Reject Request for another event, or with other content
        ("Reject Request of another event", Start.NewRed, a => a["reject_request"]!["source_event_id"] = Other, true),
        ("Reject Request of another event, replayed", Start.ReplayedRed, a => a["reject_request"]!["source_event_id"] = Other, true),
        ("Reject Request with another Barcode", Start.NewRed, a => a["reject_request"]!["barcode"] = "SYN-OTHER", true),
        ("Reject Request with a null Barcode", Start.NewRed, a => a["reject_request"]!["barcode"] = null, false),
        // 7: request/response correlation
        ("another event", Start.Pass, a => a["source_event_id"] = Other, true),
        ("another Product", Start.Pass, a => a["product_id"] = Other, true),
        ("another Product, RED", Start.NewRed, a => a["product_id"] = Other, true),
        ("another Batch", Start.Pass, a => a["batch_id"] = Other, true),
        ("no Batch where one was sent", Start.NewRed, a => a["batch_id"] = null, true),
        ("an empty profile version", Start.Pass, a => a["profile_version_id"] = Guid.Empty.ToString(), true),
        ("a null profile version", Start.Pass, a => a["profile_version_id"] = null, false),
        ("a Product that is not an identifier", Start.Pass, a => a["product_id"] = "P1", false),
        ("201 for a replay", Start.Pass, a => a["replayed"] = true, true),
        ("200 for a new record", Start.ReplayedRed, a => a["replayed"] = false, true),
        // 8: null collections, unknown mandatory values, states that contradict their fields
        ("an unknown result", Start.Pass, a => a["result"] = "GREEN", false),
        ("a null result", Start.Pass, a => a["result"] = null, false),
        ("a numeric result", Start.Pass, a => a["result"] = 0, false),
        ("an unknown Barcode claim", Start.Pass, a => a["barcode_claim"] = "MAYBE", false),
        ("an unknown Reject Request state", Start.NewRed, a => a["reject_request"]!["state"] = "EXPIRED", false),
        ("an unknown Reject Request warning", Start.NewRed, a => a["reject_request"]!["warning"] = "LATE", false),
        ("a newly recorded request that is DISPATCHING", Start.NewRed, a =>
        {
            a["reject_request"]!["state"] = "DISPATCHING";
            a["reject_request"]!["warning"] = "OUTCOME_UNCERTAIN";
            a["reject_request"]!["dispatch_attempt_id"] = Other;
            a["reject_request"]!["dispatch_started_at"] = "2026-10-13T08:15:03Z";
        }, true),
        ("a newly recorded request that is DISPATCHED", Start.NewRed, a =>
        {
            a["reject_request"]!["state"] = "DISPATCHED";
            a["reject_request"]!["warning"] = null;
            a["reject_request"]!["dispatch_attempt_id"] = Other;
            a["reject_request"]!["dispatch_started_at"] = "2026-10-13T08:15:03Z";
            a["reject_request"]!["dispatch_result_at"] = "2026-10-13T08:15:04Z";
        }, true),
        ("PENDING with an attempt ID", Start.NewRed, a => a["reject_request"]!["dispatch_attempt_id"] = Other, true),
        ("PENDING with a start time", Start.ReplayedRed, a => a["reject_request"]!["dispatch_started_at"] = "2026-10-13T08:15:03Z", true),
        ("PENDING without its warning", Start.NewRed, a => a["reject_request"]!["warning"] = null, true),
        ("PENDING with another warning", Start.NewRed, a => a["reject_request"]!["warning"] = "DISPATCH_FAILED", true),
        ("DISPATCHING without an attempt ID", Start.ReplayedRed, a =>
        {
            a["reject_request"]!["state"] = "DISPATCHING";
            a["reject_request"]!["warning"] = "OUTCOME_UNCERTAIN";
        }, true),
        ("DISPATCHED that is still a warning", Start.ReplayedRed, a =>
        {
            a["reject_request"]!["state"] = "DISPATCHED";
            a["reject_request"]!["dispatch_attempt_id"] = Other;
            a["reject_request"]!["dispatch_started_at"] = "2026-10-13T08:15:03Z";
            a["reject_request"]!["dispatch_result_at"] = "2026-10-13T08:15:04Z";
        }, true),
        ("an empty attempt ID", Start.ReplayedRed, a =>
        {
            a["reject_request"]!["state"] = "DISPATCHING";
            a["reject_request"]!["warning"] = "OUTCOME_UNCERTAIN";
            a["reject_request"]!["dispatch_attempt_id"] = Guid.Empty.ToString();
            a["reject_request"]!["dispatch_started_at"] = "2026-10-13T08:15:03Z";
        }, true),
    ];

    public static IEnumerable<object[]> CaseNames => Cases.Select(c => new object[] { c.Name });

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Contradictory_or_invalid_success_answer_fails_closed(string name)
    {
        var (_, start, change, parseable) = Cases.Single(c => c.Name == name);
        var handler = new RecordingHandler((request, _) =>
        {
            if (!request.Is(HttpMethod.Post, "/scan-events"))
            {
                // A backend that would happily authorise and record a dispatch.
                return RedBackend()(request, 0);
            }

            var (status, body) = Valid(start, request);
            var answer = JsonNode.Parse(body)!;
            change(answer);
            return Response(status, answer.ToJsonString());
        });
        var station = FakeStation.Over(handler, retries: 2);
        var observation = station.Camera.EmitScan(new FakeTestContext(Product, Batch), Barcode, 90m, 12);

        var outcome = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        var row = ScanRow.From(outcome);

        // Displayed outcome: not a result.
        Assert.Equal(ScanStatus.Unconfirmed, outcome.Status);
        Assert.Null(outcome.Response);
        Assert.Equal((ScanRowStatus.Unconfirmed, "UNCONFIRMED", "", ""), (row.Status, row.StatusText, row.Reasons, row.Dispatch));
        // Side effects: none.
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-start"));
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-result"));
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Equal(DispatchStatus.NotRequired, outcome.Dispatch.Status);
        Assert.False(station.Guard.IsConsumed(observation.SourceEventId, Guid.Empty));
        // The event keeps its identity and is never sent as a new one.
        Assert.Equal(observation.SourceEventId, row.SourceEventId);
        Assert.All(handler.Requests, request => Assert.Equal(observation.SourceEventId, EventIdOf(request)));
        Assert.Single(handler.Requests.Select(request => request.Body).Distinct());
        // The diagnostic names a rule and never a value.
        Assert.DoesNotContain(Barcode, row.Detail);
        Assert.DoesNotContain(Other, row.Detail);
        if (parseable)
        {
            Assert.True(outcome.ProtocolFault);
            Assert.Single(handler.Requests);
            Assert.StartsWith("PROTOCOL FAULT: The backend's answer is inconsistent: ", row.Detail);
            Assert.Contains("nothing was dispatched", row.Detail);
        }
        else
        {
            // Not understood at all: an unknown outcome, repeated with the same event a bounded number of times.
            Assert.Equal(3, handler.Requests.Count);
        }
    }

    [Fact]
    public async Task Pass_with_a_pending_reject_request_is_unconfirmed_and_starts_no_dispatch()
    {
        // The reviewed defect, on its own: PASS was displayed and the request was dispatched.
        var handler = new RecordingHandler((request, _) =>
        {
            if (!request.Is(HttpMethod.Post, "/scan-events"))
            {
                return RedBackend()(request, 0);
            }

            var answer = JsonNode.Parse(Scan(request, "PASS"))!;
            answer["reject_request"] = PendingReject(answer);
            return Response(HttpStatusCode.Created, answer.ToJsonString());
        });
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(
            station.Camera.EmitScan(new FakeTestContext(Product, null), Barcode, 90m, 12), CancellationToken.None);
        var row = ScanRow.From(outcome);

        Assert.Equal("UNCONFIRMED", row.StatusText);
        Assert.NotEqual(ScanRowStatus.Pass, row.Status);
        Assert.Equal(
            "PROTOCOL FAULT: The backend's answer is inconsistent: a result that is not RED carries a Reject Request."
            + " The result is not confirmed, nothing was dispatched and the event was not sent again.",
            row.Detail);
        Assert.Equal(["/scan-events"], handler.Requests.Select(r => r.Path[r.Path.LastIndexOf('/')..]));
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Theory]
    [InlineData(Start.Pass, ScanStatus.Pass)]
    [InlineData(Start.NoRead, ScanStatus.NoRead)]
    public async Task Valid_pass_and_no_read_are_confirmed_and_dispatch_nothing(Start start, ScanStatus status)
    {
        var handler = new RecordingHandler((request, _) =>
        {
            var (code, body) = Valid(start, request);
            return Response(code, body);
        });
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(
            station.Camera.EmitScan(new FakeTestContext(Product, Batch), Barcode, 90m, 12), CancellationToken.None);

        Assert.Equal((status, false), (outcome.Status, outcome.ProtocolFault));
        Assert.NotNull(outcome.Response);
        Assert.Single(handler.Requests);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Theory]
    [InlineData("\"LOW_SCORE\"")]
    [InlineData("\"DUPLICATE\"")]
    [InlineData("\"DUPLICATE\",\"LOW_SCORE\",\"COUNT_TOO_SHORT\"")]
    public async Task Valid_new_red_is_confirmed_and_makes_one_authorised_call_even_when_the_authorisation_is_repeated(
        string reasons)
    {
        var backend = RedBackend();
        var handler = new RecordingHandler((request, number) => request.Is(HttpMethod.Post, "/scan-events")
            ? Response(HttpStatusCode.Created, Scan(request, "RED", reasons, rejectState: "PENDING"))
            : backend(request, number));
        var station = FakeStation.Over(handler);
        var observation = station.Camera.EmitScan(new FakeTestContext(Product, Batch), Barcode, 90m, 12);

        var outcome = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        // The same authorised answer arrives again, twice, after the call was made.
        var attempt = outcome.Dispatch.AttemptId!.Value;
        var authorisation = JsonSerializer.Deserialize<DispatchStartResponse>(
            Start(observation.SourceEventId, attempt),
            new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
            })!;
        var again = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            station.Dispatcher.HandleAuthorisationAsync(observation.SourceEventId, attempt, authorisation, CancellationToken.None))));

        Assert.Equal((ScanStatus.Red, false), (outcome.Status, outcome.ProtocolFault));
        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Single(handler.To(HttpMethod.Post, "/dispatch-start"));
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.All(again, repeated => Assert.Equal((DispatchStatus.AlreadyHandled, false), (repeated.Status, repeated.DriverInvoked)));
    }

    [Theory]
    [InlineData("PENDING")]
    [InlineData("DISPATCHING")]
    [InlineData("DISPATCHED")]
    [InlineData("DISPATCH_FAILED")]
    [InlineData("UNCERTAIN")]
    public async Task Valid_red_replayed_to_the_first_attempt_is_confirmed_in_every_state_and_is_not_dispatched(string state)
    {
        var handler = new RecordingHandler((request, number) => request.Is(HttpMethod.Post, "/scan-events")
            ? Response(HttpStatusCode.OK, Scan(
                request, "RED", Low, replayed: true, rejectState: state, attempt: state == "PENDING" ? null : Guid.NewGuid()))
            : RedBackend()(request, number));
        var station = FakeStation.Over(handler);

        var outcome = await station.Processor.ProcessAsync(
            station.Camera.EmitScan(new FakeTestContext(Product, null), Barcode, 90m, 12), CancellationToken.None);

        Assert.Equal((ScanStatus.Red, false), (outcome.Status, outcome.ProtocolFault));
        Assert.Equal(DispatchStatus.NotDispatchedReplay, outcome.Dispatch.Status);
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-start"));
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    [Fact]
    public void The_check_accepts_only_the_event_product_and_batch_that_were_sent()
    {
        var observation = new ScanObservation(Guid.NewGuid(), Product, Batch, Barcode, 90m, 12, DateTimeOffset.UtcNow);
        var valid = new ScanEventResponse
        {
            SourceEventId = observation.SourceEventId, Result = ScanResult.Pass, Reasons = [],
            BarcodeClaim = BarcodeClaim.FirstOccurrence, ProductId = Product, BatchId = Batch, ProfileVersionId = Profile,
            MinCameraScore = 50m, ExpectedCameraCount = 12, HistoryRecorded = true, RejectRequest = null,
            RecordedAt = DateTimeOffset.UtcNow, Replayed = false,
        };

        Assert.Null(ScanResponseConsistency.Problem(observation, valid, 201));
        Assert.Null(ScanResponseConsistency.Problem(observation, valid with { Replayed = true }, 200));
        // The limits and the history flag are the backend's to state: no value of them is refused.
        Assert.Null(ScanResponseConsistency.Problem(
            observation, valid with { MinCameraScore = 99m, ExpectedCameraCount = 40, HistoryRecorded = false }, 201));
        Assert.NotNull(ScanResponseConsistency.Problem(observation, null, 201));
        Assert.NotNull(ScanResponseConsistency.Problem(observation, valid, null));
        Assert.NotNull(ScanResponseConsistency.Problem(observation, valid, 202));
        Assert.NotNull(ScanResponseConsistency.Problem(observation, valid with { Reasons = null! }, 201));
        Assert.NotNull(ScanResponseConsistency.Problem(observation, valid with { Result = (ScanResult)7 }, 201));
        Assert.NotNull(ScanResponseConsistency.Problem(observation with { BatchId = null }, valid, 201));
        Assert.NotNull(ScanResponseConsistency.Problem(observation with { ProductId = Guid.NewGuid() }, valid, 201));
        Assert.NotNull(ScanResponseConsistency.Problem(observation, valid with { RecordedAt = default }, 201));
    }
}
