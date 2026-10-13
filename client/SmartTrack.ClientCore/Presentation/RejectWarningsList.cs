using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Presentation;

/// <summary>
/// The Reject Request warnings loaded so far, for display.
///
/// Reading only. This class knows the API client and nothing else: it has no
/// dispatcher and no driver, so refreshing or paging the list cannot start a
/// dispatch for anything in it. A warning is information for a person, not an
/// instruction to send a late reject.
///
/// A loaded page is never presented as the whole list: <see cref="Summary"/>
/// always states how many are loaded, how many exist, and whether more remain.
/// </summary>
public sealed class RejectWarningsList(FakeScanApiClient api)
{
    public const int PageSize = 50;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<RejectRequestResponse> _items = [];
    private string? _nextCursor;

    public IReadOnlyList<RejectRequestResponse> Items => _items;

    /// <summary>The backend's count of all warnings at the last read. Null until one succeeded.</summary>
    public int? TotalCount { get; private set; }

    public bool HasMore { get; private set; }

    /// <summary>Why the last read did not succeed, or null. The list then shows older data.</summary>
    public string? LastError { get; private set; }

    public string Summary
    {
        get
        {
            if (TotalCount is null)
            {
                return LastError is null ? "Warnings not loaded." : $"Warnings NOT loaded. {LastError}";
            }

            var text = $"Reject warnings: {TotalCount} total, {_items.Count} loaded.";
            text += HasMore ? " MORE WARNINGS EXIST - use Load More." : " All loaded.";
            return LastError is null ? text : $"{text} LAST READ FAILED (showing older data): {LastError}";
        }
    }

    /// <summary>Reads the first page again and replaces what was loaded. New warnings appear here.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var page = await api.GetWarningsAsync(PageSize, null, cancellationToken);
            if (!page.IsConfirmed)
            {
                LastError = page.Message;
                return;
            }

            _items = [.. page.Value!.Items];
            Apply(page.Value);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Appends the next (older) page. Does nothing when no more exist.</summary>
    public async Task LoadMoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!HasMore || _nextCursor is null)
            {
                return;
            }

            var page = await api.GetWarningsAsync(PageSize, _nextCursor, cancellationToken);
            if (!page.IsConfirmed)
            {
                LastError = page.Outcome == ApiOutcome.Refused
                    ? $"The list position was refused; use Refresh. {page.Message}"
                    : page.Message;
                return;
            }

            var loaded = _items.Select(item => item.SourceEventId).ToHashSet();
            _items = [.. _items, .. page.Value!.Items.Where(item => loaded.Add(item.SourceEventId))];
            Apply(page.Value);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Apply(RejectWarningsPage page)
    {
        TotalCount = page.TotalCount;
        // Without a cursor there is no way to read on, whatever the flag says.
        HasMore = page.HasMore && page.NextCursor is not null;
        _nextCursor = page.NextCursor;
        LastError = null;
    }
}
