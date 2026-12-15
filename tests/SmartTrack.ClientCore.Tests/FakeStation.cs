using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>One request as the backend would have received it.</summary>
public sealed record SentRequest(HttpMethod Method, string PathAndQuery, string Body)
{
    public string Path => PathAndQuery.Split('?')[0];

    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public bool Is(HttpMethod method, string pathEnd) => Method == method && Path.EndsWith(pathEnd, StringComparison.Ordinal);
}

/// <summary>In-memory handler that records every request. Opens no connection.</summary>
internal sealed class RecordingHandler(Func<SentRequest, int, HttpResponseMessage> respond) : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<SentRequest> _requests = [];

    public IReadOnlyList<SentRequest> Requests
    {
        get { lock (_gate) { return _requests.ToArray(); } }
    }

    public IReadOnlyList<SentRequest> To(HttpMethod method, string pathEnd) =>
        [.. Requests.Where(request => request.Is(method, pathEnd))];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var sent = new SentRequest(request.Method, request.RequestUri!.PathAndQuery, body);
        int number;
        lock (_gate)
        {
            _requests.Add(sent);
            number = _requests.Count;
        }

        return respond(sent, number);
    }
}

/// <summary>
/// The Fake station's ClientCore objects, wired as the application wires them,
/// over a handler chosen by the test.
/// </summary>
internal sealed class FakeStation
{
    public const string BaseUrl = "http://127.0.0.1:1/";

    private static readonly System.Collections.Concurrent.ConcurrentBag<string> Directories = [];

    static FakeStation()
    {
        // Every station has its own state folder, so tests cannot affect each other
        // and nothing touches the real application data. Removed when the run ends.
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var directory in Directories)
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        };
    }

    /// <summary>A new, empty, private folder for one station's local state.</summary>
    public static string NewStateDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", Guid.NewGuid().ToString("N"));
        Directories.Add(directory);
        return directory;
    }

    private FakeStation(
        HttpMessageHandler handler, Uri baseAddress, int retries, IRejectDriver? driver, bool enabled,
        FakePlc? plc, DispatchAttemptGuard? guard, string? stateDirectory, IStateFileSystem? files)
    {
        Link = new BackendLink(TimeProvider.System);
        Api = new FakeScanApiClient(
            new HttpClient(handler) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(20) },
            Options.Create(new ClientOptions
            {
                Environment = "Test",
                ApiBaseUrl = baseAddress.ToString(),
                FakeScanEnabled = enabled,
                HttpRetryCount = retries,
                HttpRetryDelayMilliseconds = 1,
            }),
            Link,
            NullLogger<FakeScanApiClient>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        Plc = plc ?? new FakePlc();
        Guard = guard ?? new DispatchAttemptGuard();
        Dispatcher = new RejectDispatcher(Api, driver ?? Plc, Guard, NullLogger<RejectDispatcher>.Instance);
        Processor = new ScanProcessor(Api, Dispatcher, NullLogger<ScanProcessor>.Instance);
        Camera = new FakeCamera(TimeProvider.System);
        Warnings = new RejectWarningsList(Api);
        StateDirectory = stateDirectory ?? NewStateDirectory();
        // Like the client: the folder is owned before its record is read.
        StateLock = StateDirectoryLock.Acquire(StateDirectory);
        SaveGuard = new ProfileSaveGuard(StateLock, TimeProvider.System, files);
        Console = new ProductionConsole(Api, Camera, Processor, SaveGuard);
        Editor = new ConfigurationEditor(Api, Console, SaveGuard);
        FixedFields = new FixedFieldEditor(Api, Console);
    }

    public BackendLink Link { get; }
    public FakeScanApiClient Api { get; }
    public FakePlc Plc { get; }
    public DispatchAttemptGuard Guard { get; }
    public RejectDispatcher Dispatcher { get; }
    public ScanProcessor Processor { get; }
    public FakeCamera Camera { get; }
    public RejectWarningsList Warnings { get; }
    public ProductionConsole Console { get; }
    public ConfigurationEditor Editor { get; }
    public FixedFieldEditor FixedFields { get; }
    public ProfileSaveGuard SaveGuard { get; }
    public StateDirectoryLock StateLock { get; }

    /// <summary>
    /// The end of this client: the ownership of its state folder is released,
    /// as when the process exits. A restart is a new station over the same folder.
    /// </summary>
    public void Exit() => StateLock.Dispose();
    public string StateDirectory { get; }

    /// <param name="plc">A FakePLC shared with other stations: the same device behind several flows.</param>
    /// <param name="guard">A guard shared with other stations: they are then one client process.</param>
    /// <param name="stateDirectory">The state folder of an earlier station: this one is then its restart.</param>
    public static FakeStation Over(
        HttpMessageHandler handler, int retries = 2, IRejectDriver? driver = null, bool enabled = true,
        Uri? baseAddress = null, FakePlc? plc = null, DispatchAttemptGuard? guard = null,
        string? stateDirectory = null, IStateFileSystem? files = null) =>
        new(handler, baseAddress ?? new Uri(BaseUrl), retries, driver, enabled, plc, guard, stateDirectory, files);
}

