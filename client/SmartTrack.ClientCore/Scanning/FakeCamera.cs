namespace SmartTrack.ClientCore.Scanning;

/// <summary>
/// The Product and optional Batch a synthetic scan is submitted for. Test
/// scaffolding of the Fake station only: where the Product context comes from in
/// production is undecided (P-28), and this says nothing about it.
/// </summary>
public sealed record FakeTestContext(Guid ProductId, Guid? BatchId);

/// <summary>
/// One complete synthetic camera result. The measurements are carried exactly as
/// supplied: nothing is trimmed, rounded, defaulted or derived (the Count is never
/// computed from the Barcode).
/// </summary>
public sealed record ScanObservation(
    Guid SourceEventId,
    Guid ProductId,
    Guid? BatchId,
    string Barcode,
    decimal CameraScore,
    int CameraCount,
    DateTimeOffset CapturedAt);

public enum InputFaultKind
{
    Disconnected,
    MalformedMessage,
}

/// <summary>
/// A synthetic communication or input fault. Not a scan: it has no event ID and
/// cannot be given to <see cref="ScanProcessor"/>, so it is never submitted.
/// </summary>
public sealed record InputFault(InputFaultKind Kind, DateTimeOffset OccurredAt, string Message);

/// <summary>
/// Produces synthetic camera output. Opens no socket and contacts no device.
/// </summary>
public sealed class FakeCamera(TimeProvider timeProvider)
{
    /// <summary>
    /// A new scan with a new event ID, generated here once. Retries reuse the
    /// returned observation; a new scan is a new call.
    /// </summary>
    public ScanObservation EmitScan(FakeTestContext context, string barcode, decimal cameraScore, int cameraCount)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(barcode);
        return new ScanObservation(
            Guid.NewGuid(), context.ProductId, context.BatchId, barcode, cameraScore, cameraCount, Now());
    }

    public InputFault EmitInputFault(InputFaultKind kind) =>
        new(kind, Now(), kind switch
        {
            InputFaultKind.Disconnected => "FakeCamera: connection lost (synthetic). No scan was received.",
            InputFaultKind.MalformedMessage =>
                "FakeCamera: a message could not be parsed (synthetic). No scan was received.",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        });

    // UTC, whole microseconds: the precision the backend records and compares.
    private DateTimeOffset Now()
    {
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        return new DateTimeOffset(now.Ticks - (now.Ticks % 10), TimeSpan.Zero);
    }
}
