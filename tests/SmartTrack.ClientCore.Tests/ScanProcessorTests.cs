using System.Net;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

public class ScanProcessorTests
{
    private static readonly FakeTestContext Context = new(Product, null);

    private static async Task<(ScanOutcome Outcome, ScanRow Row, FakeStation Station, RecordingHandler Handler)> Run(
        Func<SentRequest, int, HttpResponseMessage> respond, int retries = 2, string barcode = "SYN-0001",
        string score = "90", int count = 12)
    {
        var handler = new RecordingHandler(respond);
        var station = FakeStation.Over(handler, retries);
        var observation = station.Camera.EmitScan(
            Context, barcode, decimal.Parse(score, System.Globalization.CultureInfo.InvariantCulture), count);
        var outcome = await station.Processor.ProcessAsync(observation, CancellationToken.None);
        return (outcome, ScanRow.From(outcome), station, handler);
    }

    [Fact]
    public async Task Pass_is_shown_as_the_backend_decided_and_dispatches_nothing()
    {
        var (outcome, row, station, handler) = await Run(
            (request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS", claim: "FIRST_OCCURRENCE")));

        Assert.Equal(ScanStatus.Pass, outcome.Status);
        Assert.Equal((ScanRowStatus.Pass, "PASS", "", ""), (row.Status, row.StatusText, row.Reasons, row.Dispatch));
        Assert.Equal(DispatchStatus.NotRequired, outcome.Dispatch.Status);
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task No_read_is_shown_as_the_backend_decided_and_its_reject_is_dispatched_once()
    {
        var backend = RedBackend();
        var (outcome, row, station, _) = await Run((request, number) =>
            request.Is(HttpMethod.Post, "/scan-events")
                ? Response(HttpStatusCode.Created, Scan(request, "NO_READ", claim: "NOT_APPLICABLE", rejectState: "PENDING"))
                : backend(request, number));

        Assert.Equal(ScanStatus.NoRead, outcome.Status);
        Assert.Equal((ScanRowStatus.NoRead, "NO_READ", ""), (row.Status, row.StatusText, row.Reasons));
        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Theory]
    [InlineData("\"DUPLICATE\"", "DUPLICATE")]
    [InlineData("\"LOW_SCORE\"", "LOW_SCORE")]
    [InlineData("\"COUNT_TOO_SHORT\"", "COUNT_TOO_SHORT")]
    [InlineData("\"DUPLICATE\",\"LOW_SCORE\",\"COUNT_TOO_SHORT\"", "DUPLICATE, LOW_SCORE, COUNT_TOO_SHORT")]
    public async Task Red_shows_every_reason_the_backend_gave(string reasons, string shown)
    {
        var backend = RedBackend();
        var (outcome, row, station, _) = await Run((request, number) =>
            request.Is(HttpMethod.Post, "/scan-events")
                ? Response(HttpStatusCode.Created, Scan(request, "RED", reasons, rejectState: "PENDING"))
                : backend(request, number));

        Assert.Equal(ScanStatus.Red, outcome.Status);
        Assert.Equal((ScanRowStatus.Red, "RED", shown), (row.Status, row.StatusText, row.Reasons));
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task The_result_is_the_backends_even_when_the_measurements_suggest_otherwise()
    {
        // No rule lives in the client: a Score of 1 and a Count of 0 are shown as
        // PASS when the backend says PASS, and a perfect scan as RED when it says RED.
        var pass = await Run(
            (request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS")), score: "1", count: 0);
        var red = await Run(RedBackend(), score: "100", count: 999);

        Assert.Equal(ScanRowStatus.Pass, pass.Row.Status);
        Assert.Equal(ScanRowStatus.Red, red.Row.Status);
    }

    [Fact]
    public async Task Newly_committed_red_is_authorised_dispatched_once_and_reported_in_that_order()
    {
        var (outcome, row, station, handler) = await Run(RedBackend());

        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Equal(outcome.Observation.SourceEventId, station.Plc.Calls[0].SourceEventId);
        Assert.Equal(
            ["/scan-events", "/dispatch-start", "/dispatch-result"],
            handler.Requests.Select(r => r.Path[r.Path.LastIndexOf('/')..]));
        Assert.StartsWith("DISPATCHED - FakePLC adapter acknowledged one call", row.Dispatch);
        Assert.Contains("not a confirmed physical rejection", row.Dispatch);
    }

    [Theory]
    [InlineData("PENDING")]
    [InlineData("DISPATCHING")]
    [InlineData("DISPATCHED")]
    [InlineData("DISPATCH_FAILED")]
    [InlineData("UNCERTAIN")]
    public async Task Red_replayed_to_the_first_attempt_was_submitted_before_and_is_never_dispatched(string state)
    {
        var (outcome, row, station, handler) = await Run((request, _) => Response(
            HttpStatusCode.OK,
            Scan(request, "RED", "\"LOW_SCORE\"", replayed: true, rejectState: state, attempt: state == "PENDING" ? null : Guid.NewGuid())));

        Assert.Equal(ScanRowStatus.Red, row.Status);
        Assert.Equal(DispatchStatus.NotDispatchedReplay, outcome.Dispatch.Status);
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Single(handler.Requests);
        Assert.StartsWith($"{state} - NOT dispatched by this scan (confirmed by replay)", row.Dispatch);
        Assert.Contains("Replay", row.Detail);
    }

    [Fact]
    public async Task Red_confirmed_by_the_replay_of_its_own_lost_answer_is_dispatched_once()
    {
        // The first answer is lost after the backend committed; the retry is a replay.
        var backend = RedBackend();
        var (outcome, row, station, handler) = await Run((request, number) => number == 1
            ? throw new HttpRequestException("synthetic: response lost")
            : request.Is(HttpMethod.Post, "/scan-events")
                ? Response(HttpStatusCode.OK, Scan(request, "RED", "\"LOW_SCORE\"", replayed: true, rejectState: "PENDING"))
                : backend(request, number));

        Assert.Equal((ScanStatus.Red, 2), (outcome.Status, outcome.Attempts));
        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
        Assert.Single(handler.To(HttpMethod.Post, "/dispatch-start"));
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.StartsWith("DISPATCHED - FakePLC adapter acknowledged one call", row.Dispatch);
        Assert.Contains("Replay", row.Detail);
    }

    [Fact]
    public async Task Commit_outcome_unknown_then_a_fresh_commit_is_a_new_result_and_is_dispatched()
    {
        // The first attempt did not commit; the second one did, in this very request.
        var backend = RedBackend();
        var (outcome, _, station, _) = await Run((request, number) =>
            number == 1 ? Error(500, "commit_outcome_unknown") : backend(request, number));

        Assert.Equal(DispatchStatus.Dispatched, outcome.Dispatch.Status);
        Assert.Equal(1, station.Plc.InvocationCount);
    }

    [Fact]
    public async Task Newly_recorded_red_whose_request_is_not_pending_is_a_protocol_fault_and_is_not_dispatched()
    {
        var (outcome, _, station, handler) = await Run((request, _) => Response(
            HttpStatusCode.Created,
            Scan(request, "RED", "\"LOW_SCORE\"", rejectState: "DISPATCHING", attempt: Guid.NewGuid())));

        Assert.Equal((ScanStatus.Unconfirmed, true), (outcome.Status, outcome.ProtocolFault));
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(409, "idempotency_conflict")]
    [InlineData(409, "product_context_not_usable")]
    [InlineData(422, "validation_error")]
    [InlineData(404, "not_found")]
    public async Task Refused_scan_is_a_fault_never_a_result_and_is_sent_once(int status, string code)
    {
        var (outcome, row, station, handler) = await Run((_, _) => Error(status, code), retries: 5);

        Assert.Equal(ScanStatus.Fault, outcome.Status);
        Assert.Null(outcome.Response);
        Assert.Equal((ScanRowStatus.Fault, "FAULT"), (row.Status, row.StatusText));
        Assert.Contains(code, row.Detail);
        Assert.Equal("", row.Dispatch);
        Assert.Single(handler.Requests);
        Assert.Equal(0, station.Plc.InvocationCount);
    }

    public static TheoryData<string, Func<SentRequest, int, HttpResponseMessage>> UnknownOutcomes => new()
    {
        { "unreachable", (_, _) => throw new HttpRequestException("synthetic") },
        { "timeout", (_, _) => throw new TaskCanceledException("synthetic") },
        { "commit_outcome_unknown", (_, _) => Error(500, "commit_outcome_unknown") },
        { "service_unavailable", (_, _) => Error(503, "service_unavailable") },
        { "internal_error", (_, _) => Error(500, "internal_error") },
        { "garbage", (_, _) => Response(HttpStatusCode.Created, "<html>") },
        { "unknown result", (request, _) => Response(HttpStatusCode.Created, Scan(request, "GREEN")) },
        { "other event", (request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS", eventId: Guid.NewGuid())) },
        { "other event red", (request, _) => Response(HttpStatusCode.Created, Scan(request, "RED", "\"LOW_SCORE\"", rejectState: "PENDING", eventId: Guid.NewGuid())) },
    };

    [Theory]
    [MemberData(nameof(UnknownOutcomes))]
    public async Task Unknown_outcome_is_unconfirmed_never_pass_and_dispatches_nothing(
        string name, Func<SentRequest, int, HttpResponseMessage> respond)
    {
        var (outcome, row, station, handler) = await Run(respond, retries: 2);

        Assert.NotNull(name);
        Assert.Equal(ScanStatus.Unconfirmed, outcome.Status);
        Assert.Null(outcome.Response);
        Assert.Equal((ScanRowStatus.Unconfirmed, "UNCONFIRMED"), (row.Status, row.StatusText));
        Assert.DoesNotContain("PASS", row.StatusText + row.Detail + row.Dispatch);
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Empty(handler.To(HttpMethod.Post, "/dispatch-start"));
        Assert.All(handler.Requests, request => Assert.Equal(outcome.Observation.SourceEventId, EventIdOf(request)));
    }

    [Fact]
    public async Task Unknown_start_outcome_after_a_confirmed_red_leaves_the_driver_uncalled()
    {
        var (outcome, row, station, handler) = await Run((request, _) =>
            request.Is(HttpMethod.Post, "/scan-events")
                ? Response(HttpStatusCode.Created, Scan(request, "RED", "\"LOW_SCORE\"", rejectState: "PENDING"))
                : throw new HttpRequestException("synthetic"));

        Assert.Equal(ScanRowStatus.Red, row.Status);
        Assert.Equal(DispatchStatus.StartUnconfirmed, outcome.Dispatch.Status);
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Equal(3, handler.To(HttpMethod.Post, "/dispatch-start").Count);
        Assert.StartsWith("START UNCONFIRMED - FakePLC NOT called", row.Dispatch);
    }

    [Fact]
    public async Task Replay_duplicate_and_history_off_are_said_in_words()
    {
        var (_, row, _, _) = await Run((request, _) => Response(
            HttpStatusCode.OK,
            Scan(request, "RED", "\"DUPLICATE\"", claim: "DUPLICATE", replayed: true, rejectState: "PENDING", history: false)));

        Assert.Contains("Replay: the backend returned the result it recorded earlier", row.Detail);
        Assert.Contains("The Barcode was recorded before.", row.Detail);
        Assert.Contains("No Scan History record (History OFF).", row.Detail);
    }

    [Fact]
    public void Rows_show_the_observation_as_captured_and_a_submitting_row_is_not_a_result()
    {
        var observation = new FakeCamera(TimeProvider.System).EmitScan(Context, " SYN 7 ", 49.50m, 3);

        var row = ScanRow.Submitting(observation);

        Assert.Equal((" SYN 7 ", "49.50", "3"), (row.Barcode, row.Score, row.Count));
        Assert.Equal((ScanRowStatus.Submitting, "SUBMITTING"), (row.Status, row.StatusText));
        Assert.Equal(observation.SourceEventId, row.SourceEventId);
        Assert.Equal(observation.CapturedAt, row.Time);
    }

    [Fact]
    public void No_dispatch_text_claims_a_physical_rejection()
    {
        foreach (var status in Enum.GetValues<DispatchStatus>())
        {
            var text = ScanRow.DispatchText(new DispatchOutcome(status, true, true, Api.RejectState.Dispatched, Guid.NewGuid(), ""));

            Assert.DoesNotContain("rejected", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("exactly once", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void History_notice_says_what_is_still_stored_when_history_is_off()
    {
        var off = new Api.HistorySettingResponse { Enabled = false };

        Assert.Equal("History: OFF", HistoryNotice.StateText(off));
        Assert.Equal("History: ON", HistoryNotice.StateText(new Api.HistorySettingResponse { Enabled = true }));
        Assert.Equal("History: UNKNOWN", HistoryNotice.StateText(null));
        var notice = HistoryNotice.NoticeText(off);
        foreach (var part in new[]
                 {
                     "New complete Scan History records are not written",
                     "Global Barcode keys", "Event Receipts", "Scan Decisions", "Reject Requests",
                     "keeps the original Barcode text and its reasons", "is not deleted",
                 })
        {
            Assert.Contains(part, notice);
        }
    }
}
