using System.Net;
using System.Text.Json;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

public class FakeScanApiClientTests
{
    private static readonly Guid Batch = Guid.NewGuid();

    private static ScanObservation Observation(string barcode = "SYN-0001", Guid? batch = null) =>
        new(
            Guid.NewGuid(), Product, batch, barcode, 90.5m, 12,
            new DateTimeOffset(2026, 10, 13, 8, 15, 2, TimeSpan.Zero).AddTicks(4180000 + 1230));

    [Fact]
    public async Task Scan_payload_carries_the_backend_field_names_and_the_values_unchanged()
    {
        var handler = new RecordingHandler((request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS")));
        var observation = Observation("  SYN \"quoted\" é  ", Batch);

        var result = await FakeStation.Over(handler).Api.SubmitScanAsync(observation, CancellationToken.None);

        Assert.True(result.IsConfirmed);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/api/v1/internal/fake/scan-events", sent.PathAndQuery);
        var body = sent.Json;
        Assert.Equal(
            ["barcode", "batch_id", "camera_count", "camera_score", "captured_at", "product_id", "source_event_id"],
            body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(observation.SourceEventId, body.GetProperty("source_event_id").GetGuid());
        Assert.Equal(Product, body.GetProperty("product_id").GetGuid());
        Assert.Equal(Batch, body.GetProperty("batch_id").GetGuid());
        Assert.Equal(observation.Barcode, body.GetProperty("barcode").GetString());
        // A JSON string with the scale as held (M3-2): a JSON number would lose trailing zeros in the backend.
        Assert.Equal(JsonValueKind.String, body.GetProperty("camera_score").ValueKind);
        Assert.Equal("90.5", body.GetProperty("camera_score").GetString());
        Assert.Equal(JsonValueKind.Number, body.GetProperty("camera_count").ValueKind);
        Assert.Equal(12, body.GetProperty("camera_count").GetInt32());
        // An explicit UTC offset, microsecond precision.
        Assert.Equal("2026-10-13T08:15:02.418123+00:00", body.GetProperty("captured_at").GetString());
    }

    [Fact]
    public async Task Missing_batch_is_sent_as_null_and_nothing_else_is_added()
    {
        var handler = new RecordingHandler((request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS")));

        await FakeStation.Over(handler).Api.SubmitScanAsync(Observation(), CancellationToken.None);

        var body = Assert.Single(handler.Requests).Json;
        Assert.Equal(JsonValueKind.Null, body.GetProperty("batch_id").ValueKind);
        Assert.False(body.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Scan_response_is_mapped_from_the_backend_model()
    {
        var attempt = Guid.NewGuid();
        var handler = new RecordingHandler((request, _) => Response(
            HttpStatusCode.OK,
            Scan(request, "RED", "\"DUPLICATE\",\"LOW_SCORE\",\"COUNT_TOO_SHORT\"", claim: "DUPLICATE",
                replayed: true, rejectState: "UNCERTAIN", history: false, attempt: attempt)));
        var observation = Observation();

        var result = await FakeStation.Over(handler).Api.SubmitScanAsync(observation, CancellationToken.None);

        var value = result.Value!;
        Assert.Equal((ApiOutcome.Confirmed, 200, 1), (result.Outcome, result.StatusCode, result.Attempts));
        Assert.Equal(observation.SourceEventId, value.SourceEventId);
        Assert.Equal(ScanResult.Red, value.Result);
        Assert.Equal([RedReason.Duplicate, RedReason.LowScore, RedReason.CountTooShort], value.Reasons);
        Assert.Equal(BarcodeClaim.Duplicate, value.BarcodeClaim);
        Assert.Equal((Product, Profile), (value.ProductId, value.ProfileVersionId));
        Assert.Null(value.BatchId);
        // The backend writes decimals as JSON strings.
        Assert.Equal(50.00m, value.MinCameraScore);
        Assert.Equal(12, value.ExpectedCameraCount);
        Assert.False(value.HistoryRecorded);
        Assert.True(value.Replayed);
        Assert.Equal(new DateTimeOffset(2026, 10, 13, 8, 15, 2, 418, TimeSpan.Zero), value.RecordedAt);
        var reject = value.RejectRequest!;
        Assert.Equal(RejectState.Uncertain, reject.State);
        Assert.Equal(RejectWarning.OutcomeUncertain, reject.Warning);
        Assert.Equal(attempt, reject.DispatchAttemptId);
        Assert.NotNull(reject.DispatchStartedAt);
        Assert.NotNull(reject.DispatchResultAt);
        Assert.Equal(observation.Barcode, reject.Barcode);
    }

    [Fact]
    public async Task Unknown_outcomes_are_retried_a_bounded_number_of_times_with_identical_bytes()
    {
        var handler = new RecordingHandler((request, number) => number switch
        {
            1 => throw new HttpRequestException("synthetic: connection refused"),
            2 => Error(503, "service_unavailable"),
            _ => Response(HttpStatusCode.Created, Scan(request, "PASS")),
        });
        var observation = Observation();

        var result = await FakeStation.Over(handler, retries: 2).Api.SubmitScanAsync(observation, CancellationToken.None);

        Assert.Equal((ApiOutcome.Confirmed, 3), (result.Outcome, result.Attempts));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Single(handler.Requests.Select(request => request.Body).Distinct());
        Assert.All(handler.Requests, request => Assert.Equal(observation.SourceEventId, EventIdOf(request)));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(5, 6)]
    public async Task Retries_stop_at_the_configured_bound_and_the_outcome_stays_unknown(int retries, int requests)
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException("synthetic"));

        var station = FakeStation.Over(handler, retries);
        var result = await station.Api.SubmitScanAsync(Observation(), CancellationToken.None);

        Assert.Equal((ApiOutcome.Unknown, requests), (result.Outcome, result.Attempts));
        Assert.Equal(requests, handler.Requests.Count);
        Assert.Null(result.Value);
        Assert.Equal("Backend is not reachable.", result.Message);
        Assert.False(station.Link.IsReachable);
        Assert.Equal("Backend is not reachable.", station.Link.LastFault!.Value.Message);
    }

    [Theory]
    [InlineData(409, "idempotency_conflict")]
    [InlineData(409, "product_context_not_usable")]
    [InlineData(422, "validation_error")]
    [InlineData(404, "not_found")]
    [InlineData(403, "forbidden")]
    [InlineData(400, "bad_request")]
    public async Task Refusals_are_never_retried_as_if_they_were_communication_errors(int status, string code)
    {
        var handler = new RecordingHandler((_, _) => Error(status, code));

        var station = FakeStation.Over(handler, retries: 5);
        var result = await station.Api.SubmitScanAsync(Observation(), CancellationToken.None);

        Assert.Single(handler.Requests);
        Assert.Equal((ApiOutcome.Refused, status, code, 1), (result.Outcome, result.StatusCode, result.ErrorCode, result.Attempts));
        Assert.False(result.IsConfirmed);
        Assert.True(station.Link.IsReachable);
    }

    [Fact]
    public async Task Validation_details_are_shown_without_any_submitted_value()
    {
        var handler = new RecordingHandler((_, _) => Response(
            (HttpStatusCode)422,
            """{"error_code":"validation_error","message":"Request validation failed.","correlation_id":"c","details":[{"field":"body.camera_count","message":"Input should be a valid integer"}]}"""));

        var result = await FakeStation.Over(handler).Api.SubmitScanAsync(Observation("SYN-SECRET-TEXT"), CancellationToken.None);

        Assert.Contains("body.camera_count: Input should be a valid integer", result.Message);
        Assert.DoesNotContain("SYN-SECRET-TEXT", result.Message);
    }

    [Fact]
    public async Task Commit_outcome_unknown_is_retried_with_the_same_event_and_is_never_a_success()
    {
        var handler = new RecordingHandler((_, _) => Error(500, "commit_outcome_unknown"));

        var result = await FakeStation.Over(handler, retries: 2).Api.SubmitScanAsync(Observation(), CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Single(handler.Requests.Select(request => request.Body).Distinct());
        Assert.Equal((ApiOutcome.Unknown, "commit_outcome_unknown"), (result.Outcome, result.ErrorCode));
        Assert.False(result.IsConfirmed);
    }

    [Fact]
    public async Task Timeout_is_an_unknown_outcome()
    {
        var handler = new RecordingHandler((_, _) => throw new TaskCanceledException("synthetic timeout"));

        var result = await FakeStation.Over(handler, retries: 1).Api.SubmitScanAsync(Observation(), CancellationToken.None);

        Assert.Equal(ApiOutcome.Unknown, result.Outcome);
        Assert.Equal("Backend did not respond in time.", result.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task Success_status_with_a_body_that_is_not_understood_is_unknown(string body)
    {
        var handler = new RecordingHandler((_, _) => Response(HttpStatusCode.Created, body));

        var result = await FakeStation.Over(handler, retries: 1).Api.SubmitScanAsync(Observation(), CancellationToken.None);

        Assert.Equal(ApiOutcome.Unknown, result.Outcome);
        Assert.Null(result.Value);
    }

    [Theory]
    [InlineData("\"result\":\"PASS\"", "\"result\":\"GREEN\"")]
    [InlineData("\"result\":\"PASS\"", "\"result\":1")]
    [InlineData("\"result\":\"PASS\",", "")]
    [InlineData("\"replayed\":false", "\"replayed\":\"no\"")]
    [InlineData("\"barcode_claim\":\"FIRST_OCCURRENCE\"", "\"barcode_claim\":\"MAYBE\"")]
    public async Task Unknown_values_and_missing_members_are_not_guessed(string original, string replacement)
    {
        var handler = new RecordingHandler((request, _) => Response(
            HttpStatusCode.Created, Scan(request, "PASS").Replace(original, replacement)));

        var result = await FakeStation.Over(handler, retries: 0).Api.SubmitScanAsync(Observation(), CancellationToken.None);

        Assert.Equal(ApiOutcome.Unknown, result.Outcome);
    }

    [Fact]
    public async Task Nothing_is_sent_when_fake_mode_is_not_enabled()
    {
        var handler = new RecordingHandler((request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS")));
        var api = FakeStation.Over(handler, enabled: false).Api;

        var scan = await api.SubmitScanAsync(Observation(), CancellationToken.None);
        var warnings = await api.GetWarningsAsync(50, null, CancellationToken.None);
        var start = await api.StartDispatchAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.All(
            new[] { scan.Outcome, warnings.Outcome, start.Outcome }, outcome => Assert.Equal(ApiOutcome.Refused, outcome));
        Assert.Equal("business_api_not_configured", scan.ErrorCode);
    }

    [Theory]
    [InlineData(0xD800, true)]
    [InlineData(0xDC00, false)]
    public async Task Text_that_cannot_be_sent_unchanged_is_not_sent_at_all(int loneSurrogate, bool atEnd)
    {
        var barcode = atEnd ? "SYN" + (char)loneSurrogate : (char)loneSurrogate + "SYN";
        var handler = new RecordingHandler((request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS")));

        var result = await FakeStation.Over(handler).Api.SubmitScanAsync(Observation(barcode), CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal((ApiOutcome.Refused, "unencodable_text"), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task Caller_cancellation_propagates_and_is_not_retried()
    {
        using var cts = new CancellationTokenSource();
        var handler = new RecordingHandler((_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => FakeStation.Over(handler, retries: 5).Api.SubmitScanAsync(Observation(), cts.Token));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Dispatch_requests_carry_the_attempt_id_and_the_outcome_names_of_the_backend()
    {
        var handler = new RecordingHandler(RedBackend());
        var api = FakeStation.Over(handler).Api;
        var (eventId, attempt) = (Guid.NewGuid(), Guid.NewGuid());

        var start = await api.StartDispatchAsync(eventId, attempt, CancellationToken.None);
        foreach (var report in Enum.GetValues<DispatchReport>())
        {
            await api.ReportDispatchResultAsync(eventId, attempt, report, CancellationToken.None);
        }

        Assert.True(start.Value!.Authorised);
        Assert.Equal(RejectState.Dispatching, start.Value.RejectRequest.State);
        Assert.Equal($"/api/v1/internal/fake/reject-requests/{eventId}/dispatch-start", handler.Requests[0].PathAndQuery);
        Assert.Equal($$"""{"attempt_id":"{{attempt}}"}""", handler.Requests[0].Body);
        Assert.Equal(
            ["DISPATCHED", "DISPATCH_FAILED", "UNCERTAIN"],
            handler.To(HttpMethod.Post, "/dispatch-result").Select(r => r.Json.GetProperty("outcome").GetString()));
        Assert.All(handler.To(HttpMethod.Post, "/dispatch-result"), r => Assert.Equal(attempt, AttemptOf(r)));
    }

    [Fact]
    public async Task Warnings_and_context_are_read_with_get_and_the_cursor_is_escaped()
    {
        var factory = Guid.NewGuid();
        var handler = new RecordingHandler((request, _) => request.Path switch
        {
            var p when p.EndsWith("/warnings") => Response(HttpStatusCode.OK, Warnings([Guid.NewGuid()], 7, true, "abc-_=")),
            var p when p.EndsWith("/history-setting") => Response(HttpStatusCode.OK, """{"enabled":false,"changed_at":"2026-10-13T08:00:00Z"}"""),
            var p when p.EndsWith("/factories") => Response(HttpStatusCode.OK, $$"""[{"id":"{{factory}}","code":"F1","name":"Synthetic factory","created_at":"2026-10-13T08:00:00Z"}]"""),
            var p when p.EndsWith("/products") => Response(HttpStatusCode.OK, $$"""[{"id":"{{Product}}","factory_id":"{{factory}}","code":"P1","name":"Synthetic product","created_at":"2026-10-13T08:00:00Z"}]"""),
            _ => Response(HttpStatusCode.OK, "[]"),
        });
        var api = FakeStation.Over(handler).Api;

        var page = await api.GetWarningsAsync(25, "a+b/c=", CancellationToken.None);
        var history = await api.GetHistorySettingAsync(CancellationToken.None);
        var factories = await api.GetFactoriesAsync(CancellationToken.None);
        var products = await api.GetProductsAsync(factory, CancellationToken.None);
        var batches = await api.GetBatchesAsync(factory, CancellationToken.None);

        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal("/api/v1/internal/fake/reject-requests/warnings?limit=25&cursor=a%2Bb%2Fc%3D", handler.Requests[0].PathAndQuery);
        Assert.Equal((7, true, "abc-_="), (page.Value!.TotalCount, page.Value.HasMore, page.Value.NextCursor));
        Assert.Equal(RejectWarning.NotDispatched, Assert.Single(page.Value.Items).Warning);
        Assert.False(history.Value!.Enabled);
        Assert.Equal("F1", Assert.Single(factories.Value!.Items).Code);
        Assert.Equal((Product, factory), (products.Value!.Items[0].Id, products.Value.Items[0].FactoryId));
        Assert.Empty(batches.Value!.Items);
        Assert.Equal($"/api/v1/factories/{factory}/batches", handler.Requests[4].PathAndQuery);
    }
}
