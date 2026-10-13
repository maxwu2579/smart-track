using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

public class FakeCameraTests
{
    private static readonly FakeTestContext Context = new(Guid.NewGuid(), Guid.NewGuid());

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Every_scan_gets_a_new_event_id_generated_once()
    {
        var camera = new FakeCamera(TimeProvider.System);

        var scans = Enumerable.Range(0, 200).Select(_ => camera.EmitScan(Context, "SYN-SAME", 90m, 12)).ToList();

        Assert.Equal(200, scans.Select(scan => scan.SourceEventId).Distinct().Count());
        Assert.DoesNotContain(Guid.Empty, scans.Select(scan => scan.SourceEventId));
        // The observation is immutable: its ID is the same however often it is read or resent.
        Assert.Equal(scans[0].SourceEventId, (scans[0] with { }).SourceEventId);
    }

    [Theory]
    [InlineData("SYN-0001", "90.5", 12)]
    [InlineData("  padded  ", "0", 0)]
    [InlineData("", "49.99", 3)]
    [InlineData("SHORT", "100", 40)]
    [InlineData("A-VERY-LONG-SYNTHETIC-BARCODE-TEXT", "12.345678", 1)]
    public void Measurements_are_carried_exactly_and_the_count_is_never_derived(string barcode, string score, int count)
    {
        var camera = new FakeCamera(TimeProvider.System);
        var supplied = decimal.Parse(score, System.Globalization.CultureInfo.InvariantCulture);

        var scan = camera.EmitScan(Context, barcode, supplied, count);

        Assert.Equal(barcode, scan.Barcode);
        Assert.Equal(supplied, scan.CameraScore);
        Assert.Equal(count, scan.CameraCount);
        Assert.Equal(Context.ProductId, scan.ProductId);
        Assert.Equal(Context.BatchId, scan.BatchId);
    }

    [Fact]
    public void Batch_is_optional_and_the_context_is_only_what_was_supplied()
    {
        var product = Guid.NewGuid();

        var scan = new FakeCamera(TimeProvider.System).EmitScan(new FakeTestContext(product, null), "SYN", 1m, 1);

        Assert.Equal(product, scan.ProductId);
        Assert.Null(scan.BatchId);
    }

    [Fact]
    public void Capture_time_is_utc_in_whole_microseconds()
    {
        var instant = new DateTimeOffset(2026, 10, 13, 10, 15, 2, TimeSpan.FromHours(2)).AddTicks(1234567);

        var scan = new FakeCamera(new FixedTime(instant)).EmitScan(Context, "SYN", 1m, 1);

        Assert.Equal(TimeSpan.Zero, scan.CapturedAt.Offset);
        Assert.Equal(0, scan.CapturedAt.Ticks % 10);
        Assert.Equal(instant.UtcTicks - 7, scan.CapturedAt.UtcTicks);
    }

    [Theory]
    [InlineData(InputFaultKind.Disconnected)]
    [InlineData(InputFaultKind.MalformedMessage)]
    public void Input_fault_is_not_a_scan_and_is_shown_as_a_fault_that_was_not_submitted(InputFaultKind kind)
    {
        var fault = new FakeCamera(TimeProvider.System).EmitInputFault(kind);

        var row = ScanRow.From(fault);

        Assert.Equal(kind, fault.Kind);
        Assert.Equal(ScanRowStatus.Fault, row.Status);
        Assert.Equal("FAULT", row.StatusText);
        Assert.Null(row.SourceEventId);
        Assert.Contains("Not submitted", row.Detail);
        Assert.Equal("", row.Barcode);
        // A fault is a different type from an observation: the processor has no way to accept it.
        Assert.False(typeof(ScanObservation).IsAssignableFrom(typeof(InputFault)));
        Assert.DoesNotContain(
            typeof(ScanProcessor).GetMethods(), method => method.GetParameters().Any(p => p.ParameterType == typeof(InputFault)));
    }

    [Theory]
    [InlineData("Production", "https://127.0.0.1:8000", "FakeScanEnabled cannot be true in Production.")]
    [InlineData("Development", "http://backend.example.invalid:8000", "FakeScanEnabled requires ApiBaseUrl to be a loopback address.")]
    [InlineData("Test", "http://192.168.3.100:8000", "FakeScanEnabled requires ApiBaseUrl to be a loopback address.")]
    public void Fake_mode_is_refused_in_production_and_for_a_backend_on_another_machine(
        string environment, string url, string failure)
    {
        var result = new ClientOptionsValidator().Validate(
            null, new ClientOptions { Environment = environment, ApiBaseUrl = url, FakeScanEnabled = true });

        Assert.True(result.Failed);
        Assert.Contains(failure, result.Failures!);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000")]
    [InlineData("http://localhost:8000")]
    [InlineData("http://[::1]:8000")]
    public void Fake_mode_is_accepted_for_a_loopback_backend_outside_production(string url)
    {
        var result = new ClientOptionsValidator().Validate(
            null, new ClientOptions { Environment = "Development", ApiBaseUrl = url, FakeScanEnabled = true });

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Fake_mode_is_off_by_default_and_retry_settings_are_bounded()
    {
        var defaults = new ClientOptions();
        var validator = new ClientOptionsValidator();

        Assert.False(defaults.FakeScanEnabled);
        Assert.True(validator.Validate(null, new ClientOptions
        {
            Environment = "Production", ApiBaseUrl = "https://backend.example.invalid",
        }).Succeeded);
        foreach (var (count, delay) in new[] { (-1, 0), (6, 0), (0, -1), (0, 5001) })
        {
            Assert.True(validator.Validate(null, new ClientOptions
            {
                Environment = "Test", ApiBaseUrl = "http://127.0.0.1:8000",
                HttpRetryCount = count, HttpRetryDelayMilliseconds = delay,
            }).Failed);
        }

        _ = Options.Create(defaults);
    }
}
