namespace SmartTrack.ClientCore.Api;

/// <summary>Roles returned by the backend.</summary>
public enum UserRole { Super, FactoryAdmin, Operator }

/// <summary>Non-secret information about the signed-in user.</summary>
public sealed record CurrentUser(Guid Id, string Username, string DisplayName, UserRole Role, Guid? FactoryId, IReadOnlyList<string> Features);

/// <summary>Why the current session ended.</summary>
public enum SignedOutReason { None, LoggedOut, Expired }

/// <summary>One in-memory user session; credentials are never persisted.</summary>
public sealed class UserSession
{
    private readonly object _gate = new();
    private string? _token;
    private CurrentUser? _user;
    private SignedOutReason _reason;

    /// <summary>May be raised on a background thread; UI subscribers must marshal to the UI thread.</summary>
    public event EventHandler? Changed;

    public CurrentUser? User { get { lock (_gate) { return _user; } } }
    public bool IsLoggedIn { get { lock (_gate) { return _token is not null && _user is not null; } } }
    public SignedOutReason LastSignOut { get { lock (_gate) { return _reason; } } }

    internal string? Token { get { lock (_gate) { return _token; } } }

    internal string? Start(string token, CurrentUser user)
    {
        string? previous;
        lock (_gate)
        {
            previous = _token;
            _token = token;
            _user = user;
            _reason = SignedOutReason.None;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return previous;
    }

    internal string? Clear(SignedOutReason reason)
    {
        string? previous;
        lock (_gate)
        {
            previous = _token;
            _token = null;
            _user = null;
            _reason = reason;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return previous;
    }

    internal void ExpireIf(string token)
    {
        lock (_gate)
        {
            if (_token != token)
            {
                return;
            }
            _token = null;
            _user = null;
            _reason = SignedOutReason.Expired;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateIf(string token, CurrentUser user)
    {
        lock (_gate)
        {
            if (_token != token)
            {
                return;
            }
            _user = user;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
