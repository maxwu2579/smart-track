using System.Net;
using System.Text.Json;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Decimal scale on the wire (Phase 1.1G-M3-2 closure, Option A): camera_score and
/// min_camera_score are sent as JSON strings holding the decimal exactly as typed, because the
/// backend reads a JSON number into a value without trailing zeros (85.50 became 85.5). No other
/// numeric field changes form. The round trip through the real backend is in HistoryIntegrationTests.
/// Also: the History tab's UTC date boxes (never the computer's local time).
/// </summary>
public class DecimalScaleTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static readonly JsonSerializerOptions Plain = new()
    {
        Converters = { new FakeScanApiClient.DecimalTextConverter() },
    };

    [Theory]
    [InlineData("85.50", "\"85.50\"")]
    [InlineData("60.50", "\"60.50\"")]
    [InlineData("50", "\"50\"")]
    [InlineData("30.0", "\"30.0\"")]
    [InlineData("0.0001", "\"0.0001\"")]
    [InlineData("99999999.9999", "\"99999999.9999\"")]
    [InlineData("-0.5", "\"-0.5\"")]
    [InlineData("0", "\"0\"")]
    public void A_decimal_is_written_as_a_string_with_its_scale_and_never_an_exponent(string typed, string wire)
    {
        var value = decimal.Parse(typed, System.Globalization.CultureInfo.InvariantCulture);

        var json = JsonSerializer.Serialize(value, Plain);

        Assert.Equal(wire, json);
        Assert.DoesNotContain("E", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(value.Scale, JsonSerializer.Deserialize<decimal>(json, Plain).Scale);
    }

    [Fact]
    public void The_converter_reads_a_number_too()
    {
        Assert.Equal(85.50m, JsonSerializer.Deserialize<decimal>("85.50", Plain));
        Assert.Equal(2, JsonSerializer.Deserialize<decimal>("\"85.50\"", Plain).Scale);
    }

    [Theory]
    [InlineData("85.50")]
    [InlineData("90")]
    [InlineData("0.0001")]
    [InlineData("30.5")]
    public async Task A_camera_line_score_reaches_the_wire_exactly_as_the_camera_wrote_it(string score)
    {
        var handler = new RecordingHandler((request, _) => Response(HttpStatusCode.Created, Scan(request, "PASS")));
        var station = FakeStation.Over(handler);
        var observation = station.Camera.EmitFrame(new FakeTestContext(Product, null), $"OCR=SYN-SCALE;Score={score};Count=12").Observation!;

        await station.Api.SubmitScanAsync(observation, None);

        var body = Assert.Single(handler.Requests).Json;
        Assert.Equal(JsonValueKind.String, body.GetProperty("camera_score").ValueKind);
        Assert.Equal(score, body.GetProperty("camera_score").GetString());
        // Unrelated numbers keep their form.
        Assert.Equal(JsonValueKind.Number, body.GetProperty("camera_count").ValueKind);
    }

    [Theory]
    [InlineData("60.50")]
    [InlineData("50")]
    [InlineData("45.0")]
    public async Task A_typed_threshold_reaches_the_wire_exactly_as_typed(string typed)
    {
        var handler = new RecordingHandler((_, _) => Response(HttpStatusCode.Created,
            $$"""{"id":"{{Profile}}","product_id":"{{Product}}","version_number":1,"min_camera_score":"{{typed}}","expected_camera_count":12,"barcode_format":{},"created_at":"2026-10-16T00:00:00Z"}"""));
        var value = decimal.Parse(typed, System.Globalization.CultureInfo.InvariantCulture);

        var result = await FakeStation.Over(handler).Api.CreateProfileVersionAsync(Product, value, 12, None);

        var body = Assert.Single(handler.Requests).Json;
        Assert.True(result.IsConfirmed);
        Assert.Equal(JsonValueKind.String, body.GetProperty("min_camera_score").ValueKind);
        Assert.Equal(typed, body.GetProperty("min_camera_score").GetString());
        Assert.Equal(JsonValueKind.Number, body.GetProperty("expected_camera_count").ValueKind);
    }

    // --- the History tab's UTC date boxes --------------------------------------------------------

    [Theory]
    // Shanghai evening: still the same UTC day.
    [InlineData("2026-10-16T23:30:00+08:00", "2026-10-16T00:00:00", "2026-10-17T00:00:00")]
    // Shanghai early morning: the UTC day is the previous one, not the local one.
    [InlineData("2026-10-16T01:00:00+08:00", "2026-10-15T00:00:00", "2026-10-16T00:00:00")]
    [InlineData("2026-10-16T00:00:00+00:00", "2026-10-16T00:00:00", "2026-10-17T00:00:00")]
    public void The_date_boxes_start_at_the_current_utc_day_not_the_local_one(string now, string from, string to)
    {
        var (start, end) = HistoryQuery.DefaultUtcPickerRange(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(DateTime.Parse(from, System.Globalization.CultureInfo.InvariantCulture), start);
        Assert.Equal(DateTime.Parse(to, System.Globalization.CultureInfo.InvariantCulture), end);
        Assert.Equal(DateTimeKind.Unspecified, start.Kind);
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Utc)]
    public void A_typed_time_is_read_as_utc_and_never_shifted_from_local_time(DateTimeKind kind)
    {
        var typed = DateTime.SpecifyKind(new DateTime(2026, 10, 16, 8, 0, 0), kind);

        var utc = HistoryQuery.FromUtcWallTime(typed);

        Assert.Equal(TimeSpan.Zero, utc.Offset);
        Assert.Equal(new DateTime(2026, 10, 16, 8, 0, 0), utc.DateTime);
        Assert.Contains("recorded_from=2026-10-16T08%3A00%3A00.000000Z", new HistoryQuery { RecordedFrom = utc }.Path(null));
    }
}
