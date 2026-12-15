using System.Text;
using System.Text.Json.Nodes;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Final Fake acceptance of Phase 1.1E against the real backend in another
/// process and real PostgreSQL: the cases of the acceptance list that the other
/// cross-process tests do not already cover. FakeCamera and FakePLC only.
/// </summary>
[Collection(BackendCollection.Name)]
public class FinalAcceptanceTests(BackendProcess backend) : IAsyncLifetime
{
    private const string Fake = "api/v1/internal/fake";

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

    private async Task<Guid> FactoryAsync(string code) =>
        (await backend.PostAsync("api/v1/factories", new { code, name = $"Synthetic factory {code}" }))
        .GetProperty("id").GetGuid();

    private async Task<Guid> ProductAsync(Guid factory, string code, decimal minScore, int expectedCount)
    {
        var product = (await backend.PostAsync(
            $"api/v1/factories/{factory}/products", new { code, name = $"Synthetic product {code}" }))
            .GetProperty("id").GetGuid();
        await backend.PostAsync(
            $"api/v1/products/{product}/barcode-profile-versions",
            new { min_camera_score = minScore, expected_camera_count = expectedCount, barcode_format = new { } });
        return product;
    }

    private async Task<Guid> BatchAsync(Guid factory, string code) =>
        (await backend.PostAsync($"api/v1/factories/{factory}/batches", new { code })).GetProperty("id").GetGuid();

    private static async Task<(ScanOutcome Outcome, ScanRow Row)> ScanAsync(
        FakeStation station, FakeTestContext context, string barcode, decimal score, int count)
    {
        var outcome = await station.Processor.ProcessAsync(
            station.Camera.EmitScan(context, barcode, score, count), CancellationToken.None);
        return (outcome, ScanRow.From(outcome));
    }

    private static LosingHandler LosingScans(int losses) =>
        new(request => request.RequestUri!.AbsolutePath.EndsWith("/scan-events", StringComparison.Ordinal), losses);

