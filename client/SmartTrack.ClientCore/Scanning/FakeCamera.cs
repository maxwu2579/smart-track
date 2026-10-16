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
    DateTimeOffset CapturedAt)
{
    /// <summary>
    /// Extra Camera fields (Phase 1.1G-M1): traceability text, never evaluated by
    /// anyone. In position order. Empty for a scan without a Camera line.
    /// </summary>
    public IReadOnlyList<CameraField> CameraFields { get; init; } = [];

    /// <summary>Segments of the Camera line that were not used as fields. Never their values.</summary>
    public IReadOnlyList<CameraFieldIssue> CameraFieldIssues { get; init; } = [];
}

/// <summary>A Camera line turned into a scan, or into an input fault (never both).</summary>
public sealed record CameraEmission(ScanObservation? Observation, InputFault? Fault);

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

    /// <summary>
    /// A synthetic Camera line (<c>OCR=…;Score=…;Count=…;Name=Value…</c>) parsed
    /// as a real one would be. A line whose core cannot be read is an input fault
    /// and is never submitted; problems in extra fields only become issues. The
    /// line itself is not kept (owner decision D13).
    /// </summary>
    public CameraEmission EmitFrame(FakeTestContext context, string line)
    {
        ArgumentNullException.ThrowIfNull(context);
        return CameraEmissions.From(context, CameraLineParser.ParseText(line), Now(), "FakeCamera");
    }

    public InputFault EmitInputFault(InputFaultKind kind) =>
        new(kind, Now(), kind switch
        {
            InputFaultKind.Disconnected => "FakeCamera: connection lost (synthetic). No scan was received.",
            InputFaultKind.MalformedMessage =>
                "FakeCamera: a message could not be parsed (synthetic). No scan was received.",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        });

    private DateTimeOffset Now() => CameraEmissions.Microseconds(timeProvider.GetUtcNow());
}

/// <summary>
/// Turns one parsed Camera frame into a scan or an input fault, the same way for
/// every Camera source (FakeCamera lines and the real SICK adapter). A frame whose
/// core cannot be read is an input fault and is never submitted; problems in extra
/// fields only become issues. Nothing of the frame text is kept (D13).
/// </summary>
public static class CameraEmissions
{
    public static CameraEmission From(
        FakeTestContext context, CameraLineResult parsed, DateTimeOffset capturedAt, string source)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parsed);
        var at = Microseconds(capturedAt);
        if (parsed.Frame is not { } frame)
        {
            var detail = parsed.FaultDetail.Length > 0 ? $" ({parsed.FaultDetail})" : "";
            return new(null, new InputFault(
                InputFaultKind.MalformedMessage, at,
                $"{source}: the Camera line could not be used: {parsed.FaultCode}{detail}. No scan was received."));
        }

        var (fields, issues) = CameraFieldRules.Enforce(frame.Fields, frame.Issues);
        return new(
            new ScanObservation(
                Guid.NewGuid(), context.ProductId, context.BatchId, frame.Barcode, frame.CameraScore,
                frame.CameraCount, at)
            {
                CameraFields = fields,
                CameraFieldIssues = issues,
            },
            null);
    }

    /// <summary>UTC, whole microseconds: the precision the backend records and compares.</summary>
    public static DateTimeOffset Microseconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - (utc.Ticks % 10), TimeSpan.Zero);
    }
}