/// <summary>
/// A stub backend that remembers its events, as the real one does: the first
/// request for an event is answered 201, every later one 200 with the stored
/// result and the current state of its Reject Request; one dispatch attempt is
/// authorised per request, and a result is recorded. The result of a scan is a
/// script for the test, not a rule: an empty Barcode is NO_READ (with a Reject
/// Request, as RED), a Barcode seen before is RED DUPLICATE, a new Barcode that starts with "PASS" is PASS, and
/// anything else is RED LOW_SCORE.
/// </summary>
internal sealed class StatefulBackend
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _events = [];
    private readonly HashSet<string> _barcodes = [];

    public string? StateOf(Guid eventId)
    {
        lock (_gate) { return _events[eventId].State; }
    }

    public Guid? AttemptOf(Guid eventId)
    {
        lock (_gate) { return _events[eventId].Attempt; }
    }

    /// <summary>Puts a stored request into a state, as an earlier dispatch attempt would have left it.</summary>
    public void Force(Guid eventId, string state)
    {
        lock (_gate)
        {
            _events[eventId].State = state;
            _events[eventId].Attempt = state == "PENDING" ? null : Guid.NewGuid();
        }
    }

    /// <summary>A handler over this backend whose first answers to a scan are lost after the backend's work.</summary>
    public RecordingHandler Handler(int lostScanAnswers = 0)
    {
        var scans = 0;
        return new RecordingHandler((request, _) =>
        {
            var response = Respond(request);
            if (request.Is(HttpMethod.Post, "/scan-events") && Interlocked.Increment(ref scans) <= lostScanAnswers)
            {
                response.Dispose();
                throw new HttpRequestException("synthetic: response lost after the backend answered");
            }

            return response;
        });
    }

    public HttpResponseMessage Respond(SentRequest request)
    {
        lock (_gate)
        {
            if (request.Is(HttpMethod.Post, "/scan-events"))
            {
                var id = BackendJson.EventIdOf(request);
                var replayed = _events.TryGetValue(id, out var entry);
                if (entry is null)
                {
                    var barcode = request.Json.GetProperty("barcode").GetString()!;
                    var (result, reasons) = barcode.Length == 0 ? ("NO_READ", "")
                        : !_barcodes.Add(barcode) ? ("RED", "\"DUPLICATE\"")
                        : barcode.StartsWith("PASS", StringComparison.Ordinal) ? ("PASS", "")
                        : ("RED", "\"LOW_SCORE\"");
                    // RED and NO_READ have a Reject Request (a bottle without a readable code is rejected).
                    entry = _events[id] = new Entry(result, reasons) { State = result is "RED" or "NO_READ" ? "PENDING" : null };
                }

                return BackendJson.Response(
                    replayed ? HttpStatusCode.OK : HttpStatusCode.Created,
                    BackendJson.Scan(
                        request, entry.Result, entry.Reasons, replayed: replayed, rejectState: entry.State,
                        attempt: entry.Attempt));
            }

            if (request.Is(HttpMethod.Post, "/dispatch-start"))
            {
                var id = BackendJson.EventIdInPath(request);
                var attempt = BackendJson.AttemptOf(request);
                var entry = _events[id];
                if (entry.State == "PENDING")
                {
                    (entry.State, entry.Attempt) = ("DISPATCHING", attempt);
                }

                var authorised = entry.State == "DISPATCHING" && entry.Attempt == attempt;
                return BackendJson.Response(
                    HttpStatusCode.OK, BackendJson.Start(id, attempt, authorised, entry.State!, entry.Attempt));
            }

            if (request.Is(HttpMethod.Post, "/dispatch-result"))
            {
                var id = BackendJson.EventIdInPath(request);
                var entry = _events[id];
                if (entry.State == "DISPATCHING" && entry.Attempt == BackendJson.AttemptOf(request))
                {
                    entry.State = request.Json.GetProperty("outcome").GetString()!;
                }

                return BackendJson.Response(HttpStatusCode.OK, BackendJson.Reject(id, entry.State!, entry.Attempt));
            }

            if (request.Is(HttpMethod.Get, "/warnings"))
            {
                var ids = _events.Where(pair => pair.Value.State is not (null or "DISPATCHED")).Select(pair => pair.Key).ToList();
                return BackendJson.Response(HttpStatusCode.OK, BackendJson.Warnings(ids, ids.Count, false, null));
            }

            return BackendJson.Error(404, "not_found");
        }
    }

    private sealed class Entry(string result, string reasons)
    {
        public string Result { get; } = result;
        public string Reasons { get; } = reasons;
        public string? State { get; set; }
        public Guid? Attempt { get; set; }
    }
}

