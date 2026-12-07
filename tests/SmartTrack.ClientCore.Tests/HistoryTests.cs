using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.History;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The History tab's ClientCore part (Phase 1.1G-M3-2), without a backend or a window: the
/// request, the reading of the M3-1 answer through FakeScanApiClient, the paging sequence and
/// the text shown. The real backend is used in <see cref="HistoryIntegrationTests"/>.
/// </summary>
public class HistoryTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid Batch = Guid.Parse("00000000-0000-4000-8003-000000000001");
    private static readonly Guid ProductA = Guid.Parse("00000000-0000-4000-8001-000000000001");

    // --- a page in the committed M3-1 shape (backend/app/api/history.py) ----------------------

    private static JsonObject Scan(int n, string recorded, string result = "RED", JsonArray? values = null, JsonArray? reasons = null,
        Guid? batch = null, Guid? product = null) => new()
    {
        ["source_event_id"] = $"00000000-0000-4000-9000-{n:D12}",
        ["recorded_at"] = recorded,
        ["captured_at"] = "2026-01-02T03:04:05.123456Z",
        ["factory_id"] = Guid.NewGuid().ToString(),
        ["factory_code"] = "F1",
        ["product_id"] = (product ?? ProductA).ToString(),
        ["product_code"] = "P-A",
        ["product_name"] = "Synthetic A",
        ["batch_id"] = (batch ?? Batch).ToString(),
        ["batch_code"] = "B1",
        ["barcode"] = "00114503",
        ["camera_score"] = "85.50",
        ["camera_count"] = 12,
        ["result"] = result,
        ["reasons"] = reasons ?? (result == "RED" ? new JsonArray("DUPLICATE", "LOW_SCORE") : new JsonArray()),
        ["reject_request_state"] = result == "RED" ? "DISPATCH_FAILED" : null,
        ["profile_version_id"] = Guid.NewGuid().ToString(),
        ["profile_version_number"] = 2,
        ["score_threshold"] = "30.50",
        ["expected_camera_count"] = 12,
        ["camera_fields"] = new JsonArray(new JsonObject { ["position"] = 30, ["name"] = "SAP", ["value"] = "00114503" }),
        ["camera_field_issues"] = new JsonArray(new JsonObject { ["position"] = 44, ["name"] = null, ["code"] = "SEGMENT_EMPTY" }),
        ["fixed_fields"] = new JsonArray(new JsonObject
        {
            ["name"] = "Line", ["value"] = "A", ["scope"] = "BATCH", ["custom_field_id"] = Guid.NewGuid().ToString(), ["version"] = 1,
        }),
        ["column_values"] = values ?? new JsonArray(
            new JsonObject { ["present"] = true, ["value"] = "00114503" },
            new JsonObject { ["present"] = false, ["value"] = null },
            new JsonObject { ["present"] = true, ["value"] = "A" }),
        ["other_fields"] = new JsonArray(new JsonObject { ["source"] = "CAMERA", ["name"] = "Late", ["value"] = "L" }),
    };

    private static JsonObject Page(bool hasMore, params JsonObject[] items) => new()
    {
        ["view"] = "BATCH",
        ["columns"] = new JsonArray(
            new JsonObject { ["source"] = "CAMERA", ["name_key"] = "sap", ["display_name"] = "SAP", ["ordinal"] = 3 },
            new JsonObject { ["source"] = "CAMERA", ["name_key"] = "brand", ["display_name"] = "Brand", ["ordinal"] = 4 },
            new JsonObject { ["source"] = "FIXED", ["name_key"] = "line", ["display_name"] = "Line", ["ordinal"] = 5 }),
        ["column_set_version"] = 5,
        ["items"] = new JsonArray(items),
        ["has_more"] = hasMore,
        ["next_cursor"] = hasMore ? "aDF8cursor" : null,
    };

    private static JsonObject AllPage(params JsonObject[] items) => new()
    {
        ["view"] = "ALL", ["columns"] = new JsonArray(), ["column_set_version"] = null,
        ["items"] = new JsonArray([.. items.Select(item => { item["column_values"] = new JsonArray(); return (JsonNode)item; })]),
        ["has_more"] = false, ["next_cursor"] = null,
    };

    /// <summary>Reads a page through the real client (its JSON options and outcome rules).</summary>
    private static async Task<ApiResult<HistoryPageView>> Through(JsonObject page, HistoryQuery? query = null)
    {
        var handler = new RecordingHandler((_, _) => Response(HttpStatusCode.OK, page.ToJsonString()));
        return await FakeStation.Over(handler).Api.GetHistoryAsync(query ?? new HistoryQuery { BatchId = Batch }, null, None);
    }

    private static ApiResult<HistoryPageView> Confirmed(JsonObject page) =>
        Through(page).GetAwaiter().GetResult();

    // --- reading the answer ---------------------------------------------------------------------

    [Fact]
    public async Task A_backend_page_reads_through_the_client_keeping_text_values_exact()
    {
        var result = await Through(Page(false, Scan(1, "2026-03-04T05:06:07.123456Z")));

        Assert.True(result.IsConfirmed);
        var page = result.Value!;
        var scan = Assert.Single(page.Items);
        Assert.Equal(HistoryViewKind.Batch, page.View);
        Assert.Equal([FieldSource.Camera, FieldSource.Camera, FieldSource.Fixed], page.Columns.Select(c => c.Source));
        Assert.Equal(("85.50", "30.50", "00114503"), (scan.CameraScore, scan.ScoreThreshold, scan.Barcode));
        Assert.Equal([RedReason.Duplicate, RedReason.LowScore], scan.Reasons);
        Assert.Equal(RejectState.DispatchFailed, scan.RejectRequestState);
        Assert.Equal(1234560, (int)(scan.RecordedAt.Ticks % TimeSpan.TicksPerSecond));
        Assert.Null(scan.CameraFieldIssues[0].Name);
    }

    [Fact]
    public async Task A_null_where_a_value_is_required_is_an_answer_not_understood_never_shown()
    {
        var bad = Page(false, Scan(1, "2026-03-04T05:06:07Z"));
        bad["items"]![0]!["camera_score"] = null;

        var result = await Through(bad);

        Assert.Equal(ApiOutcome.Unknown, result.Outcome);
        Assert.Null(result.Value);
    }

    // --- request --------------------------------------------------------------------------------

    [Fact]
    public void The_request_sends_every_filter_exactly_and_the_barcode_byte_for_byte()
    {
        var query = new HistoryQuery
        {
            BatchId = Batch,
            RecordedFrom = new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.FromHours(8)),
            RecordedTo = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
            Barcode = " Syn+0011 4503&x ",
            Result = ScanResult.NoRead,
            Reason = RedReason.CountTooShort,
            PageSize = 50,
        };

        Assert.Equal(
            $"api/v1/history/scans?batch_id={Batch}&recorded_from=2026-01-01T00%3A00%3A00.000000Z"
            + "&recorded_to=2026-01-02T00%3A00%3A00.000000Z&barcode=%20Syn%2B0011%204503%26x%20&result=NO_READ"
            + "&reason=COUNT_TOO_SHORT&limit=50&cursor=abc%3D",
            query.Path("abc="));
        Assert.Equal("api/v1/history/scans?limit=100", new HistoryQuery().Path(null));
        Assert.Equal($"api/v1/history/scans?product_id={ProductA}&barcode=SYN-abc&limit=100",
            new HistoryQuery { ProductId = ProductA, Barcode = "SYN-abc" }.Path(null));
    }

    [Fact]
    public async Task The_client_sends_one_get_with_the_exact_query_and_logs_only_the_route()
    {
        var handler = new RecordingHandler((_, _) => Response(HttpStatusCode.OK, AllPage().ToJsonString()));
        var logger = new CapturingLogger();
        var api = new FakeScanApiClient(
            new HttpClient(handler) { BaseAddress = new Uri(FakeStation.BaseUrl) },
            Options.Create(new ClientOptions { Environment = "Test", ApiBaseUrl = FakeStation.BaseUrl, FakeScanEnabled = true }),
            new BackendLink(TimeProvider.System), logger);
        var secret = "SYN-SECRET-0042";

        var result = await api.GetHistoryAsync(new HistoryQuery { Barcode = secret }, "cur", None);

        var request = Assert.Single(handler.Requests);
        Assert.True(result.IsConfirmed);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"/api/v1/history/scans?barcode={secret}&limit=100&cursor=cur", request.PathAndQuery);
        Assert.Equal("", request.Body);
        Assert.DoesNotContain(logger.Lines, line => line.Contains(secret, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "batch_not_found", ApiOutcome.Refused, 1)]
    [InlineData(HttpStatusCode.Conflict, "history_columns_changed", ApiOutcome.Refused, 1)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "validation_error", ApiOutcome.Refused, 1)]
    [InlineData(HttpStatusCode.InternalServerError, "internal_error", ApiOutcome.Unknown, 3)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "service_unavailable", ApiOutcome.Unknown, 3)]
    public async Task Outcomes_are_classified_like_every_read_and_retried_only_when_unknown(
        HttpStatusCode status, string code, ApiOutcome outcome, int attempts)
    {
        var handler = new RecordingHandler((_, _) => Response(status, $"{{\"error_code\":\"{code}\",\"message\":\"m\",\"correlation_id\":\"c\"}}"));

        var result = await FakeStation.Over(handler).Api.GetHistoryAsync(new HistoryQuery(), null, None);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(attempts, handler.Requests.Count);
    }

    [Fact]
    public async Task With_fake_mode_off_nothing_is_sent()
    {
        var handler = new RecordingHandler((_, _) => Response(HttpStatusCode.OK, AllPage().ToJsonString()));

        var result = await FakeStation.Over(handler, enabled: false).Api.GetHistoryAsync(new HistoryQuery(), null, None);

        Assert.Equal(ApiOutcome.Refused, result.Outcome);
        Assert.Equal("business_api_not_configured", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public void A_page_size_outside_the_backends_range_is_caught_before_sending(int size) =>
        Assert.NotNull(new HistoryQuery { PageSize = size }.Problem());

    [Fact]
    public void An_empty_or_reversed_range_an_empty_barcode_and_a_nul_are_caught_before_sending()
    {
        var t = DateTimeOffset.UtcNow;
        Assert.NotNull(new HistoryQuery { RecordedFrom = t, RecordedTo = t }.Problem());
        Assert.NotNull(new HistoryQuery { RecordedFrom = t, RecordedTo = t.AddTicks(-1) }.Problem());
        Assert.NotNull(new HistoryQuery { Barcode = "" }.Problem());
        Assert.NotNull(new HistoryQuery { Barcode = "A\0B" }.Problem());
        Assert.NotNull(new HistoryQuery { Barcode = new string('x', 257) }.Problem());
        Assert.Null(new HistoryQuery { Barcode = " " }.Problem());
        Assert.Null(new HistoryQuery { RecordedFrom = t, RecordedTo = t.AddTicks(10) }.Problem());
    }

    // --- browser --------------------------------------------------------------------------------

    private sealed class Backend
    {
        public Queue<Func<ApiResult<HistoryPageView>>> Answers { get; } = new();
        public List<(HistoryQuery Query, string? Cursor)> Calls { get; } = [];
        public TaskCompletionSource? Hold { get; set; }

        public async Task<ApiResult<HistoryPageView>> Load(HistoryQuery query, string? cursor, CancellationToken token)
        {
            Calls.Add((query, cursor));
            var answer = Answers.Dequeue();
            if (Hold is { } hold)
            {
                Hold = null;
                await hold.Task;
            }

            return answer();
        }
    }

    private static readonly HistoryQuery BatchQuery = new() { BatchId = Batch, PageSize = 2 };

    [Fact]
    public async Task Pages_are_appended_in_order_and_load_more_uses_the_backends_cursor()
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(3, "2026-03-04T05:06:09Z"), Scan(2, "2026-03-04T05:06:08Z"))));
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(1, "2026-03-04T05:06:07Z"))));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        var sequence = browser.Sequence;
        await browser.LoadMoreAsync(None);
        await browser.LoadMoreAsync(None);  // nothing more: no request

        Assert.Equal(3, browser.Rows.Count);
        Assert.Equal([null, "aDF8cursor"], backend.Calls.Select(c => c.Cursor));
        Assert.Equal(HistoryState.Loaded, browser.State);
        Assert.False(browser.HasMore);
        Assert.False(browser.CanLoadMore);
        Assert.Equal(sequence, browser.Sequence);  // paging never starts a new sequence
        Assert.Equal(["SAP", "Brand", "Line"], browser.Columns.Select(c => c.DisplayName));
    }

    [Fact]
    public async Task Refresh_starts_again_from_the_first_page_with_the_same_filters()
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(3, "2026-03-04T05:06:09Z"))));
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(4, "2026-03-04T05:06:10Z"), Scan(3, "2026-03-04T05:06:09Z"))));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        var first = browser.Sequence;
        await browser.RefreshAsync(None);

        Assert.Equal([(BatchQuery, (string?)null), (BatchQuery, null)], backend.Calls);
        Assert.True(browser.Sequence > first);
        Assert.Equal(2, browser.Rows.Count);
    }

    [Fact]
    public async Task An_answer_to_an_older_search_is_ignored()
    {
        var backend = new Backend { Hold = new TaskCompletionSource() };
        var held = backend.Hold;
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(9, "2026-03-04T05:06:09Z"))));
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(1, "2026-03-04T05:06:07Z"))));
        var browser = new HistoryBrowser(backend.Load);

        var old = browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadFirstAsync(BatchQuery with { Result = ScanResult.Red }, None);
        held.SetResult();
        await old;

        Assert.Equal(Guid.Parse("00000000-0000-4000-9000-000000000001"), Assert.Single(browser.Rows).SourceEventId);
        Assert.Equal(ScanResult.Red, browser.Query!.Result);
    }

    [Fact]
    public async Task An_unknown_outcome_keeps_the_rows_and_the_cursor_and_a_retry_adds_the_page_once()
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(3, "2026-03-04T05:06:09Z"), Scan(2, "2026-03-04T05:06:08Z"))));
        backend.Answers.Enqueue(() => new(ApiOutcome.Unknown, null, null, null, "Backend is not reachable.", 3));
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(1, "2026-03-04T05:06:07Z"))));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadMoreAsync(None);
        var afterFailure = (browser.State, browser.Rows.Count, browser.NextCursor, browser.CanLoadMore);
        await browser.LoadMoreAsync(None);

        Assert.Equal((HistoryState.Failed, 2, "aDF8cursor", true), afterFailure);
        Assert.Equal(3, browser.Rows.Count);
        Assert.Equal(backend.Calls[1], backend.Calls[2]);
    }

    [Theory]
    [InlineData(409, "history_columns_changed")]
    [InlineData(422, "validation_error")]
    public async Task A_refused_next_page_asks_for_a_refresh_and_keeps_what_was_shown(int status, string code)
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(3, "2026-03-04T05:06:09Z"))));
        backend.Answers.Enqueue(() => new(ApiOutcome.Refused, null, status, code, $"HTTP {status} {code}.", 1));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadMoreAsync(None);
        await browser.LoadMoreAsync(None);

        Assert.Equal(HistoryState.RestartNeeded, browser.State);
        Assert.Contains("Press Refresh", browser.Message);
        Assert.Single(browser.Rows);
        Assert.Equal(2, backend.Calls.Count);
        Assert.False(browser.CanLoadMore);
    }

    [Fact]
    public async Task A_refused_first_page_says_why_and_a_vanished_batch_or_product_is_named()
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => new(ApiOutcome.Refused, null, 404, "batch_not_found", "HTTP 404.", 1));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);

        Assert.Equal(HistoryState.Failed, browser.State);
        Assert.Contains("no longer exists", browser.Message);
    }

    public static IEnumerable<object[]> Inconsistencies =>
    [
        ["a scan listed twice"],
        ["rows out of order"],
        ["the pinned columns changed"],
        ["a malformed row"],
        ["RED without a reason"],
        ["a row of another Batch"],
    ];

    [Theory]
    [MemberData(nameof(Inconsistencies))]
    public async Task An_inconsistent_next_page_is_not_appended(string problem)
    {
        var second = problem switch
        {
            "a scan listed twice" => Page(false, Scan(3, "2026-03-04T05:06:01Z")),
            "rows out of order" => Page(false, Scan(1, "2026-03-04T05:06:59Z")),
            "the pinned columns changed" => Page(false, Scan(1, "2026-03-04T05:06:01Z")).Also(p => p["column_set_version"] = 6),
            "a malformed row" => Page(false, Scan(1, "2026-03-04T05:06:01Z", values: new JsonArray(new JsonObject { ["present"] = true, ["value"] = "x" }))),
            "RED without a reason" => Page(false, Scan(1, "2026-03-04T05:06:01Z", reasons: new JsonArray())),
            _ => Page(false, Scan(1, "2026-03-04T05:06:01Z", batch: Guid.NewGuid())),
        };
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(3, "2026-03-04T05:06:09Z"))));
        backend.Answers.Enqueue(() => Confirmed(second));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadMoreAsync(None);

        Assert.Equal(HistoryState.Failed, browser.State);
        Assert.Contains("Nothing was added", browser.Message);
        Assert.Single(browser.Rows);
    }

    [Fact]
    public async Task A_page_whose_view_does_not_match_the_batch_filter_is_not_shown()
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(1, "2026-03-04T05:06:07Z"))));  // BATCH view
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(new HistoryQuery(), None);  // no Batch filter

        Assert.Equal(HistoryState.Failed, browser.State);
        Assert.Empty(browser.Rows);
    }

    [Fact]
    public async Task An_invalid_query_sends_nothing_and_says_why()
    {
        var backend = new Backend();
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(new HistoryQuery { Barcode = "" }, None);

        Assert.Empty(backend.Calls);
        Assert.Equal(HistoryState.NotLoaded, browser.State);
        Assert.Contains("Barcode", browser.Message);
    }

    [Fact]
    public async Task An_empty_result_says_history_off_scans_are_never_listed()
    {
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(AllPage()));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(new HistoryQuery(), None);

        Assert.Equal(HistoryState.Loaded, browser.State);
        Assert.Contains("No recorded scan matches", browser.Message);
        Assert.Contains("History was OFF", browser.Message);
    }

    [Fact]
    public async Task The_tab_keeps_at_most_5000_rows_and_then_stops_loading()
    {
        var backend = new Backend();
        var start = new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero);
        var query = new HistoryQuery { PageSize = 500 };
        for (var page = 0; page < 11; page++)
        {
            var first = page * 500;
            backend.Answers.Enqueue(() =>
            {
                var items = Enumerable.Range(first, 500)
                    .Select(n => Scan(n + 1, start.AddSeconds(-n).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), result: "PASS"))
                    .ToArray();
                var json = AllPage(items);
                json["has_more"] = true;
                json["next_cursor"] = $"c{first}";
                return Confirmed(json);
            });
        }

        var browser = new HistoryBrowser(backend.Load);
        await browser.LoadFirstAsync(query, None);
        while (browser.CanLoadMore)
        {
            await browser.LoadMoreAsync(None);
        }

        Assert.Equal(HistoryBrowser.MaxRows, browser.Rows.Count);
        Assert.True(browser.AtRowLimit);
        Assert.Equal(10, backend.Calls.Count);
        Assert.Contains("the most this tab keeps", browser.Message);
    }

    // --- order by recorded time AND event ID (Luna P2-1) ------------------------------------------

    [Fact]
    public async Task Equal_recorded_times_across_a_page_boundary_are_accepted_in_event_id_order()
    {
        const string Tie = "2026-03-04T05:06:07.123456Z";
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(9, "2026-03-04T05:06:08Z"), Scan(5, Tie))));
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(4, Tie), Scan(3, Tie))));  // same time, lower IDs
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadMoreAsync(None);

        Assert.Equal(HistoryState.Loaded, browser.State);
        Assert.Equal(4, browser.Rows.Count);
    }

    [Fact]
    public async Task An_equal_recorded_time_with_a_higher_event_id_after_the_boundary_is_out_of_order()
    {
        const string Tie = "2026-03-04T05:06:07.123456Z";
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(9, "2026-03-04T05:06:08Z"), Scan(5, Tie))));
        backend.Answers.Enqueue(() => Confirmed(Page(false, Scan(6, Tie))));  // same time, higher ID: backwards
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadMoreAsync(None);

        Assert.Equal(HistoryState.Failed, browser.State);
        Assert.Contains("rows out of order", browser.Message);
        Assert.Equal(2, browser.Rows.Count);
    }

    [Fact]
    public void Event_id_order_is_the_backends_uuid_byte_order_not_dotnets_guid_comparison()
    {
        // PostgreSQL orders UUIDs byte by byte (their hexadecimal text); System.Guid compares
        // its first fields as integers in another byte order. Here they disagree.
        var low = Guid.Parse("00000001-0000-4000-8000-0000000000ff");
        var high = Guid.Parse("00000100-0000-4000-8000-000000000000");
        var at = DateTimeOffset.UnixEpoch;
        var page = Confirmed(Page(false, Scan(1, "2026-03-04T05:06:07Z"))).Value!;
        var older = page.Items[0] with { SourceEventId = low, RecordedAt = at };
        var newer = page.Items[0] with { SourceEventId = high, RecordedAt = at };

        Assert.True(HistoryBrowser.ComesAfter(older, newer));
        Assert.False(HistoryBrowser.ComesAfter(newer, older));
    }

    // --- explicit nulls for required collections (Luna P2-2) --------------------------------------

    [Theory]
    [InlineData("items")]
    [InlineData("columns")]
    [InlineData("reasons")]
    [InlineData("column_values")]
    [InlineData("camera_fields")]
    [InlineData("other_fields")]
    public async Task An_explicit_null_for_a_required_collection_is_an_answer_not_understood(string member)
    {
        var page = Page(false, Scan(1, "2026-03-04T05:06:07Z"));
        if (member is "items" or "columns")
        {
            page[member] = null;
        }
        else
        {
            page["items"]![0]![member] = null;
        }

        var result = await Through(page);

        Assert.Equal(ApiOutcome.Unknown, result.Outcome);
        Assert.Null(result.Value);
    }

    public static IEnumerable<object[]> NullMembers =>
    [
        ["items"], ["columns"], ["reasons"], ["column_values"], ["camera_fields"], ["camera_field_issues"],
        ["fixed_fields"], ["other_fields"], ["barcode"], ["camera_score"],
    ];

    [Theory]
    [MemberData(nameof(NullMembers))]
    public async Task A_later_page_with_a_null_required_member_fails_safely_and_keeps_what_was_shown(string member)
    {
        var good = Confirmed(Page(false, Scan(2, "2026-03-04T05:06:06Z"))).Value!;
        var item = good.Items[0];
        var malformed = member switch
        {
            "items" => good with { Items = null! },
            "columns" => good with { Columns = null! },
            _ => good with
            {
                Items =
                [
                    member switch
                    {
                        "reasons" => item with { Reasons = null! },
                        "column_values" => item with { ColumnValues = null! },
                        "camera_fields" => item with { CameraFields = null! },
                        "camera_field_issues" => item with { CameraFieldIssues = null! },
                        "fixed_fields" => item with { FixedFields = null! },
                        "other_fields" => item with { OtherFields = null! },
                        "barcode" => item with { Barcode = null! },
                        _ => item with { CameraScore = null! },
                    },
                ],
            },
        };
        var backend = new Backend();
        backend.Answers.Enqueue(() => Confirmed(Page(true, Scan(3, "2026-03-04T05:06:09Z"))));
        backend.Answers.Enqueue(() => new(ApiOutcome.Confirmed, malformed, 200, null, "OK", 1));
        var browser = new HistoryBrowser(backend.Load);

        await browser.LoadFirstAsync(BatchQuery, None);
        await browser.LoadMoreAsync(None);

        Assert.Equal(HistoryState.Failed, browser.State);
        Assert.Contains("Nothing was added", browser.Message);
        Assert.Single(browser.Rows);
        Assert.Equal("aDF8cursor", browser.NextCursor);  // the cursor is kept: Load more can be tried again
        Assert.True(browser.CanLoadMore);
    }

    // --- UTC bounds and column widths ---------------------------------------------------------

    [Fact]
    public void An_unticked_bound_sends_nothing_whatever_the_picker_holds_and_a_ticked_one_is_exact_utc()
    {
        var shown = DateTime.SpecifyKind(new DateTime(2026, 10, 16, 0, 0, 0), DateTimeKind.Local);

        Assert.Null(HistoryQuery.UtcBound(false, shown));
        var sent = HistoryQuery.UtcBound(true, shown)!.Value;
        Assert.Equal((new DateTime(2026, 10, 16, 0, 0, 0), TimeSpan.Zero), (sent.DateTime, sent.Offset));
        Assert.Equal("api/v1/history/scans?limit=100", new HistoryQuery { RecordedFrom = HistoryQuery.UtcBound(false, shown) }.Path(null));
    }

    [Theory]
    [InlineData(165, 96, 165)]
    [InlineData(165, 288, 495)]
    [InlineData(90, 144, 135)]
    [InlineData(130, 288, 390)]
    [InlineData(165, 0, 165)]
    public void Column_widths_follow_the_lists_dpi(int design, int dpi, int expected) =>
        Assert.Equal(expected, HistoryColumnLayout.Scaled(design, dpi));

    [Fact]
    public void Every_core_column_has_a_design_width_and_the_values_that_matter_have_room()
    {
        Assert.Equal(HistoryPresentation.CoreHeaders.Count, HistoryColumnLayout.CoreDesignWidths.Count);
        Assert.All(HistoryColumnLayout.CoreDesignWidths, width => Assert.True(width > 0));
        int Width(string header) => HistoryColumnLayout.CoreDesignWidths[HistoryPresentation.CoreHeaders.ToList().IndexOf(header)];
        // "2026-10-16 01:33:55.437" and "Recorded (UTC+08:00)" at the 9 pt design font need about 150 px.
        Assert.True(Width("Recorded (UTC+08:00)") >= 150 && Width("Captured (UTC+08:00)") >= 150);
        Assert.True(Width("Camera Score") >= 90 && Width("Score Threshold") >= 100);
        Assert.True(HistoryColumnLayout.FieldDesignWidth >= 120);  // "CAMERA: Brand", "FIXED: Line"
    }

    [Fact]
    public void Scaling_is_applied_once_from_the_design_width_never_on_a_scaled_width()
    {
        var once = HistoryColumnLayout.Scaled(165, 288);

        Assert.Equal(495, once);
        Assert.Equal(once, HistoryColumnLayout.Scaled(165, 288));  // a rebuild at the same DPI gives the same width
        Assert.NotEqual(once, HistoryColumnLayout.Scaled(once, 288));  // feeding a scaled width back would triple it again
    }

    // --- presentation ---------------------------------------------------------------------------

    [Fact]
    public void Rows_show_recorded_values_site_times_labelled_sources_and_explicit_missing_values()
    {
        var page = Confirmed(Page(false, Scan(1, "2026-03-04T13:06:07.987654+08:00"))).Value!;
        var scan = page.Items[0];

        var cells = HistoryPresentation.Cells(scan);

        Assert.Equal(["CAMERA: SAP", "CAMERA: Brand", "FIXED: Line"], page.Columns.Select(HistoryPresentation.Header));
        // Shown in site time (Singapore), like the Excel export: 13:06 at +08:00 stays 13:06.
        Assert.Equal("2026-03-04 13:06:07.987", cells[0]);
        Assert.Equal(["Recorded (UTC+08:00)", "Captured (UTC+08:00)"], HistoryPresentation.CoreHeaders.Take(2));
        Assert.Equal(["00114503", "85.50", "12", "30.50"], new[] { cells[5], cells[6], cells[7], cells[8] });
        Assert.Equal(["RED", "DUPLICATE; LOW_SCORE", "DISPATCH_FAILED"], new[] { cells[10], cells[11], cells[12] });
        Assert.Equal("Operator", HistoryPresentation.CoreHeaders[13]);
        Assert.Equal(HistoryPresentation.Missing, cells[13]);
        Assert.Equal("synthetic-operator", HistoryPresentation.Cells(scan with { Operator = "synthetic-operator" })[13]);
        // The scan-time SAP snapshot (SAP, DN, Customer, Carton extra) follows the operator; none was recorded here.
        Assert.Equal(Enumerable.Repeat(HistoryPresentation.Missing, 4), cells.Skip(14).Take(4));
        Assert.Equal(["113322", "S1", "C1", "6892629"], HistoryPresentation.Cells(scan with
            { SapCode = "113322", DnNumber = "S1", Customer = "C1", CartonExtra = "6892629" }).Skip(14).Take(4));
        Assert.Equal(["00114503", HistoryPresentation.Missing, "A"], cells.Skip(18).Take(3));
        Assert.Equal("CAMERA: Late=L Incomplete traceability: 1 issue(s)", cells[^1]);
        Assert.Equal(HistoryRowColour.Red, HistoryPresentation.Colour(scan.Result));
        Assert.Equal(HistoryPresentation.CoreHeaders.Count + page.Columns.Count + 1, cells.Count);
    }

    [Fact]
    public void A_dispatched_state_never_reads_as_a_physical_rejection_and_no_read_has_its_own_colour()
    {
        Assert.Contains("not a confirmed physical rejection", HistoryPresentation.RejectStatus(RejectState.Dispatched));
        Assert.Equal("", HistoryPresentation.RejectStatus(null));
        Assert.Equal(HistoryRowColour.NoRead, HistoryPresentation.Colour(ScanResult.NoRead));
        Assert.Equal(HistoryRowColour.Pass, HistoryPresentation.Colour(ScanResult.Pass));
        Assert.Equal("Fields (CAMERA / FIXED)", HistoryPresentation.AggregateHeader(HistoryViewKind.All));
        Assert.Equal("Other fields (CAMERA / FIXED)", HistoryPresentation.AggregateHeader(HistoryViewKind.Batch));
        Assert.Equal("", HistoryPresentation.Cell(new ColumnValueView { Present = true, Value = "" }));
    }

    [Fact]
    public void The_aggregate_keeps_camera_and_fixed_apart_and_a_scan_without_values_is_empty()
    {
        SourcedFieldView F(FieldSource source, string name, string value) => new() { Source = source, Name = name, Value = value };

        Assert.Equal("CAMERA: Brand=X; SAP=1 | FIXED: Brand=Y",
            HistoryPresentation.Aggregate([F(FieldSource.Camera, "Brand", "X"), F(FieldSource.Camera, "SAP", "1"), F(FieldSource.Fixed, "Brand", "Y")]));
        Assert.Equal("FIXED: Line=A", HistoryPresentation.Aggregate([F(FieldSource.Fixed, "Line", "A")]));
        Assert.Equal("", HistoryPresentation.Aggregate([]));
    }

    private sealed class CapturingLogger : ILogger<FakeScanApiClient>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}

internal static class HistoryJson
{
    public static JsonObject Also(this JsonObject node, Action<JsonObject> change)
    {
        change(node);
        return node;
    }
}
