namespace SmartTrack.ClientCore.Dispatch;

/// <summary>What a driver says about one call.</summary>
public enum DriverResult
{
    /// <summary>The adapter acknowledged the call. Not proof of a write or of a physical rejection.</summary>
    Acknowledged,

    /// <summary>The adapter reported a failure and it is known that nothing was sent.</summary>
    Failed,

    /// <summary>It is not known whether anything was sent.</summary>
    Uncertain,
}

/// <summary>
/// The one operation the dispatcher needs from a reject device. Only
/// <see cref="RejectDispatcher"/> calls it, and at most once per attempt.
/// </summary>
public interface IRejectDriver
{
    Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken);

    /// <summary>How results of this driver are labelled for the operator (for example "FakePLC").</summary>
    string DisplayName => "Reject driver";
}

public enum FakePlcBehaviour
{
    Success,
    Failure,

    /// <summary>The call does not complete normally: its outcome is unknown.</summary>
    Timeout,
}

public sealed record FakePlcCall(Guid SourceEventId, Guid AttemptId, FakePlcBehaviour Behaviour);

/// <summary>
/// A synthetic reject device, held in memory. It opens no connection, loads no
/// vendor component and writes to no PLC. Its outcomes and its delay are test
/// settings, not measurements or timing rules of any real device.
/// </summary>
public sealed class FakePlc : IRejectDriver
{
    private readonly object _gate = new();
    private readonly List<FakePlcCall> _calls = [];
    private FakePlcBehaviour _behaviour = FakePlcBehaviour.Success;
    private TimeSpan _delay = TimeSpan.Zero;

    public string DisplayName => "FakePLC";

    /// <summary>The outcome of the calls made from now on.</summary>
    public FakePlcBehaviour Behaviour
    {
        get { lock (_gate) { return _behaviour; } }
        set { lock (_gate) { _behaviour = value; } }
    }

    /// <summary>Simulated duration of a call.</summary>
    public TimeSpan Delay
    {
        get { lock (_gate) { return _delay; } }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            lock (_gate) { _delay = value; }
        }
    }

    public int InvocationCount
    {
        get { lock (_gate) { return _calls.Count; } }
    }

    public IReadOnlyList<FakePlcCall> Calls
    {
        get { lock (_gate) { return _calls.ToArray(); } }
    }

    public async Task<DriverResult> SendRejectAsync(
        Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken)
    {
        FakePlcBehaviour behaviour;
        TimeSpan delay;
        lock (_gate)
        {
            behaviour = _behaviour;
            delay = _delay;
            // Counted on entry: a call that later times out or is cancelled was still made.
            _calls.Add(new(sourceEventId, attemptId, behaviour));
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken);
        }

        return behaviour switch
        {
            FakePlcBehaviour.Success => DriverResult.Acknowledged,
            FakePlcBehaviour.Failure => DriverResult.Failed,
            _ => throw new TimeoutException("FakePLC: synthetic timeout."),
        };
    }
}