/// <summary>Response bodies written the way the backend writes them.</summary>
internal static class BackendJson
{
    public static readonly Guid Product = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid Profile = Guid.Parse("22222222-2222-4222-8222-222222222222");

    public static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(int status, string code, string message = "Synthetic message.") =>
        Response((HttpStatusCode)status, $$"""{"error_code":"{{code}}","message":"{{message}}","correlation_id":"c"}""");

    public static string Reject(Guid eventId, string state, Guid? attempt = null, string barcode = "SYN-1",
        string reasons = "\"LOW_SCORE\"")
    {
        var warning = state switch
        {
            "PENDING" => "\"NOT_DISPATCHED\"",
            "DISPATCHING" or "UNCERTAIN" => "\"OUTCOME_UNCERTAIN\"",
            "DISPATCH_FAILED" => "\"DISPATCH_FAILED\"",
            _ => "null",
        };
        var attemptText = attempt is null ? "null" : $"\"{attempt}\"";
        var started = attempt is null ? "null" : "\"2026-10-13T08:15:02.500000Z\"";
        var finished = state is "DISPATCHED" or "DISPATCH_FAILED" or "UNCERTAIN" ? "\"2026-10-13T08:15:02.900000Z\"" : "null";
        return $$"""
            {"source_event_id":"{{eventId}}","barcode":{{JsonSerializer.Serialize(barcode)}},"reasons":[{{reasons}}],
             "state":"{{state}}","warning":{{warning}},"dispatch_attempt_id":{{attemptText}},
             "dispatch_started_at":{{started}},"dispatch_result_at":{{finished}},
             "created_at":"2026-10-13T08:15:02.418000Z"}
            """;
    }