    [PostgresFact]
    public async Task Owner_rules_hold_across_products_batches_and_factories()
    {
        var factory1 = await FactoryAsync("F1");
        var factory2 = await FactoryAsync("F2");
        // Two Products with different profiles, used in the same Batch.
        var wide = new FakeTestContext(await ProductAsync(factory1, "P-50-12", 50m, 12), await BatchAsync(factory1, "B1"));
        var strict = wide with { ProductId = await ProductAsync(factory1, "P-80-8", 80m, 8) };
        var otherBatch = wide with { BatchId = await BatchAsync(factory1, "B2") };
        var otherFactory = new FakeTestContext(
            await ProductAsync(factory2, "P-50-12", 50m, 12), await BatchAsync(factory2, "B1"));
        var station = Station();

        // Equality on both limits is not RED.
        var atLimits = await ScanAsync(station, wide, "SYN-ACC-1", 50m, 12);
        // The same measurements judged by each Product's own profile.
        var lowForStrict = await ScanAsync(station, strict, "SYN-ACC-2", 79.99m, 8);
        var passForStrict = await ScanAsync(station, strict, "SYN-ACC-3", 80m, 8);
        var shortForWide = await ScanAsync(station, wide, "SYN-ACC-4", 80m, 8);
        // The Count is what the camera supplied, never the length of the Barcode text.
        var longTextEnoughCount = await ScanAsync(station, wide, "ABCDEFGHIJKLMNOPQRST", 90m, 12);
        var shortTextEnoughCount = await ScanAsync(station, wide, "AB", 90m, 12);
        var longTextShortCount = await ScanAsync(station, wide, "ABCDEFGHIJKLMNOPQRSTUVWX", 90m, 11);
        // One Barcode, scanned again as new physical scans: other Product, other Batch, other Factory.
        var otherProductAgain = await ScanAsync(station, strict, "SYN-ACC-1", 90m, 12);
        var otherBatchAgain = await ScanAsync(station, otherBatch, "SYN-ACC-1", 90m, 12);
        var otherFactoryAgain = await ScanAsync(station, otherFactory, "SYN-ACC-1", 90m, 12);
        // All three reasons at once.
        var everything = await ScanAsync(station, wide, "SYN-ACC-1", 1m, 1);
        var noRead = await ScanAsync(station, wide, "", 0m, 0);
        var counts = await backend.CountsAsync();
        await station.Warnings.RefreshAsync(CancellationToken.None);

        Assert.Equal((ScanRowStatus.Pass, ""), (atLimits.Row.Status, atLimits.Row.Reasons));
        Assert.Equal((ScanRowStatus.Red, "LOW_SCORE"), (lowForStrict.Row.Status, lowForStrict.Row.Reasons));
        Assert.Equal(ScanRowStatus.Pass, passForStrict.Row.Status);
        Assert.Equal((ScanRowStatus.Red, "COUNT_TOO_SHORT"), (shortForWide.Row.Status, shortForWide.Row.Reasons));
        Assert.Equal((80m, 8), (passForStrict.Outcome.Response!.MinCameraScore, passForStrict.Outcome.Response.ExpectedCameraCount));
        Assert.Equal((50m, 12), (shortForWide.Outcome.Response!.MinCameraScore, shortForWide.Outcome.Response.ExpectedCameraCount));
        Assert.NotEqual(passForStrict.Outcome.Response.ProfileVersionId, shortForWide.Outcome.Response.ProfileVersionId);
        Assert.Equal(ScanRowStatus.Pass, longTextEnoughCount.Row.Status);
        Assert.Equal(ScanRowStatus.Pass, shortTextEnoughCount.Row.Status);
        Assert.Equal((ScanRowStatus.Red, "COUNT_TOO_SHORT"), (longTextShortCount.Row.Status, longTextShortCount.Row.Reasons));

        var again = new[] { otherProductAgain, otherBatchAgain, otherFactoryAgain };
        Assert.All(again, scan =>
        {
            Assert.Equal((ScanRowStatus.Red, "DUPLICATE"), (scan.Row.Status, scan.Row.Reasons));
            Assert.False(scan.Outcome.Response!.Replayed);
            Assert.Equal(BarcodeClaim.Duplicate, scan.Outcome.Response.BarcodeClaim);
        });
        Assert.Equal(
            4,
            again.Select(scan => scan.Outcome.Observation.SourceEventId)
                .Append(atLimits.Outcome.Observation.SourceEventId).Distinct().Count());

        // Three reasons: one Reject Request, one attempt, one FakePLC call.
        Assert.Equal("DUPLICATE, LOW_SCORE, COUNT_TOO_SHORT", everything.Row.Reasons);
        var request = await backend.GetAsync($"{Fake}/reject-requests/{everything.Outcome.Observation.SourceEventId}");
        Assert.Equal(3, request.GetProperty("reasons").GetArrayLength());
        Assert.Equal(everything.Outcome.Dispatch.AttemptId, request.GetProperty("dispatch_attempt_id").GetGuid());
        Assert.Single(station.Plc.Calls, call => call.SourceEventId == everything.Outcome.Observation.SourceEventId);

        // ORANGE: recorded, and rejected (owner decision 2026-12-15): one Reject Request without reasons.
        Assert.Equal((ScanRowStatus.NoRead, "NO_READ"), (noRead.Row.Status, noRead.Row.StatusText));
        Assert.Equal(DispatchStatus.Dispatched, noRead.Outcome.Dispatch.Status);
        Assert.Empty(noRead.Outcome.Response!.RejectRequest!.Reasons);
        Assert.True(noRead.Outcome.Response.HistoryRecorded);

        // Seven RED events and the NO_READ: eight requests, eight calls, each for its own event; four others, none.
        var red = new[] { lowForStrict, shortForWide, longTextShortCount, otherProductAgain, otherBatchAgain, otherFactoryAgain, everything };
        Assert.Equal(
            red.Append(noRead).Select(scan => scan.Outcome.Observation.SourceEventId).Order(),
            station.Plc.Calls.Select(call => call.SourceEventId).Order());
        Assert.All(red, scan => Assert.StartsWith("DISPATCHED - FakePLC adapter acknowledged one call (not a confirmed physical rejection)", scan.Row.Dispatch));
        Assert.Equal(12, counts["event_receipts"]);
        Assert.Equal(12, counts["scan_decisions"]);
        Assert.Equal(12, counts["scan_history"]);
        Assert.Equal(8, counts["reject_requests"]);
        // SYN-ACC-1..4 and the three texts of the Count cases; the empty Barcode holds no key.
        Assert.Equal(7, counts["global_barcodes"]);
        Assert.Equal(0, station.Warnings.TotalCount);
    }

