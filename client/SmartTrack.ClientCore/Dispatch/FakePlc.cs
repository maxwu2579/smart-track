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
/// The result of one preparation call, not a live PLC health measurement.
/// </summary>
public sealed record PlcPreparationResult(bool? Opened, int? LogicalStation, int? OpenCode, string Reason)
{
    public string Summary => LogicalStation is { } station
        ? $"PLC station {station} · {(Opened == true ? "opened" : "not opened")} · Open {(OpenCode is { } code ? $"0x{unchecked((uint)code):X8}" : "no code")} · {Reason}"
        : Reason;
}

/// <summary>The dispatcher writes at most once per attempt; preparation itself never writes.</summary>
public interface IRejectDriver
{
    Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken);

    /// <summary>
    /// As above, never after <paramref name="deadline"/> (set when <see cref="RejectTimeWindow"/> applies). A driver
    /// without a window ignores it.
    /// </summary>
    Task<DriverResult> SendRejectAsync(Guid sourceEventId, Guid attemptId, RejectDeadline? deadline, CancellationToken cancellationToken) =>
        SendRejectAsync(sourceEventId, attemptId, cancellationToken);

    /// <summary>
    /// As above, for one bottle (trigger mode): a driver that can, writes the bottle's number first, and writes no
    /// Reject when that number could not be written. A driver without a PLC ignores <paramref name="bottle"/>.
    /// </summary>
    Task<DriverResult> SendRejectAsync(
        Guid sourceEventId, Guid attemptId, RejectDeadline? deadline, RejectBottle? bottle, CancellationToken cancellationToken) =>
        SendRejectAsync(sourceEventId, attemptId, deadline, cancellationToken);

    /// <summary>How results of this driver are labelled for the operator (for example "FakePLC").</summary>
    string DisplayName => "Reject driver";

    /// <summary>
    /// The longest time from a scan's capture to its Reject that may still be written, or null for none
    /// (the FakePLC). Applied by <see cref="RejectDispatcher"/>.
    /// </summary>
    TimeSpan? RejectTimeWindow => null;

    /// <summary>Prepares the device when production starts (for example opens a connection). Never writes.</summary>
    Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task<PlcPreparationResult> PrepareWithResultAsync(CancellationToken cancellationToken)
    {
        await PrepareAsync(cancellationToken).ConfigureAwait(false);
        return new(null, null, null, "Simulation (FakePLC): no real PLC connection.");
    }
}

public enum FakePlcBehaviour
{
    Success,
    Failure,

    /// <summary>The call does not complete normally: its outcome is unknown.</summary>
    Timeout,
}

public sealed record FakePlcCall(Guid SourceEventId, Guid AttemptId, FakePlcBehaviour Behaviour, RejectBottle? Bottle = null);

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

    public Task<DriverResult> SendRejectAsync(
        Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken) =>
        SendRejectAsync(sourceEventId, attemptId, null, null, cancellationToken);

    /// <summary>Records the bottle with the call; writes nothing anywhere.</summary>
    public async Task<DriverResult> SendRejectAsync(
        Guid sourceEventId, Guid attemptId, RejectDeadline? deadline, RejectBottle? bottle, CancellationToken cancellationToken)
    {
        FakePlcBehaviour behaviour;
        TimeSpan delay;
        lock (_gate)
        {
            behaviour = _behaviour;
            delay = _delay;
            // Counted on entry: a call that later times out or is cancelled was still made.
            _calls.Add(new(sourceEventId, attemptId, behaviour, bottle));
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