    /// <summary>
    /// The answer to one scan-events request, echoing what was sent as the backend
    /// does. The Barcode claim follows from the result and the reasons unless given.
    /// </summary>
    public static string Scan(SentRequest request, string result, string reasons = "", string? claim = null,
        bool replayed = false, string? rejectState = null, bool history = true, Guid? attempt = null,
        Guid? eventId = null)
    {
        var sent = request.Json;
        var id = eventId ?? sent.GetProperty("source_event_id").GetGuid();
        var barcode = sent.GetProperty("barcode").GetString()!;
        claim ??= result == "NO_READ" ? "NOT_APPLICABLE"
            : reasons.Contains("DUPLICATE") ? "DUPLICATE" : "FIRST_OCCURRENCE";
        var reject = rejectState is null ? "null" : Reject(id, rejectState, attempt, barcode, reasons);
        // Phase 1.1G-M1: the lists are echoed exactly when History keeps them, as the backend does.
        string Echo(string name) =>
            history && sent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
                ? list.GetRawText()
                : "null";
        return $$"""
            {"source_event_id":"{{id}}","result":"{{result}}","reasons":[{{reasons}}],
             "barcode_claim":"{{claim}}","product_id":{{sent.GetProperty("product_id").GetRawText()}},
             "batch_id":{{sent.GetProperty("batch_id").GetRawText()}},
             "profile_version_id":"{{Profile}}","min_camera_score":"50.00","expected_camera_count":12,
             "history_recorded":{{(history ? "true" : "false")}},"reject_request":{{reject}},
             "recorded_at":"2026-10-13T08:15:02.418000Z","replayed":{{(replayed ? "true" : "false")}},
             "traceability_recorded":{{(history ? "true" : "false")}},
             "camera_fields":{{Echo("camera_fields")}},"camera_field_issues":{{Echo("camera_field_issues")}},
             "uncatalogued_field_names":[]}
            """;
    }

    public static string Start(Guid eventId, Guid attempt, bool authorised = true, string state = "DISPATCHING",
        Guid? recordedAttempt = null) =>
        $$"""{"authorised":{{(authorised ? "true" : "false")}},"reject_request":{{Reject(eventId, state, recordedAttempt ?? attempt)}}}""";

    public static string Warnings(IEnumerable<Guid> ids, int total, bool hasMore, string? cursor) =>
        $$"""
        {"items":[{{string.Join(",", ids.Select(id => Reject(id, "PENDING")))}}],"total_count":{{total}},
         "has_more":{{(hasMore ? "true" : "false")}},"next_cursor":{{(cursor is null ? "null" : $"\"{cursor}\"")}}}
        """;

    public static Guid EventIdOf(SentRequest request) => request.Json.GetProperty("source_event_id").GetGuid();

    public static Guid AttemptOf(SentRequest request) => request.Json.GetProperty("attempt_id").GetGuid();

    /// <summary>The event ID in a /reject-requests/{id}/... path.</summary>
    public static Guid EventIdInPath(SentRequest request) =>
        Guid.Parse(request.Path.Split('/').First(part => Guid.TryParse(part, out _)));

    /// <summary>
    /// A backend that records a RED scan and follows the dispatch protocol like
    /// the real one: the first start is authorised, a repeated start with the
    /// same attempt is authorised again, and a result is recorded.
    /// </summary>
    public static Func<SentRequest, int, HttpResponseMessage> RedBackend() =>
        (request, _) =>
        {
            if (request.Is(HttpMethod.Post, "/scan-events"))
            {
                return Response(HttpStatusCode.Created, Scan(request, "RED", "\"LOW_SCORE\"", rejectState: "PENDING"));
            }

            if (request.Is(HttpMethod.Post, "/dispatch-start"))
            {
                return Response(HttpStatusCode.OK, Start(EventIdInPath(request), AttemptOf(request)));
            }

            if (request.Is(HttpMethod.Post, "/dispatch-result"))
            {
                var state = request.Json.GetProperty("outcome").GetString()!;
                return Response(HttpStatusCode.OK, Reject(EventIdInPath(request), state, AttemptOf(request)));
            }

            return Error(404, "not_found");
        };
}
