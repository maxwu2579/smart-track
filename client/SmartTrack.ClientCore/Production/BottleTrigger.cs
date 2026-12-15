using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Production;

/// <summary>
/// Trigger mode of the real Camera: one picture per bottle, asked for by Smart Track.
///
/// The PLC counts the bottles that stop under the camera in a D register (the bottle counter, +1 per bottle). Smart
/// Track reads it every few milliseconds through its own MX Component control; each step of 1 is one bottle, for
/// which it sends <c>TRIGGER;Seq=&lt;n&gt;</c> on the Camera connection. The camera program (vision) answers exactly
/// one result line carrying the same Seq. So each bottle that stopped gives exactly one scan:
///
/// - the answer with its Seq, when it comes within the answer time;
/// - otherwise a NO_READ made here (<c>OCR=;Score=0;Count=0;Seq=&lt;n&gt;;Answer=NONE</c>, or <c>Answer=NOT_SENT</c>
///   when the trigger could not be sent), which the backend rejects like any NO_READ;
/// - an answer that comes later, or one with no Seq or an unknown Seq, is never a scan (a fault), so a bottle is
///   never counted twice.
///
/// The scan's monotonic time is the moment the bottle was seen in the counter, so the Reject time window runs from
/// the bottle, not from the answer. A counter that jumps by more than one means bottles passed without a picture: a
/// fault naming how many. A counter that goes back or jumps implausibly far was reset: a fault, and counting
/// starts again from the new value.
/// </summary>
/// <param name="NumberDevice">Where each rejected bottle's counter value is written before the Reject, or "" for none.</param>
public sealed record BottleTriggerSettings(string CounterDevice, TimeSpan Poll, TimeSpan AnswerTimeout, string NumberDevice = "")
{
    public const int DefaultPollMilliseconds = 10;
    public const int DefaultAnswerMilliseconds = 500;
    public const int MinAnswerMilliseconds = 50;
    public const int MaxAnswerMilliseconds = 10000;

    /// <summary>Null when the bottle counter is off (empty), otherwise the settings; <paramref name="problem"/> when they cannot be used.</summary>
    public static BottleTriggerSettings? From(MachineOptions options, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(options);
        problem = null;
        if (string.IsNullOrWhiteSpace(options.BottleCounter))
        {
            return null;
        }

        if (CounterProblem(options.BottleCounter) is { } counter)
        {
            problem = counter;
            return null;
        }

        if (!options.UsesMxComponent)
        {
            problem = $"the bottle counter {options.BottleCounter} is read through MX Component, but the machine link is Simulated. "
                      + "Set the machine link to MX Component (Settings › Machine link), or clear the bottle counter.";
            return null;
        }

        if (AnswerProblem(options.CameraAnswerMilliseconds) is { } answer)
        {
            problem = answer;
            return null;
        }

        if (NumberProblem(options.BottleCounter, options.BottleNumber) is { } number)
        {
            problem = number;
            return null;
        }

        return new(options.BottleCounter.Trim().ToUpperInvariant(),
            TimeSpan.FromMilliseconds(Math.Clamp(options.BottleCounterPollMilliseconds, 1, 1000)),
            TimeSpan.FromMilliseconds(options.CameraAnswerMilliseconds),
            (options.BottleNumber ?? "").Trim().ToUpperInvariant());
    }

    /// <summary>
    /// Null for an empty bottle number register (off) or a D register other than the counter; otherwise why not. It is
    /// only used with a bottle counter.
    /// </summary>
    public static string? NumberProblem(string? counter, string? number)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            return null;
        }

        var device = number.Trim().ToUpperInvariant();
        if (MachineAddress.Parse(device) is not { Device: "D", Bit: null })
        {
            return "The bottle number register must be a D register, for example D201 (or empty to write only the Reject signal).";
        }

        if (string.IsNullOrWhiteSpace(counter))
        {
            return "The bottle number register needs a bottle counter: set the counter too, or clear the number register.";
        }

        return string.Equals(device, counter.Trim().ToUpperInvariant(), StringComparison.Ordinal)
            ? "The bottle number register must not be the bottle counter itself: Smart Track would overwrite the PLC's count."
            : null;
    }

    /// <summary>Null for an empty counter (off) or a D register such as D200; otherwise why not.</summary>
    public static string? CounterProblem(string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
        {
            return null;
        }

        return MachineAddress.Parse(device.Trim()) is { Device: "D", Bit: null }
            ? null
            : "The bottle counter must be a D register, for example D200 (or empty for no trigger).";
    }

    public static string? AnswerProblem(int milliseconds) =>
        milliseconds is >= MinAnswerMilliseconds and <= MaxAnswerMilliseconds
            ? null
            : $"The camera answer time must be {MinAnswerMilliseconds} to {MaxAnswerMilliseconds} ms.";
}