    [PostgresFact]
    public async Task Two_lost_answers_end_in_one_call_and_three_end_unconfirmed_with_none()
    {
        var factory = await FactoryAsync("F1");
        var context = new FakeTestContext(await ProductAsync(factory, "P1", 50m, 12), null);
        var twice = LosingScans(2);
        var always = LosingScans(int.MaxValue);
        var stationTwice = Station(twice);
        var stationAlways = Station(always);

        var confirmed = await ScanAsync(stationTwice, context, "SYN-LOST-2", 10m, 12);
        var unconfirmed = await ScanAsync(stationAlways, context, "SYN-LOST-3", 10m, 12);
        var held = await backend.GetAsync($"{Fake}/reject-requests/{unconfirmed.Outcome.Observation.SourceEventId}");
        // Afterwards: the warning view, and a new client that is told about the same event again.
        var later = Station();
        await later.Warnings.RefreshAsync(CancellationToken.None);
        var replay = await later.Processor.ProcessAsync(unconfirmed.Outcome.Observation, CancellationToken.None);
        var counts = await backend.CountsAsync();

        // Lost twice, confirmed by the third answer: the replay of the same event. One call.
        Assert.Equal(2, twice.Lost);
        Assert.Equal((ScanStatus.Red, 3, true), (confirmed.Outcome.Status, confirmed.Outcome.Attempts, confirmed.Outcome.Response!.Replayed));
        Assert.Equal(DispatchStatus.Dispatched, confirmed.Outcome.Dispatch.Status);
        Assert.Equal(1, stationTwice.Plc.InvocationCount);

        // Never confirmed: the backend did commit RED, but the client does not know it.
        Assert.Equal(3, always.Lost);
        Assert.Equal((ScanStatus.Unconfirmed, 3), (unconfirmed.Outcome.Status, unconfirmed.Outcome.Attempts));
        Assert.Equal((ScanRowStatus.Unconfirmed, "UNCONFIRMED", ""), (unconfirmed.Row.Status, unconfirmed.Row.StatusText, unconfirmed.Row.Dispatch));
        Assert.Null(unconfirmed.Outcome.Response);
        Assert.Equal(0, stationAlways.Plc.InvocationCount);
        Assert.Equal("PENDING", held.GetProperty("state").GetString());
        // It is a warning, and it stays one: a later replay of that old event dispatches nothing.
        Assert.Equal(unconfirmed.Outcome.Observation.SourceEventId, Assert.Single(later.Warnings.Items).SourceEventId);
        Assert.Equal((ScanStatus.Red, DispatchStatus.NotDispatchedReplay), (replay.Status, replay.Dispatch.Status));
        Assert.Equal(0, later.Plc.InvocationCount);
        Assert.Equal(
            "PENDING",
            (await backend.GetAsync($"{Fake}/reject-requests/{unconfirmed.Outcome.Observation.SourceEventId}"))
            .GetProperty("state").GetString());
        // Three submissions of each event: one receipt, one decision, one request each.
        Assert.Equal((2, 2, 2, 2), (counts["event_receipts"], counts["scan_decisions"], counts["reject_requests"], counts["scan_history"]));
    }

    [PostgresFact]
    public async Task Contradictory_answer_over_the_real_backend_is_unconfirmed_and_starts_no_dispatch()
    {
        var factory = await FactoryAsync("F1");
        var context = new FakeTestContext(await ProductAsync(factory, "P1", 50m, 12), null);
        // The real backend commits RED; on the way back the answer is altered to
        // say PASS while it still carries the PENDING Reject Request.
        var tampering = new TamperingHandler(answer => answer["result"] = "PASS");
        var station = Station(tampering);

        var scan = await ScanAsync(station, context, "SYN-CONTRADICTION", 10m, 12);
        var request = await backend.GetAsync($"{Fake}/reject-requests/{scan.Outcome.Observation.SourceEventId}");
        var counts = await backend.CountsAsync();

        Assert.Equal(1, tampering.Altered);
        Assert.Equal((ScanStatus.Unconfirmed, true, 1), (scan.Outcome.Status, scan.Outcome.ProtocolFault, scan.Outcome.Attempts));
        Assert.Equal((ScanRowStatus.Unconfirmed, "UNCONFIRMED"), (scan.Row.Status, scan.Row.StatusText));
        Assert.Contains("PROTOCOL FAULT", scan.Row.Detail);
        Assert.DoesNotContain("SYN-CONTRADICTION", scan.Row.Detail);
        // One request left the client: the scan. No dispatch-start, no dispatch-result, no repetition.
        Assert.Equal(["/scan-events"], tampering.Paths.Select(path => path[path.LastIndexOf('/')..]));
        Assert.Equal(0, station.Plc.InvocationCount);
        Assert.Equal("PENDING", request.GetProperty("state").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, request.GetProperty("dispatch_attempt_id").ValueKind);
        Assert.Equal((1, 1), (counts["event_receipts"], counts["reject_requests"]));
    }

