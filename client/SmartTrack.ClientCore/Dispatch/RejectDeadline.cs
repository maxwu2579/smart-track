namespace SmartTrack.ClientCore.Dispatch;

/// <summary>
/// The moment after which one Reject request may no longer be written, on the process's
/// monotonic clock (<see cref="TimeProvider.GetTimestamp"/>), so a change of the system clock
/// cannot make a request look early or late. Wall-clock times (<see cref="TimeProvider.GetUtcNow"/>)
/// are kept for the audit record only, never for this measurement.
/// </summary>
public readonly record struct RejectDeadline(long Timestamp, TimeProvider Time)
{
    /// <summary>A deadline <paramref name="window"/> after a capture stamped on the same monotonic clock.</summary>
    public static RejectDeadline AfterCapture(long capturedTimestamp, TimeSpan window, TimeProvider time) =>
        new(capturedTimestamp + Ticks(window, time), time);

    public bool IsExpired => Time.GetTimestamp() >= Timestamp;

    /// <summary>Time left; zero or negative once expired.</summary>
    public TimeSpan Remaining => TimeSpan.FromSeconds((double)(Timestamp - Time.GetTimestamp()) / Time.TimestampFrequency);

    /// <summary>How long ago the deadline passed (zero when it has not).</summary>
    public TimeSpan Overdue => Remaining < TimeSpan.Zero ? -Remaining : TimeSpan.Zero;

    private static long Ticks(TimeSpan span, TimeProvider time) => (long)(span.TotalSeconds * time.TimestampFrequency);
}

/// <summary>
/// A Reject write that was refused on the device's own thread before the vendor call began: the
/// deadline had passed, the request was cancelled or abandoned, the interlock was latched or the
/// driver was closed. It is known that nothing was written.
/// </summary>
public sealed class RejectWriteNotStartedException() : Exception("The Reject write was not started: nothing was written.");
