namespace SmartTrack.ClientCore.Api;

// Mirrors of the backend response models (app/api/internal_fake_scan_events.py,
// product_configuration.py, batches.py). Values are decided by the backend; the
// client only reads them. A response missing a required member, or carrying a
// value not listed here, is not understood and is treated as an unknown outcome.

public enum ScanResult
{
    Pass,
    Red,
    NoRead,
}

public enum RedReason
{
    Duplicate,
    LowScore,
    CountTooShort,
}

public enum BarcodeClaim
{
    FirstOccurrence,
    Duplicate,
    NotApplicable,
}

public enum RejectState
{
    Pending,
    Dispatching,
    Dispatched,
    DispatchFailed,
    Uncertain,
}

public enum RejectWarning
{
    NotDispatched,
    OutcomeUncertain,
    DispatchFailed,
}

/// <summary>What the client may report for its one attempt.</summary>
public enum DispatchReport
{
    Dispatched,
    DispatchFailed,
    Uncertain,
}

/// <summary>A logical Reject Request. No state means a product was physically rejected.</summary>
public sealed record RejectRequestResponse
{
    public required Guid SourceEventId { get; init; }
    public required string Barcode { get; init; }
    public required IReadOnlyList<RedReason> Reasons { get; init; }
    public required RejectState State { get; init; }
    public RejectWarning? Warning { get; init; }
    public Guid? DispatchAttemptId { get; init; }
    public DateTimeOffset? DispatchStartedAt { get; init; }
    public DateTimeOffset? DispatchResultAt { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ScanEventResponse
{
    public required Guid SourceEventId { get; init; }
    public required ScanResult Result { get; init; }
    public required IReadOnlyList<RedReason> Reasons { get; init; }
    public required BarcodeClaim BarcodeClaim { get; init; }
    public required Guid ProductId { get; init; }
    public Guid? BatchId { get; init; }
    public required Guid ProfileVersionId { get; init; }
    public required decimal MinCameraScore { get; init; }
    public required int ExpectedCameraCount { get; init; }
    public required bool HistoryRecorded { get; init; }
    public RejectRequestResponse? RejectRequest { get; init; }
    public required DateTimeOffset RecordedAt { get; init; }
    public required bool Replayed { get; init; }

    // Phase 1.1G-M1. True only when the backend kept the extra Camera fields and
    // issues with the History row; they are then echoed exactly. With History
    // OFF nothing of them is kept and both lists are null (owner decision D6).
    // Required: an answer without it is not understood (unknown outcome, never
    // dispatched), and it must equal history_recorded (ScanResponseConsistency).
    // This is a response requirement only; the request and its version-2
    // fingerprint are unchanged for a scan without Camera fields.
    public required bool TraceabilityRecorded { get; init; }
    public IReadOnlyList<CameraFieldView>? CameraFields { get; init; }
    public IReadOnlyList<CameraFieldIssueView>? CameraFieldIssues { get; init; }

    /// <summary>Accepted names that are not columns of the Batch: its catalogue is full.</summary>
    public IReadOnlyList<string> UncataloguedFieldNames { get; init; } = [];

    // Phase 1.1G-M2. The stored snapshot of the operator fixed fields, resolved by
    // the backend (Batch > Product > Factory) and never by this client. A separate
    // namespace from CameraFields (D8). Null with History OFF (D16) or when none applied.
    public IReadOnlyList<FixedFieldView>? FixedFields { get; init; }

    public IReadOnlyList<string> UncataloguedFixedFieldNames { get; init; } = [];
}

public sealed record CameraFieldView
{
    public required int Position { get; init; }
    public required string Name { get; init; }
    public required string Value { get; init; }
}

public sealed record CameraFieldIssueView
{
    public required int Position { get; init; }
    public string? Name { get; init; }
    public required string Code { get; init; }
}

/// <summary>One operator fixed field as recorded with a scan (Phase 1.1G-M2).</summary>
public sealed record FixedFieldView
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required string Scope { get; init; }
    public required Guid CustomFieldId { get; init; }
    public required int Version { get; init; }
}

/// <summary>An operator fixed field and its current state (Phase 1.1G-M2).</summary>
/// <summary>One stored state of a fixed field (written once, never changed): the change history of a title.</summary>
public sealed record CustomFieldVersionResponse
{
    public required Guid CustomFieldId { get; init; }
    public required int VersionNumber { get; init; }
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required bool Enabled { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record CustomFieldResponse
{
    public required Guid Id { get; init; }
    public required Guid FactoryId { get; init; }
    public required string Scope { get; init; }
    public required Guid TargetId { get; init; }
    public Guid? ProductId { get; init; }
    public Guid? BatchId { get; init; }
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required bool Enabled { get; init; }
    public required int VersionNumber { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A fixed field as it would apply to a scan now (the backend's resolution).</summary>
public sealed record EffectiveFieldResponse
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required string Scope { get; init; }
    public required Guid CustomFieldId { get; init; }
    public required int Version { get; init; }
}

public sealed record HistorySettingResponse
{
    public required bool Enabled { get; init; }
    public DateTimeOffset? ChangedAt { get; init; }
}

public sealed record DispatchStartResponse
{
    public required bool Authorised { get; init; }
    public required RejectRequestResponse RejectRequest { get; init; }
}

public sealed record RejectWarningsPage
{
    public required IReadOnlyList<RejectRequestResponse> Items { get; init; }
    public required int TotalCount { get; init; }
    public required bool HasMore { get; init; }
    public string? NextCursor { get; init; }
}

public sealed record FactoryResponse
{
    public required Guid Id { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
}

public sealed record ProductResponse
{
    public required Guid Id { get; init; }
    public required Guid FactoryId { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
}

public sealed record BatchResponse
{
    public required Guid Id { get; init; }
    public required Guid FactoryId { get; init; }
    public required string Code { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>
/// One version of a Product's Barcode Profile. Versions are only ever added;
/// the one with the highest number is in force. The limits are the backend's:
/// the client displays them and never applies them to a scan.
/// </summary>
public sealed record BarcodeProfileVersionResponse
{
    public required Guid Id { get; init; }
    public required Guid ProductId { get; init; }
    public required int VersionNumber { get; init; }
    public required decimal MinCameraScore { get; init; }
    public required int ExpectedCameraCount { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A Product associated with a Batch. Not a whitelist: scans do not depend on it.</summary>
public sealed record BatchProductResponse
{
    public required Guid BatchId { get; init; }
    public required Guid ProductId { get; init; }
}

/// <summary>A list answer, wrapped so that every result is a reference type.</summary>
public sealed record ItemList<T>(IReadOnlyList<T> Items);