    [PostgresFact]
    public async Task History_off_still_detects_duplicates_and_keeps_the_reject_request_with_its_barcode()
    {
        var factory = await FactoryAsync("F1");
        var context = new FakeTestContext(await ProductAsync(factory, "P1", 50m, 12), await BatchAsync(factory, "B1"));
        var station = Station();

        var whileOn = await ScanAsync(station, context, "SYN-ON", 90m, 12);
        await backend.PutAsync($"{Fake}/history-setting", new { enabled = false });
        var first = await ScanAsync(station, context, "SYN-OFF", 90m, 12);
        var second = await ScanAsync(station, context, "SYN-OFF", 90m, 12);
        var ofEarlier = await ScanAsync(station, context, "SYN-ON", 90m, 12);
        var noRead = await ScanAsync(station, context, "", 0m, 0);
        var again = await station.Processor.ProcessAsync(second.Outcome.Observation, CancellationToken.None);
        var request = await backend.GetAsync($"{Fake}/reject-requests/{second.Outcome.Observation.SourceEventId}");
        var counts = await backend.CountsAsync();

        Assert.Equal(ScanRowStatus.Pass, first.Row.Status);
        Assert.False(first.Outcome.Response!.HistoryRecorded);
        // A Barcode first seen with History OFF, and one first seen with History ON.
        Assert.All(new[] { second, ofEarlier }, scan =>
        {
            Assert.Equal((ScanRowStatus.Red, "DUPLICATE"), (scan.Row.Status, scan.Row.Reasons));
            Assert.Equal(DispatchStatus.Dispatched, scan.Outcome.Dispatch.Status);
            Assert.Contains("No Scan History record (History OFF).", scan.Row.Detail);
        });
        Assert.Equal("SYN-OFF", request.GetProperty("barcode").GetString());
        Assert.Equal("DUPLICATE", request.GetProperty("reasons")[0].GetString());
        Assert.Equal("DISPATCHED", request.GetProperty("state").GetString());
        Assert.Equal(ScanRowStatus.NoRead, noRead.Row.Status);
        // The replay returns what was stored and writes nothing.
        Assert.Equal((ScanStatus.Red, true, DispatchStatus.NotDispatchedReplay), (again.Status, again.Response!.Replayed, again.Dispatch.Status));
        Assert.Equal(3, station.Plc.InvocationCount); // two DUPLICATE and the NO_READ
        // Only the scan made while History was ON has a History row; everything else is kept.
        Assert.Equal(1, counts["scan_history"]);
        Assert.Equal(5, counts["event_receipts"]);
        Assert.Equal(5, counts["scan_decisions"]);
        Assert.Equal(2, counts["global_barcodes"]);
        Assert.Equal(3, counts["reject_requests"]); // two DUPLICATE and the NO_READ
    }

    /// <summary>
    /// Lets the request reach the real backend and alters the successful answer
    /// to a scan on its way back. Records the path of every request it carried.
    /// </summary>
    private sealed class TamperingHandler(Action<JsonNode> alter) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly List<string> _paths = [];
        private int _altered;

        public int Altered => Volatile.Read(ref _altered);

        public IReadOnlyList<string> Paths
        {
            get { lock (_paths) { return _paths.ToArray(); } }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_paths)
            {
                _paths.Add(path);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode || !path.EndsWith("/scan-events", StringComparison.Ordinal))
            {
                return response;
            }

            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
            alter(answer);
            Interlocked.Increment(ref _altered);
            response.Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json");
            return response;
        }
    }
}