/// <summary>Where the bottle counter is read from: its own MX Component control on the machine link's logical station.</summary>
public interface IBottleCounterSource
{
    /// <summary>Why the counter cannot be read on this PC (for example MX Component is not installed), or null.</summary>
    string? Unavailable();

    /// <summary>A reader of its own, for one production session; disposed when the session ends.</summary>
    IMachineWordReader Open(MachineOptions options);
}

public sealed class MxBottleCounterSource : IBottleCounterSource
{
    public string? Unavailable() =>
        OperatingSystem.IsWindows() ? MxComponentMachineReader.Unavailable() : "MX Component needs Windows.";

    public IMachineWordReader Open(MachineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return OperatingSystem.IsWindows()
            ? new MxComponentMachineReader(options.LogicalStationNumber)
            : throw new PlatformNotSupportedException("MX Component needs Windows.");
    }
}

public enum CounterStepKind
{
    /// <summary>The first reading: where counting starts.</summary>
    Baseline,
    Unchanged,
    Bottles,

    /// <summary>The counter went back or jumped too far: counting starts again from this value.</summary>
    Reset,
}

public readonly record struct CounterStep(CounterStepKind Kind, int Bottles = 0);

/// <summary>The bottles a 16-bit PLC counter shows between two readings. Wraps from 65535 (-1) to 0.</summary>
public sealed class BottleCounter
{
    /// <summary>More bottles than this between two readings (a few ms apart) is not believable: the counter was reset.</summary>
    public const int MaxStep = 20;

    private int? _last;

    public CounterStep Observe(short value)
    {
        var current = (ushort)value;
        var last = _last;
        _last = current;
        if (last is null)
        {
            return new(CounterStepKind.Baseline);
        }

        var step = (current - last.Value) & 0xFFFF;
        return step switch
        {
            0 => new(CounterStepKind.Unchanged),
            <= MaxStep => new(CounterStepKind.Bottles, step),
            _ => new(CounterStepKind.Reset),
        };
    }
}

/// <summary>A bottle stopped under the camera (the counter went up by one) and a trigger is about to be sent.</summary>
/// <param name="Counter">The bottle counter's word when this bottle was counted: its number for the PLC.</param>
/// <param name="ReadMilliseconds">How long the counter read that saw this bottle took (for the timing record).</param>
public sealed record BottleArrivedEvent(long Seq, DateTimeOffset At, long Timestamp, short Counter = 0, double ReadMilliseconds = 0)
    : CameraAdapterEvent(At);

/// <summary>The trigger of a bottle was handed to the Camera connection (for the timing record only).</summary>
public sealed record BottleSentEvent(long Seq, long Timestamp, DateTimeOffset At) : CameraAdapterEvent(At);

/// <summary>
/// The bottle's answer is due: <see cref="Why"/> is <c>NONE</c> (no answer within the answer time) or <c>NOT_SENT</c>
/// (the trigger could not be sent). Ignored when the answer has come.
/// </summary>
public sealed record BottleAnswerDueEvent(long Seq, string Why, DateTimeOffset At) : CameraAdapterEvent(At)
{
    public const string NoAnswer = "NONE";
    public const string NotSent = "NOT_SENT";
}

/// <summary>Something about the bottle counter the operator must know: bottles missed, a reset, the counter not readable.</summary>
public sealed record BottleCounterEvent(string Message, bool Fault, DateTimeOffset At) : CameraAdapterEvent(At);

