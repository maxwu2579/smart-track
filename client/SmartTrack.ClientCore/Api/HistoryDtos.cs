namespace SmartTrack.ClientCore.Api;

// Phase 1.1G-M3-2: the client side of GET /api/v1/history/scans (M3-1 contract, section 11.3).
// Read with FakeScanApiClient's JSON options (snake_case, SNAKE_UPPER enums, nullable
// annotations respected), so a null where a value is required is an answer not understood.
// Reuses CameraFieldView, CameraFieldIssueView and FixedFieldView from FakeScanDtos.cs.

public enum HistoryViewKind
{
    Batch,
    All,
}

public enum FieldSource
{
    Camera,
    Fixed,
}

public sealed record HistoryColumnView
{
    public required FieldSource Source { get; init; }
    public required string NameKey { get; init; }
    public required string DisplayName { get; init; }
    public required long Ordinal { get; init; }
}

public sealed record ColumnValueView
{
    /// <summary>False: the scan recorded no value for this column (shown as missing, never guessed).</summary>
    public required bool Present { get; init; }
    public string? Value { get; init; }
}

public sealed record SourcedFieldView
{
    public required FieldSource Source { get; init; }
    public required string Name { get; init; }
    public required string Value { get; init; }
}

public sealed record HistoryScanView
{
    public required Guid SourceEventId { get; init; }
    public required DateTimeOffset RecordedAt { get; init; }
    public required DateTimeOffset CapturedAt { get; init; }
    public required Guid FactoryId { get; init; }
    public required string FactoryCode { get; init; }
    public required Guid ProductId { get; init; }
    public required string ProductCode { get; init; }
    public required string ProductName { get; init; }
    public Guid? BatchId { get; init; }
    public string? BatchCode { get; init; }
    public required string Barcode { get; init; }
    public string? Operator { get; init; }
    /// <summary>Scan-time snapshot (Leschaco): null when the Product code is not a SAP code, or nothing was mapped.</summary>
    public string? SapCode { get; init; }
    public string? DnNumber { get; init; }
    public string? Customer { get; init; }
    public string? CartonExtra { get; init; }
    /// <summary>Text with the stored scale ("85.50"). Never parsed into a number for display.</summary>
    public required string CameraScore { get; init; }
    public required int CameraCount { get; init; }
    public required ScanResult Result { get; init; }
    public required IReadOnlyList<RedReason> Reasons { get; init; }
    public RejectState? RejectRequestState { get; init; }
    public required Guid ProfileVersionId { get; init; }
    public required int ProfileVersionNumber { get; init; }
    public required string ScoreThreshold { get; init; }
    public required int ExpectedCameraCount { get; init; }
    public required IReadOnlyList<CameraFieldView> CameraFields { get; init; }
    public required IReadOnlyList<CameraFieldIssueView> CameraFieldIssues { get; init; }
    public required IReadOnlyList<FixedFieldView> FixedFields { get; init; }
    public required IReadOnlyList<ColumnValueView> ColumnValues { get; init; }
    public required IReadOnlyList<SourcedFieldView> OtherFields { get; init; }
}

public sealed record HistoryPageView
{
    public required HistoryViewKind View { get; init; }
    public required IReadOnlyList<HistoryColumnView> Columns { get; init; }
    public long? ColumnSetVersion { get; init; }
    public required IReadOnlyList<HistoryScanView> Items { get; init; }
    public required bool HasMore { get; init; }
    public string? NextCursor { get; init; }
}
