using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.History;

/// <summary>What the History tab shows about the loaded sequence.</summary>
public enum HistoryState
{
    /// <summary>Nothing read yet for the current filters.</summary>
    NotLoaded,
    Loading,
    /// <summary>Pages read; more may follow (<see cref="HistoryBrowser.HasMore"/>).</summary>
    Loaded,
    /// <summary>The last read failed. Rows already shown stay, marked as such; nothing was guessed.</summary>
    Failed,
    /// <summary>The sequence cannot continue (columns changed, cursor refused): Refresh starts a new one.</summary>
    RestartNeeded,
}

/// <summary>
/// One History sequence (Phase 1.1G-M3-2): the first page for a set of filters, then "Load
/// more" with the backend's cursor. Read only: it calls GET /api/v1/history/scans and nothing
/// else. Modelled on RejectWarningsList (cursor pager) and FixedFieldEditor (load generation).
///
/// - Search or Refresh starts a new sequence; an answer to an older sequence is ignored.
/// - A page is appended only when it is the backend's understood answer AND consistent with
///   the sequence (same view, same pinned columns, aligned values, no repeated scan, recorded
///   times not increasing, RED exactly when there is a reason). Otherwise nothing is appended.
/// - An unknown outcome keeps the rows already shown and the cursor: "Load more" may be tried
///   again and can never add a page twice (only a confirmed page moves the cursor).
/// - A refused later page (409 columns changed, 422 cursor) asks for a Refresh.
/// - At most <see cref="MaxRows"/> rows are kept; beyond that the operator narrows the filters.
///   This bound is the tab's only; the Excel export bound (M3-3) is separate.
/// </summary>
public sealed class HistoryBrowser(
    Func<HistoryQuery, string?, CancellationToken, Task<ApiResult<HistoryPageView>>> load)
{
    /// <summary>The most rows the History tab keeps (owner decision, M3-2).</summary>
    public const int MaxRows = 5_000;

    public const string NotLoadedMessage = "History not loaded. Choose filters and press Search.";

    private readonly object _gate = new();
    private readonly List<HistoryScanView> _rows = [];
    private readonly HashSet<Guid> _seen = [];
    private long _generation;

    /// <summary>Raised after any change. Any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>Changes exactly when a new sequence starts (Search or Refresh). Never while paging.</summary>
    public long Sequence
    {
        get { lock (_gate) { return _generation; } }
    }

    public HistoryQuery? Query { get; private set; }
    public HistoryViewKind? View { get; private set; }
    public IReadOnlyList<HistoryColumnView> Columns { get; private set; } = [];
    public long? ColumnSetVersion { get; private set; }
    public string? NextCursor { get; private set; }
    public bool HasMore { get; private set; }
    public HistoryState State { get; private set; } = HistoryState.NotLoaded;
    public string Message { get; private set; } = NotLoadedMessage;

    public IReadOnlyList<HistoryScanView> Rows
    {
        get { lock (_gate) { return [.. _rows]; } }
    }

    public int RowCount
    {
        get { lock (_gate) { return _rows.Count; } }
    }

    public bool AtRowLimit
    {
        get { lock (_gate) { return _rows.Count >= MaxRows; } }
    }

    public bool CanLoadMore
    {
        get
        {
            lock (_gate)
            {
                return Query is not null && NextCursor is not null && _rows.Count < MaxRows
                       && State is HistoryState.Loaded or HistoryState.Failed;
            }
        }
    }

    /// <summary>Reads the first page for <paramref name="query"/>, discarding the previous sequence.</summary>
    public Task LoadFirstAsync(HistoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        long generation;
        bool send;
        lock (_gate)
        {
            generation = ++_generation;
            Query = query;
            View = null;
            Columns = [];
            ColumnSetVersion = null;
            NextCursor = null;
            HasMore = false;
            _rows.Clear();
            _seen.Clear();
            send = query.Problem() is null;
            State = send ? HistoryState.Loading : HistoryState.NotLoaded;
            Message = send ? "Reading History from the backend..." : query.Problem()!;
        }

        Raise();
        return send ? ReadAsync(generation, query, cursor: null, cancellationToken) : Task.CompletedTask;
    }

    /// <summary>Reads the first page again with the current filters (newest scans, new pinned columns).</summary>
    public Task RefreshAsync(CancellationToken cancellationToken) =>
        Query is { } query ? LoadFirstAsync(query, cancellationToken) : Task.CompletedTask;

    /// <summary>Reads the next page of the current sequence, if there is one.</summary>
    public Task LoadMoreAsync(CancellationToken cancellationToken)
    {
        long generation;
        HistoryQuery query;
        string cursor;
        lock (_gate)
        {
            if (Query is null || NextCursor is null || State is HistoryState.Loading or HistoryState.RestartNeeded
                or HistoryState.NotLoaded || _rows.Count >= MaxRows)
            {
                return Task.CompletedTask;
            }

            generation = _generation;
            query = Query;
            cursor = NextCursor;
            State = HistoryState.Loading;
            Message = "Reading the next page...";
        }

        Raise();
        return ReadAsync(generation, query, cursor, cancellationToken);
    }

    private async Task ReadAsync(long generation, HistoryQuery query, string? cursor, CancellationToken cancellationToken)
    {
        ApiResult<HistoryPageView> result;
        try
        {
            result = await load(query, cursor, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (generation == _generation)
                {
                    State = _rows.Count == 0 && cursor is null ? HistoryState.NotLoaded : HistoryState.Failed;
                    Message = "Reading History was cancelled. The rows shown are those read before.";
                }
            }

            Raise();
            throw;
        }

        lock (_gate)
        {
            if (generation != _generation)
            {
                return; // an answer to an older sequence: ignored
            }

            Apply(result, query, cursor);
        }

        Raise();
    }

    /// <summary>Takes in one answer of the current sequence. Called under the lock.</summary>
    private void Apply(ApiResult<HistoryPageView> result, HistoryQuery query, string? cursor)
    {
        if (result.Outcome == ApiOutcome.Refused)
        {
            // 409 history_columns_changed, or a refused cursor: this sequence cannot go on.
            var restart = cursor is not null && result.StatusCode is 409 or 422;
            State = restart ? HistoryState.RestartNeeded : HistoryState.Failed;
            Message = restart
                ? $"History cannot continue this list: {result.Message} Press Refresh to read it again from the newest scan."
                : result.StatusCode == 404
                    ? $"History was not read: the chosen Batch or Product no longer exists. {result.Message}"
                    : $"History was not read. {result.Message}";
            return;
        }

        if (!result.IsConfirmed || result.Value is not { } page)
        {
            State = HistoryState.Failed;
            Message = _rows.Count == 0
                ? $"History NOT read. {result.Message}"
                : $"History NOT read. {result.Message} The rows shown are those read before.";
            return;
        }

        if (Inconsistent(page, query, cursor) is { } problem)
        {
            State = HistoryState.Failed;
            Message = $"History answer not understood ({problem}). Nothing was added.";
            return;
        }

        if (cursor is null)
        {
            View = page.View;
            Columns = page.Columns;
            ColumnSetVersion = page.ColumnSetVersion;
        }

        foreach (var item in page.Items)
        {
            _rows.Add(item);
            _seen.Add(item.SourceEventId);
        }

        NextCursor = page.NextCursor;
        HasMore = page.HasMore;
        State = HistoryState.Loaded;
        Message = _rows.Count == 0
            ? "No recorded scan matches these filters. Scans recorded while History was OFF are never listed."
            : _rows.Count >= MaxRows && page.HasMore
                ? $"{_rows.Count} scans shown: the most this tab keeps. Narrow the filters to see older scans."
                : $"{_rows.Count} {(_rows.Count == 1 ? "scan" : "scans")} · Newest first{(page.HasMore ? " · More available (Load more)" : "")}";
    }

    /// <summary>
    /// True when <paramref name="row"/> comes strictly after <paramref name="previous"/> in the
    /// backend's order: newest recorded time first, then the event ID descending. The backend
    /// (PostgreSQL) compares UUIDs byte by byte, which is the order of their hexadecimal text.
    /// </summary>
    internal static bool ComesAfter(HistoryScanView row, HistoryScanView previous)
    {
        if (row.RecordedAt != previous.RecordedAt)
        {
            return row.RecordedAt < previous.RecordedAt;
        }

        return string.CompareOrdinal(row.SourceEventId.ToString("N"), previous.SourceEventId.ToString("N")) < 0;
    }

    /// <summary>Required members that an answer could still carry as an explicit null.</summary>
    private static bool HasNullMember(HistoryScanView item) =>
        item.Reasons is null || item.CameraFields is null || item.CameraFieldIssues is null || item.FixedFields is null
        || item.ColumnValues is null || item.OtherFields is null || item.Barcode is null || item.CameraScore is null
        || item.ScoreThreshold is null || item.FactoryCode is null || item.ProductCode is null || item.ProductName is null;

    /// <summary>Why a confirmed page cannot be appended to this sequence, or null. Called under the lock.</summary>
    private string? Inconsistent(HistoryPageView page, HistoryQuery query, string? cursor)
    {
        // An explicit null for a required collection is a malformed answer, never an exception.
        if (page.Items is null || page.Columns is null)
        {
            return "a required list is null";
        }

        if (page.Items.Any(item => item is null) || page.Columns.Any(column => column is null))
        {
            return "a null element";
        }

        if (page.Items.Any(HasNullMember))
        {
            return "a required value is null";
        }

        if ((page.View == HistoryViewKind.Batch) != query.BatchId.HasValue)
        {
            return "the view does not match the Batch filter";
        }

        if (page.View == HistoryViewKind.All && (page.Columns.Count > 0 || page.ColumnSetVersion is not null))
        {
            return "columns without a Batch filter";
        }

        if (page.HasMore != (page.NextCursor is not null) || page.Items.Count > query.PageSize)
        {
            return "inconsistent paging";
        }

        if (cursor is not null && (page.ColumnSetVersion != ColumnSetVersion || !page.Columns.SequenceEqual(Columns)))
        {
            return "the pinned columns changed";
        }

        var last = cursor is null || _rows.Count == 0 ? null : _rows[^1];
        var ids = new HashSet<Guid>();
        foreach (var item in page.Items)
        {
            if (item.ColumnValues.Count != page.Columns.Count || item.ColumnValues.Any(v => v is null)
                || item.ColumnValues.Any(v => v.Present != (v.Value is not null))
                || item.OtherFields.Any(f => f is null) || item.CameraFields.Any(f => f is null)
                || item.CameraFieldIssues.Any(f => f is null) || item.FixedFields.Any(f => f is null)
                || item.Reasons.Count != item.Reasons.Distinct().Count()
                || (item.Result == ScanResult.Red) != (item.Reasons.Count > 0)
                || (query.BatchId is { } batch && item.BatchId != batch)
                || (query.ProductId is { } product && item.ProductId != product))
            {
                return "a malformed row";
            }

            if (_seen.Contains(item.SourceEventId) || !ids.Add(item.SourceEventId))
            {
                return "a scan listed twice";
            }

            // Newest first by recorded time, then event ID, across page boundaries too.
            if (last is { } previous && !ComesAfter(item, previous))
            {
                return "rows out of order";
            }

            last = item;
        }

        return null;
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}
