namespace SmartTrack.ClientCore.Api;

public enum ApiOutcome
{
    /// <summary>The backend answered with a success response that was understood.</summary>
    Confirmed,

    /// <summary>The backend refused the request. Definite: sending it again unchanged cannot succeed.</summary>
    Refused,

    /// <summary>
    /// It is not known whether the backend processed the request: no answer, a
    /// timeout, a server error, <c>commit_outcome_unknown</c> or an answer that
    /// could not be understood. Never a success.
    /// </summary>
    Unknown,
}

/// <summary>What is known after a request and its bounded retries. Messages are safe to display.</summary>
public sealed record ApiResult<T>(
    ApiOutcome Outcome,
    T? Value,
    int? StatusCode,
    string? ErrorCode,
    string Message,
    int Attempts)
    where T : class
{
    public bool IsConfirmed => Outcome == ApiOutcome.Confirmed && Value is not null;
}

/// <summary>
/// The last thing learned about the link to the backend, for display. "Reachable"
/// means an HTTP answer arrived, whatever it said.
///
/// The one source of the connection status: every request of the client reports
/// here, the health check included, so two places of the window cannot disagree.
/// What it holds is a past observation with its time, never a promise about now.
/// </summary>
public sealed class BackendLink(TimeProvider timeProvider)
{
    private readonly object _gate = new();
    private bool? _reachable;
    private string? _lastFault;
    private DateTimeOffset? _lastFaultAt;
    private DateTimeOffset? _observedAt;

    public event EventHandler? Changed;

    /// <summary>When the last answer, or the last failure to get one, was observed.</summary>
    public DateTimeOffset? ObservedAt
    {
        get { lock (_gate) { return _observedAt; } }
    }

    public bool? IsReachable
    {
        get { lock (_gate) { return _reachable; } }
    }

    public (string Message, DateTimeOffset At)? LastFault
    {
        get { lock (_gate) { return _lastFault is null ? null : (_lastFault, _lastFaultAt!.Value); } }
    }

    internal void Report(bool reachable, string? fault)
    {
        lock (_gate)
        {
            _reachable = reachable;
            _observedAt = timeProvider.GetUtcNow();
            if (fault is not null)
            {
                _lastFault = fault;
                _lastFaultAt = timeProvider.GetUtcNow();
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
