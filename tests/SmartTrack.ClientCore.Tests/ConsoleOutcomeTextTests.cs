using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// What the Console shows for a scan's Reject handling and its History record. Read from the outcome only:
/// an unconfirmed scan is never shown as "not recorded", and nothing is taken from the History setting.
/// </summary>
public class ConsoleOutcomeTextTests
{
    private static ScanObservation Observation() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SYN-1", 90m, 12, DateTimeOffset.UtcNow);

    private static ScanEventResponse Response(ScanObservation observation, ScanResult result, bool history) =>
        new()
        {
            SourceEventId = observation.SourceEventId,
            Result = result,
            Reasons = result == ScanResult.Red ? [RedReason.LowScore] : [],
            BarcodeClaim = BarcodeClaim.FirstOccurrence,
            ProductId = observation.ProductId,
            BatchId = observation.BatchId,
            ProfileVersionId = Guid.NewGuid(),
            MinCameraScore = 95m,
            ExpectedCameraCount = 12,
            HistoryRecorded = history,
            RecordedAt = DateTimeOffset.UtcNow,
            Replayed = false,
            TraceabilityRecorded = history,
        };

    private static DispatchOutcome Dispatch(DispatchStatus status, RejectState? state = null) =>
        new(status, false, false, state, null, "");

    [Theory]
    [InlineData(DispatchStatus.NotRequired, DispatchBadgeKind.None, "")]
    [InlineData(DispatchStatus.Dispatched, DispatchBadgeKind.Dispatched, "DISPATCHED")]
    [InlineData(DispatchStatus.DispatchFailed, DispatchBadgeKind.DispatchFailed, "DISPATCH_FAILED")]
    [InlineData(DispatchStatus.Uncertain, DispatchBadgeKind.Uncertain, "UNCERTAIN")]
    [InlineData(DispatchStatus.NotDispatchedTooLate, DispatchBadgeKind.NotDispatched, "PENDING · NOT DISPATCHED")]
    [InlineData(DispatchStatus.StartUnconfirmed, DispatchBadgeKind.NotCalled, "NOT CALLED")]
    [InlineData(DispatchStatus.StartRefused, DispatchBadgeKind.NotCalled, "NOT CALLED")]
    [InlineData(DispatchStatus.NotAuthorised, DispatchBadgeKind.NotCalled, "NOT CALLED")]
    [InlineData(DispatchStatus.AlreadyHandled, DispatchBadgeKind.NotCalled, "NOT CALLED")]
    public void Each_dispatch_outcome_has_its_own_badge(DispatchStatus status, DispatchBadgeKind kind, string label)
    {
        var badge = DispatchBadge.Of(Dispatch(status));

        Assert.Equal(kind, badge.Kind);
        Assert.Equal(label, badge.Label);
    }

    [Theory]
    [InlineData(RejectState.Dispatched, DispatchBadgeKind.Dispatched, "DISPATCHED · EARLIER")]
    [InlineData(RejectState.DispatchFailed, DispatchBadgeKind.DispatchFailed, "DISPATCH_FAILED · EARLIER")]
    [InlineData(RejectState.Uncertain, DispatchBadgeKind.Uncertain, "UNCERTAIN · EARLIER")]
    [InlineData(RejectState.Pending, DispatchBadgeKind.NotDispatched, "PENDING · NOT DISPATCHED")]
    public void A_request_handled_before_this_scan_shows_the_backend_state_marked_earlier(RejectState state, DispatchBadgeKind kind, string label)
    {
        foreach (var status in new[] { DispatchStatus.NotDispatchedReplay, DispatchStatus.NotDispatchedNotPending })
        {
            var badge = DispatchBadge.Of(Dispatch(status, state));

            Assert.Equal(kind, badge.Kind);
            Assert.Equal(label, badge.Label);
        }
    }

    [Fact]
    public void Every_dispatch_status_has_a_badge()
    {
        foreach (var status in Enum.GetValues<DispatchStatus>())
        {
            Assert.NotNull(DispatchBadge.Of(Dispatch(status)));
        }
    }

    [Theory]
    [InlineData(ScanResult.Pass, true, HistoryRecordKind.Recorded)]
    [InlineData(ScanResult.Pass, false, HistoryRecordKind.NotRecorded)]
    [InlineData(ScanResult.Red, true, HistoryRecordKind.Recorded)]
    [InlineData(ScanResult.Red, false, HistoryRecordKind.NotRecorded)]
    [InlineData(ScanResult.NoRead, true, HistoryRecordKind.Recorded)]
    [InlineData(ScanResult.NoRead, false, HistoryRecordKind.NotRecorded)]
    public void The_history_record_comes_from_this_scans_response(ScanResult result, bool recorded, HistoryRecordKind kind)
    {
        var observation = Observation();
        var status = result switch { ScanResult.Pass => ScanStatus.Pass, ScanResult.Red => ScanStatus.Red, _ => ScanStatus.NoRead };
        var outcome = new ScanOutcome(observation, status, Response(observation, result, recorded), DispatchOutcome.NotRequired, "", 1);

        var text = HistoryRecordText.Of(outcome);

        Assert.Equal(kind, text.Kind);
        Assert.Contains("this scan's response", text.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // a protocol fault: the answer was not usable
    public void An_unconfirmed_scan_is_unknown_never_not_recorded(bool protocolFault)
    {
        var outcome = new ScanOutcome(Observation(), ScanStatus.Unconfirmed, null, DispatchOutcome.NotRequired, "timeout", 3, protocolFault);

        var text = HistoryRecordText.Of(outcome);

        Assert.Equal(HistoryRecordKind.Unknown, text.Kind);
        Assert.DoesNotContain("not recorded", text.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_scan_is_not_recorded()
    {
        var outcome = new ScanOutcome(Observation(), ScanStatus.Fault, null, DispatchOutcome.NotRequired, "refused", 1);

        Assert.Equal(HistoryRecordKind.NotRecorded, HistoryRecordText.Of(outcome).Kind);
    }
}