/// <summary>
/// Reads the bottle counter while production runs and announces each bottle. Writes its events to the Camera feed's
/// stream, where they are handled in order with the Camera's answers.
/// </summary>
public sealed class BottleTriggerLoop(
    IMachineWordReader reader,
    BottleTriggerSettings settings,
    Func<string, CancellationToken, ValueTask<bool>> send,
    ChannelWriter<CameraAdapterEvent> events,
    TimeProvider time,
    ILogger logger)
{
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMilliseconds(500);

    public async Task RunAsync(CancellationToken stop)
    {
        var counter = new BottleCounter();
        var seq = 0L;
        var failing = false;
        while (!stop.IsCancellationRequested)
        {
            short value;
            double readMs;
            try
            {
                var started = time.GetTimestamp();
                var words = await reader.ReadAsync([settings.CounterDevice], stop).ConfigureAwait(false);
                readMs = time.GetElapsedTime(started).TotalMilliseconds;
                value = words[settings.CounterDevice];
            }
            catch (MachineReadException exception)
            {
                if (!failing)
                {
                    failing = true;
                    logger.LogWarning("The bottle counter {Device} cannot be read: {Problem}", settings.CounterDevice, exception.Message);
                    Post(new BottleCounterEvent(
                        $"Bottle counter {settings.CounterDevice} cannot be read: {exception.Message} No picture is taken until it can.", true, Now()));
                }

                await Task.Delay(RetryAfterFailure, time, stop).ConfigureAwait(false);
                continue;
            }

            if (failing)
            {
                failing = false;
                logger.LogInformation("The bottle counter {Device} is read again.", settings.CounterDevice);
                Post(new BottleCounterEvent($"Bottle counter {settings.CounterDevice} is read again.", false, Now()));
            }

            var step = counter.Observe(value);
            switch (step.Kind)
            {
                case CounterStepKind.Bottles:
                    if (step.Bottles > 1)
                    {
                        Post(new BottleCounterEvent(
                            $"{step.Bottles - 1} bottle(s) passed without a picture (bottle counter {settings.CounterDevice} went up by {step.Bottles}). "
                            + "Check them by hand.", true, Now()));
                    }

                    await TriggerAsync(++seq, value, readMs, stop).ConfigureAwait(false);
                    break;
                case CounterStepKind.Reset:
                    Post(new BottleCounterEvent(
                        $"Bottle counter {settings.CounterDevice} went back or jumped (now {(ushort)value}): counting starts again from there. "
                        + "Bottles in between, if any, had no picture.", true, Now()));
                    break;
            }

            await Task.Delay(settings.Poll, time, stop).ConfigureAwait(false);
        }
    }

    private async Task TriggerAsync(long seq, short counter, double readMs, CancellationToken stop)
    {
        // Announced before it is sent, so the answer can never arrive before the bottle is known.
        Post(new BottleArrivedEvent(seq, Now(), time.GetTimestamp(), counter, readMs));
        bool sent;
        try
        {
            sent = await send(Line(seq), stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("The trigger for bottle {Seq} could not be sent ({ExceptionType}).", seq, exception.GetType().Name);
            sent = false;
        }

        if (!sent)
        {
            Post(new BottleAnswerDueEvent(seq, BottleAnswerDueEvent.NotSent, Now()));
            return;
        }

        Post(new BottleSentEvent(seq, time.GetTimestamp(), Now()));

        _ = AnswerDueLaterAsync(seq, stop);
    }

    private async Task AnswerDueLaterAsync(long seq, CancellationToken stop)
    {
        try
        {
            await Task.Delay(settings.AnswerTimeout, time, stop).ConfigureAwait(false);
            Post(new BottleAnswerDueEvent(seq, BottleAnswerDueEvent.NoAnswer, Now()));
        }
        catch (OperationCanceledException)
        {
            // Production stopped: the bottle's scan is not made.
        }
    }

    public static string Line(long seq) => $"TRIGGER;Seq={seq.ToString(CultureInfo.InvariantCulture)}";

    private void Post(CameraAdapterEvent item)
    {
        // The stream is unbounded; it refuses only once the feed has stopped.
        events.TryWrite(item);
    }

    private DateTimeOffset Now() => time.GetUtcNow();
}

/// <summary>Pairs the Camera's answers with the bottles that were triggered. Not thread-safe: the feed's one reading loop uses it.</summary>
public sealed class BottleAnswerBook
{
    public const string SeqField = "Seq";
    public const string AnswerField = "Answer";

    private readonly Dictionary<long, BottleArrivedEvent> _waiting = [];

    public int Waiting => _waiting.Count;

    public void Arrived(BottleArrivedEvent bottle) => _waiting[bottle.Seq] = bottle;

    /// <summary>The bottle this answer is for, removed from the waiting list; null when nobody waits for it.</summary>
    public BottleArrivedEvent? Answer(CameraFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var field = frame.Fields.FirstOrDefault(f => string.Equals(f.Name, SeqField, StringComparison.Ordinal));
        if (field is null || !long.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
        {
            return null;
        }

        return _waiting.Remove(seq, out var bottle) ? bottle : null;
    }

    /// <summary>The NO_READ for a bottle whose answer is due and has not come; null when it has come.</summary>
    public (BottleArrivedEvent Bottle, CameraLineResult NoRead)? Due(BottleAnswerDueEvent due)
    {
        ArgumentNullException.ThrowIfNull(due);
        if (!_waiting.Remove(due.Seq, out var bottle))
        {
            return null;
        }

        var line = $"OCR=;Score=0;Count=0;{SeqField}={due.Seq.ToString(CultureInfo.InvariantCulture)};{AnswerField}={due.Why}";
        return (bottle, CameraLineParser.ParseText(line));
    }

    public void Clear() => _waiting.Clear();
}
