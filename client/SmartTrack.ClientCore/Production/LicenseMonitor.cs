using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

public enum LicenseBannerTone { Warn, Bad }
public sealed record LicenseBanner(string Text, LicenseBannerTone Tone);

/// <summary>Maintains the last confirmed license without affecting a running session.</summary>
public sealed class LicenseMonitor : IDisposable
{
    private readonly LicenseClient _client;
    private readonly UserSession _session;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _requests = new(1, 1);
    private LicenseStatus? _status;
    private DateTimeOffset? _readAt;
    private long _sequence;
    private volatile bool _disposed;

    public LicenseMonitor(LicenseClient client, UserSession session, TimeProvider time)
    {
        _client = client;
        _session = session;
        _time = time;
        _session.Changed += SessionChanged;
        _timer = time.CreateTimer(_ => _ = RefreshSafelyAsync(), null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        if (session.IsLoggedIn)
        {
            _ = RefreshSafelyAsync();
        }
    }

    public event EventHandler? Changed;
    public LicenseStatus? Status { get { lock (_gate) { return _status; } } }
    public DateTimeOffset? ReadAt { get { lock (_gate) { return _readAt; } } }

    private void SessionChanged(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _sequence);
        if (_session.IsLoggedIn)
        {
            _ = RefreshSafelyAsync();
        }
    }

    private async Task RefreshSafelyAsync()
    {
        try
        {
            await RefreshAsync();
        }
        catch (Exception)
        {
            // Background refresh is best effort.
        }
    }

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var token = _session.Token;
        if (_disposed || token is null)
        {
            return false;
        }
        await _requests.WaitAsync(cancellationToken);
        try
        {
            if (_disposed || _session.Token != token)
            {
                return false;
            }
            var sequence = Interlocked.Increment(ref _sequence);
            var result = await _client.GetStatusAsync(cancellationToken);
            return result.Ok && result.Value is not null && Publish(result.Value, token, sequence);
        }
        finally
        {
            _requests.Release();
        }
    }

    public async Task<AdminResult<LicenseStatus>> ApplyKeyAsync(string text, CancellationToken cancellationToken = default)
    {
        var token = _session.Token;
        if (_disposed || token is null)
        {
            return new(false, null, "session_required", "Your session has ended. Log in again.");
        }
        await _requests.WaitAsync(cancellationToken);
        try
        {
            if (_disposed || _session.Token != token)
            {
                return new(false, null, "session_required", "Your session has ended. Log in again.");
            }
            var sequence = Interlocked.Increment(ref _sequence);
            var result = await _client.ApplyKeyAsync(text, cancellationToken);
            if (result.Ok && result.Value is not null)
            {
                Publish(result.Value, token, sequence);
            }
            return result;
        }
        finally
        {
            _requests.Release();
        }
    }

    private bool Publish(LicenseStatus status, string token, long sequence)
    {
        lock (_gate)
        {
            if (_disposed || _session.Token != token || Interlocked.Read(ref _sequence) != sequence)
            {
                return false;
            }
            _status = status;
            _readAt = _time.GetUtcNow();
        }
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler)handler)(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // A presentation subscriber cannot affect a production operation.
            }
        }
        return true;
    }

    public static string? StartBlock(LicenseStatus? status)
    {
        if (status is null || !status.Enforced || status.State is "active" or "expiring")
        {
            return null;
        }
        return status.State switch
        {
            "none" => "No license is installed. START is blocked. Open Settings › LICENSE.",
            "expired" => "The license has expired. START is blocked. Open Settings › LICENSE.",
            "clock_problem" => "The computer's clock was set back. START is blocked until it is corrected. Open Settings › LICENSE.",
            "not_configured" => "License checking is not configured. START is blocked. Open Settings › LICENSE.",
            "machine_id_unavailable" => "The Machine ID cannot be read. START is blocked. Open Settings › LICENSE.",
            _ => "The license status is unknown. START is blocked. Open Settings › LICENSE.",
        };
    }

    /// <summary>The time left until the expiry, for display: "2 days 20 hours", "5 hours" or "less than 1 hour".</summary>
    public static string Remaining(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var left = expiresAt - now;
        if (left < TimeSpan.FromHours(1))
        {
            return left <= TimeSpan.Zero ? "0 hours" : "less than 1 hour";
        }

        var days = (int)left.TotalDays;
        var hours = left.Hours;
        var dayText = days == 1 ? "1 day" : $"{days} days";
        var hourText = hours == 1 ? "1 hour" : $"{hours} hours";
        return days == 0 ? hourText : hours == 0 ? dayText : $"{dayText} {hourText}";
    }

    public static LicenseBanner? Banner(LicenseStatus? status, DateTimeOffset? now = null)
    {
        if (status?.State == "expiring")
        {
            var left = status.ExpiresAt is { } expires
                ? Remaining(expires, now ?? DateTimeOffset.UtcNow)
                : $"{status.DaysLeft ?? 0} day(s)";
            return new($"The license expires in {left}. Renew it in Settings › LICENSE.", LicenseBannerTone.Warn);
        }
        var blocker = StartBlock(status);
        return blocker is null ? null : new(blocker, LicenseBannerTone.Bad);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _session.Changed -= SessionChanged;
        _timer.Dispose();
        Interlocked.Increment(ref _sequence);
    }
}
