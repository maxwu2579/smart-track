using System.Globalization;

namespace SmartTrack.ClientCore.History;

/// <summary>
/// The site's time for this edition (owner decision 2026-12-03): Singapore, UTC+08:00 all year (no daylight saving), as
/// the History Excel shows it. Shown times are this offset; a picker's wall time is read in it and sent as an instant.
/// </summary>
public static class SiteTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    public const string Label = "UTC+08:00";

    public static string Text(DateTimeOffset value, string format = "yyyy-MM-dd HH:mm:ss.fff") =>
        value.ToOffset(Offset).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Today in site time, from 00:00 to the next 00:00, as picker wall times.</summary>
    public static (DateTime From, DateTime To) TodayPickerRange(DateTimeOffset now)
    {
        var day = now.ToOffset(Offset).Date;
        return (DateTime.SpecifyKind(day, DateTimeKind.Unspecified), DateTime.SpecifyKind(day.AddDays(1), DateTimeKind.Unspecified));
    }

    /// <summary>A picker's wall time read as site time, exactly as typed, whatever the computer's own time zone.</summary>
    public static DateTimeOffset FromWallTime(DateTime wallTime) =>
        new(DateTime.SpecifyKind(wallTime, DateTimeKind.Unspecified), Offset);

    public static DateTimeOffset? Bound(bool enabled, DateTime wallTime) => enabled ? FromWallTime(wallTime) : null;
}
