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
/// </summary>
public sealed class BackendLink(TimeProvider timeProvider)
{
    private readonly object _gate = new();
    private bool? _reachable;
    private string? _lastFault;
    private DateTimeOffset? _lastFaultAt;

    public event EventHandler? Changed;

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
            if (fault is not null)
            {
                _lastFault = fault;
                _lastFaultAt = timeProvider.GetUtcNow();
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
