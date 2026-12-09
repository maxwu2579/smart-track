using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.History;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The History Excel export download (Phase 1.1G-M3-3B) without a backend: the request sent, the
/// file written only when complete, every failure leaving the chosen file as it was, no retry,
/// one export at a time, and logs without the query or the path. In-memory handlers only.
/// </summary>
public sealed class HistoryExportTests : IDisposable
{
    private const string Secret = "SYN-SECRET-00114503";
    private static readonly Guid Batch = Guid.Parse("00000000-0000-4000-8003-000000000001");
    private static readonly Guid Product = Guid.Parse("00000000-0000-4000-8001-000000000001");

    // A minimal body with the ZIP signature: the client never parses the workbook, it keeps it.
    private static readonly byte[] Workbook = [0x50, 0x4B, 0x03, 0x04, .. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", "export-" + Guid.NewGuid().ToString("N"));

    public HistoryExportTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Destination(string name = "history.xlsx") => Path.Combine(_folder, name);

    private string[] Leftovers() => Directory.GetFiles(_folder, "*.partial");

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return respond(request, cancellationToken);
        }
    }

    private sealed class CapturingLogger : ILogger<HistoryExportClient>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add($"{logLevel} {formatter(state, exception)} {exception}");
            }
        }
    }

    private static HttpResponseMessage Xlsx(byte[] body, long? rows = 57, long? contentLength = null, string mediaType = HistoryExportClient.MediaType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        response.Content.Headers.ContentLength = contentLength ?? body.Length;
        if (rows is { } n)
        {
            response.Headers.Add(HistoryExportClient.RowsHeader, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return response;
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (HistoryExportClient Client, Handler Handler, CapturingLogger Log, BackendLink Link) Client(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, int timeoutSeconds = 300, bool enabled = true)
    {
        var handler = new Handler(respond);
        var log = new CapturingLogger();
        var link = new BackendLink(TimeProvider.System);
        var client = new HistoryExportClient(
            new HttpClient(handler) { BaseAddress = new Uri(FakeStation.BaseUrl), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new ClientOptions
            {
                Environment = "Test", ApiBaseUrl = FakeStation.BaseUrl, FakeScanEnabled = enabled, HistoryExportTimeoutSeconds = timeoutSeconds,
            }),
            link,
            log);
        return (client, handler, log, link);
    }

    private static HistoryQuery Applied => new()
    {
        BatchId = Batch,
        ProductId = Product,
        Result = ScanResult.Red,
        Reason = RedReason.LowScore,
        RecordedFrom = new DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.Zero),
        RecordedTo = new DateTimeOffset(2026, 10, 17, 8, 0, 0, TimeSpan.FromHours(8)),
        Barcode = Secret,
        PageSize = 50,
    };

    // --- the request ----------------------------------------------------------------------------

    [Fact]
    public void The_export_path_holds_exactly_the_filters_and_no_page_size_or_cursor()
    {
        Assert.Equal(
            "api/v1/history/scans/export.xlsx?batch_id=00000000-0000-4000-8003-000000000001&product_id=00000000-0000-4000-8001-000000000001"
            + "&recorded_from=2026-10-16T00%3A00%3A00.000000Z&recorded_to=2026-10-17T00%3A00%3A00.000000Z&barcode=SYN-SECRET-00114503"
            + "&result=RED&reason=LOW_SCORE",
            Applied.ExportPath());
        Assert.Equal("api/v1/history/scans/export.xlsx", new HistoryQuery().ExportPath());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(500)]
    [InlineData(0)]
    public void The_export_path_does_not_depend_on_the_page_size(int pageSize)
    {
        Assert.Equal(Applied.ExportPath(), (Applied with { PageSize = pageSize }).ExportPath());
        Assert.Null((Applied with { PageSize = pageSize }).FilterProblem());
    }

    [Fact]
    public void A_barcode_is_sent_exactly_escaped_with_case_spaces_and_leading_zeros()
    {
        var path = new HistoryQuery { Barcode = " 00a&B=c+%" }.ExportPath();
        Assert.Equal("api/v1/history/scans/export.xlsx?barcode=%2000a%26B%3Dc%2B%25", path);
    }

    [Fact]
    public void The_history_page_path_is_unchanged_by_the_export()
    {
        Assert.Equal(
            "api/v1/history/scans?batch_id=00000000-0000-4000-8003-000000000001&limit=100&cursor=a%2Bb",
            new HistoryQuery { BatchId = Batch }.Path("a+b"));
        Assert.Equal("api/v1/history/scans?limit=100", new HistoryQuery().Path(null));
    }

    [Fact]
    public async Task One_get_is_sent_with_the_applied_filters_and_a_correlation_id()
    {
        var (client, handler, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook)));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.True(result.Saved, result.Message);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/" + Applied.ExportPath(), request.RequestUri!.PathAndQuery);
        Assert.True(request.Headers.Contains(BackendHealthClient.CorrelationIdHeader));
        Assert.DoesNotContain("limit=", request.RequestUri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("cursor=", request.RequestUri.Query, StringComparison.Ordinal);
    }

    // --- success -----------------------------------------------------------------------------

    [Fact]
    public async Task A_complete_workbook_is_saved_byte_for_byte_and_no_temporary_file_stays()
    {
        var (client, _, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook, rows: 100_000)));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Saved, result.Outcome);
        Assert.Equal((100_000L, (long)Workbook.Length), (result.Rows!.Value, result.Bytes));
        Assert.Equal(Workbook, await File.ReadAllBytesAsync(Destination()));
        Assert.Contains("100,000 recorded scan(s)", result.Message, StringComparison.Ordinal);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task A_complete_workbook_replaces_an_existing_file_the_operator_chose_to_overwrite()
    {
        await File.WriteAllTextAsync(Destination(), "previous");
        var (client, _, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook)));

        Assert.True((await client.ExportAsync(Applied, Destination(), CancellationToken.None)).Saved);
        Assert.Equal(Workbook, await File.ReadAllBytesAsync(Destination()));
    }

    // --- refusals and failures: the chosen file is untouched ---------------------------------

    public static TheoryData<HttpStatusCode, string, HistoryExportOutcome, string> Refusals => new()
    {
        {
            HttpStatusCode.UnprocessableEntity,
            """{"error_code":"export_too_large","message":"The filters match 100001 recorded scans; an export holds at most 100000. Narrow the filters.","details":[{"field":"query","message":"matches 100001 rows; the limit is 100000"}]}""",
            HistoryExportOutcome.Refused, "Too many recorded scans for one export. The filters match 100001 recorded scans; an export holds at most 100000."
        },
        {
            HttpStatusCode.UnprocessableEntity,
            """{"error_code":"validation_error","message":"Request validation failed.","details":[{"field":"query.recorded_to","message":"must be later than recorded_from"}]}""",
            HistoryExportOutcome.Refused, "The backend refused the filters: query.recorded_to: must be later than recorded_from"
        },
        { HttpStatusCode.NotFound, """{"error_code":"not_found","message":"Batch not found."}""", HistoryExportOutcome.Refused, "no longer exists" },
        { HttpStatusCode.Forbidden, """{"error_code":"forbidden","message":"Forbidden"}""", HistoryExportOutcome.Refused, "loopback" },
        { HttpStatusCode.ServiceUnavailable, """{"error_code":"database_unavailable","message":"x"}""", HistoryExportOutcome.Unknown, "database is not available" },
        { HttpStatusCode.InternalServerError, "not json", HistoryExportOutcome.Unknown, "HTTP 500" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_refusal_is_explained_sent_once_and_leaves_the_chosen_file_as_it_was(
        HttpStatusCode status, string body, HistoryExportOutcome outcome, string expected)
    {
        await File.WriteAllTextAsync(Destination(), "previous valid workbook");
        var (client, handler, _, _) = Client((_, _) => Task.FromResult(Error(status, body)));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(outcome, result.Outcome);
        Assert.Contains(expected, result.Message, StringComparison.Ordinal);
        Assert.Contains("No file was saved", result.Message, StringComparison.Ordinal);
        Assert.Equal((int)status, result.StatusCode);
        Assert.Single(handler.Requests);
        Assert.Equal("previous valid workbook", await File.ReadAllTextAsync(Destination()));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task An_unreachable_backend_is_unknown_never_retried_and_writes_nothing()
    {
        var (client, handler, _, link) = Client((_, _) => throw new HttpRequestException("connection refused to http://127.0.0.1:1/?barcode=" + Secret));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Unknown, result.Outcome);
        Assert.Contains("not reachable", result.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
        Assert.False(File.Exists(Destination()));
        Assert.Empty(Leftovers());
        Assert.False(link.IsReachable);
    }

    [Fact]
    public async Task A_timeout_is_unknown_with_the_bound_never_retried_and_writes_nothing()
    {
        await File.WriteAllTextAsync(Destination(), "previous");
        var (client, handler, _, _) = Client(
            async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                return Xlsx(Workbook);
            },
            timeoutSeconds: 1);

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Unknown, result.Outcome);
        Assert.Contains("did not finish within 1 s", result.Message, StringComparison.Ordinal);
        Assert.Contains("not retried automatically", result.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
        Assert.Equal("previous", await File.ReadAllTextAsync(Destination()));
        Assert.Empty(Leftovers());
    }

    /// <summary>A body that sends some bytes, then waits (for cancellation) or fails.</summary>
    private sealed class StallingStream(byte[] first, Func<CancellationToken, Task> then) : Stream
    {
        private int _position;

        public TaskCompletionSource FirstSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < first.Length)
            {
                var count = Math.Min(buffer.Length, first.Length - _position);
                first.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            FirstSent.TrySetResult();
            await then(cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Streaming(Stream body, long length)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(HistoryExportClient.MediaType);
        response.Content.Headers.ContentLength = length;
        return response;
    }

    [Fact]
    public async Task Cancelling_during_the_download_saves_nothing_and_removes_the_temporary_file()
    {
        await File.WriteAllTextAsync(Destination(), "previous");
        var body = new StallingStream(Workbook[..100_000], token => Task.Delay(Timeout.Infinite, token));
        var (client, _, _, _) = Client((_, _) => Task.FromResult(Streaming(body, Workbook.Length)));
        using var cancel = new CancellationTokenSource();

        var export = client.ExportAsync(Applied, Destination(), cancel.Token);
        await body.FirstSent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Part of the body is in the temporary file now; the chosen file is untouched.
        Assert.Single(Leftovers());
        Assert.Equal("previous", await File.ReadAllTextAsync(Destination()));
        cancel.Cancel();
        var result = await export;

        Assert.Equal(HistoryExportOutcome.Cancelled, result.Outcome);
        Assert.Equal("previous", await File.ReadAllTextAsync(Destination()));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task A_connection_lost_mid_download_is_unknown_and_saves_nothing()
    {
        var body = new StallingStream(Workbook[..50_000], _ => throw new HttpIOException(HttpRequestError.ResponseEnded));
        var (client, handler, _, _) = Client((_, _) => Task.FromResult(Streaming(body, Workbook.Length)));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Unknown, result.Outcome);
        Assert.Single(handler.Requests);
        Assert.False(File.Exists(Destination()));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task A_body_shorter_than_its_content_length_is_never_saved()
    {
        await File.WriteAllTextAsync(Destination(), "previous");
        var (client, _, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook[..1000], contentLength: Workbook.Length)));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Unknown, result.Outcome);
        Assert.Contains("did not arrive complete", result.Message, StringComparison.Ordinal);
        Assert.Equal("previous", await File.ReadAllTextAsync(Destination()));
        Assert.Empty(Leftovers());
    }

    [Theory]
    [InlineData("application/json", true)]
    [InlineData(HistoryExportClient.MediaType, false)]
    public async Task An_answer_that_is_not_a_workbook_is_never_saved(string mediaType, bool zip)
    {
        var body = zip ? Workbook : Encoding.UTF8.GetBytes("<html>not a workbook</html>");
        var (client, _, _, _) = Client((_, _) => Task.FromResult(Xlsx(body, mediaType: mediaType)));

        var result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Unknown, result.Outcome);
        Assert.False(File.Exists(Destination()));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task A_destination_locked_by_another_program_fails_and_keeps_its_content()
    {
        await File.WriteAllTextAsync(Destination(), "open in Excel");
        var (client, _, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook)));
        HistoryExportResult result;
        using (new FileStream(Destination(), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await client.ExportAsync(Applied, Destination(), CancellationToken.None);
        }

        Assert.Equal(HistoryExportOutcome.Failed, result.Outcome);
        Assert.Contains("chosen file was not changed", result.Message, StringComparison.Ordinal);
        Assert.Equal("open in Excel", await File.ReadAllTextAsync(Destination()));
        Assert.Empty(Leftovers());
    }

    [Theory]
    [InlineData("relative.xlsx")]
    [InlineData("missing-folder")]
    public async Task An_unusable_destination_is_refused_before_anything_is_sent(string kind)
    {
        var (client, handler, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook)));
        var destination = kind == "relative.xlsx" ? kind : Path.Combine(_folder, "no-such-folder", "h.xlsx");

        var result = await client.ExportAsync(Applied, destination, CancellationToken.None);

        Assert.Equal(HistoryExportOutcome.Failed, result.Outcome);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Invalid_filters_and_fake_mode_off_are_refused_before_anything_is_sent()
    {
        var (client, handler, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook)));
        var reversed = Applied with { RecordedFrom = Applied.RecordedTo, RecordedTo = Applied.RecordedFrom };

        Assert.Equal(HistoryExportOutcome.Refused, (await client.ExportAsync(reversed, Destination(), CancellationToken.None)).Outcome);
        Assert.Equal(HistoryExportOutcome.Refused, (await client.ExportAsync(Applied with { Barcode = "" }, Destination(), CancellationToken.None)).Outcome);
        var (off, offHandler, _, _) = Client((_, _) => Task.FromResult(Xlsx(Workbook)), enabled: false);
        Assert.Equal("business_api_not_configured", (await off.ExportAsync(Applied, Destination(), CancellationToken.None)).ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(offHandler.Requests);
        Assert.False(File.Exists(Destination()));
    }

    // --- one at a time, asynchronous ---------------------------------------------------------

    [Fact]
    public async Task A_second_export_while_one_runs_is_refused_and_starts_no_download()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, handler, _, _) = Client(async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return Xlsx(Workbook);
        });

        var first = client.ExportAsync(Applied, Destination("a.xlsx"), CancellationToken.None);
        var second = await client.ExportAsync(Applied, Destination("b.xlsx"), CancellationToken.None);
        release.SetResult();
        var firstResult = await first;
        var third = await client.ExportAsync(Applied, Destination("c.xlsx"), CancellationToken.None);

        Assert.Equal(("export_in_progress", HistoryExportOutcome.Refused), (second.ErrorCode, second.Outcome));
        Assert.True(firstResult.Saved);
        Assert.True(third.Saved);
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(File.Exists(Destination("b.xlsx")));
    }

    [Fact]
    public async Task The_export_does_not_block_its_caller_while_the_backend_works()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, _, _, _) = Client(async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return Xlsx(Workbook);
        });

        var export = client.ExportAsync(Applied, Destination(), CancellationToken.None);

        // The call returned at once with a running task: a UI thread stays free.
        Assert.False(export.IsCompleted);
        release.SetResult();
        Assert.True((await export).Saved);
    }

    // --- logs ------------------------------------------------------------------------------------

    [Fact]
    public async Task Logs_never_hold_the_query_the_barcode_or_the_destination()
    {
        var outcomes = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[]
        {
            (_, _) => Task.FromResult(Xlsx(Workbook)),
            (_, _) => Task.FromResult(Error(HttpStatusCode.UnprocessableEntity, """{"error_code":"validation_error","message":"Request validation failed."}""")),
            (_, _) => throw new HttpRequestException("failed http://127.0.0.1:1/api/v1/history/scans/export.xlsx?barcode=" + Secret),
        };
        foreach (var respond in outcomes)
        {
            var (client, _, log, _) = Client(respond);
            await client.ExportAsync(Applied, Destination(), CancellationToken.None);
            var text = string.Join("\n", log.Lines);
            Assert.NotEmpty(log.Lines);
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain("barcode", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_folder, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("?", text, StringComparison.Ordinal);
            Assert.Contains(HistoryExportClient.Route, text, StringComparison.Ordinal);
        }
    }

    // --- what the tab says ---------------------------------------------------------------------

    [Fact]
    public void The_tab_names_every_exported_filter_and_says_the_page_size_does_not_apply()
    {
        var text = HistoryPresentation.ExportFilters(Applied, "B1", "P-A - Synthetic A");

        Assert.Contains("Batch B1", text, StringComparison.Ordinal);
        Assert.Contains("Product P-A - Synthetic A", text, StringComparison.Ordinal);
        Assert.Contains("Result RED", text, StringComparison.Ordinal);
        Assert.Contains("Reason LOW_SCORE", text, StringComparison.Ordinal);
        Assert.Contains("Recorded from 2026-10-16 08:00:00 UTC+08:00 to 2026-10-17 08:00:00 UTC+08:00 (exclusive)", text, StringComparison.Ordinal);
        Assert.Contains($"Barcode exactly \"{Secret}\"", text, StringComparison.Ordinal);
        Assert.Contains("not only the rows shown", text, StringComparison.Ordinal);
        Assert.Contains("100,000", text, StringComparison.Ordinal);
        Assert.Contains("page size does not apply", text, StringComparison.Ordinal);
        Assert.DoesNotContain("every Factory", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_search_the_tab_asks_for_one_and_without_batch_or_product_it_warns_every_factory()
    {
        Assert.Contains("Press Search, then Export", HistoryPresentation.ExportFilters(null, null, null), StringComparison.Ordinal);
        var all = HistoryPresentation.ExportFilters(new HistoryQuery(), null, null);
        Assert.Contains("Batch (any); Product (any); Result (any); Reason (any)", all, StringComparison.Ordinal);
        Assert.Contains("Recorded from (none) to (none)", all, StringComparison.Ordinal);
        Assert.Contains("Barcode (any)", all, StringComparison.Ordinal);
        Assert.Contains("every Factory", all, StringComparison.Ordinal);
    }

    // --- configuration -------------------------------------------------------------------------

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(300, true)]
    [InlineData(1800, true)]
    [InlineData(1801, false)]
    public void The_export_timeout_is_bounded(int seconds, bool valid)
    {
        var options = new ClientOptions { Environment = "Test", ApiBaseUrl = "http://127.0.0.1:8000", HistoryExportTimeoutSeconds = seconds };
        Assert.Equal(valid, new ClientOptionsValidator().Validate(null, options).Succeeded);
        Assert.True(new ClientOptions().HistoryExportTimeoutSeconds >= 180);
    }
}
