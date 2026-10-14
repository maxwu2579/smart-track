using System.Globalization;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Presentation;

public enum BackendStatusKind
{
    /// <summary>Nothing was observed yet, or the last answer is too old to describe the present.</summary>
    Unknown,
    Reachable,
    NotReachable,
}

/// <summary>
/// The connection status as text, from the one source (<see cref="BackendLink"/>).
/// An answer says the backend was reachable at that moment. After
/// <see cref="FreshFor"/> without news it is no longer shown as the current
/// state but as UNKNOWN with its time. That span is a display setting of this
/// window; it is not a device or PLC timing rule.
/// </summary>
public sealed record BackendStatus(BackendStatusKind Kind, string Text)
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);

    public static BackendStatus Describe(BackendLink link, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.IsReachable is not { } reachable || link.ObservedAt is not { } at)
        {
            return new(BackendStatusKind.Unknown, "Backend: UNKNOWN - not contacted yet");
        }

        var time = at.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var age = now - at;
        if (age > FreshFor)
        {
            var seconds = ((long)age.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            return new(
                BackendStatusKind.Unknown,
                reachable
                    ? $"Backend: UNKNOWN - last answer {time} UTC, {seconds} s ago (stale)"
                    : $"Backend: UNKNOWN - last attempt failed {time} UTC, {seconds} s ago (stale)");
        }

        return reachable
            ? new(BackendStatusKind.Reachable, $"Backend: REACHABLE - last answer {time} UTC")
            : new(BackendStatusKind.NotReachable, $"Backend: NOT REACHABLE - checked {time} UTC");
    }

    /// <summary>Whether a new check is due: nothing known, or what is known is stale.</summary>
    public static bool IsStale(BackendLink link, DateTimeOffset now) =>
        link.ObservedAt is not { } at || now - at > FreshFor;
}
