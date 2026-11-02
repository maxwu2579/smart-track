using System.Runtime.InteropServices;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>How the simulated PLC program treats the Reject bit after Windows sets it.</summary>
public enum SimulatedPlcReset
{
    /// <summary>The PLC never resets the bit: it stays ON (a broken or missing PLC reset).</summary>
    Never,

    /// <summary>The PLC resets the bit a set time after it went ON (its own consumption logic).</summary>
    AfterDelay,
}

/// <summary>
/// The PLC side of one Reject bit, for tests and offline simulation only. It records every value
/// written (so a 0 or a pulse would be visible), and models what the PLC program could see: a
/// write of 1 while the bit is OFF is a rising edge (a request the PLC can consume); a write of 1
/// while it is still ON is no new edge (that request may be lost). One write is therefore never
/// counted as one physical rejection. Not registered by default; never a real device.
/// </summary>
public sealed class SimulatedPlcRelay(string device, SimulatedPlcReset reset, TimeSpan resetDelay, TimeProvider? time = null)
{
    private readonly object _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<(string Device, int Value)> _writes = [];
    private DateTimeOffset? _onSince;
    private int _risingEdges;
    private int _writesWhileOn;
    private int _resets;

    public string Device { get; } = device;

    /// <summary>Every SetDevice the PLC received, in order, with its value.</summary>
    public IReadOnlyList<(string Device, int Value)> Writes { get { lock (_gate) { return [.. _writes]; } } }

    public bool IsOn { get { lock (_gate) { Advance(); return _onSince is not null; } } }

    /// <summary>OFF→ON transitions caused by writes: the requests the PLC program could consume.</summary>
    public int RisingEdges { get { lock (_gate) { Advance(); return _risingEdges; } } }

    /// <summary>Writes of 1 that found the bit still ON: no new edge, the request may be missed.</summary>
    public int WritesWhileOn { get { lock (_gate) { Advance(); return _writesWhileOn; } } }

    public int ResetsByPlc { get { lock (_gate) { Advance(); return _resets; } } }

    internal void Write(string target, int value)
    {
        lock (_gate)
        {
            Advance();
            _writes.Add((target, value));
            if (!string.Equals(target, Device, StringComparison.Ordinal))
            {
                return;
            }

            if (value == 0)
            {
                // Recorded above; a Smart Track write of 0 is a defect the tests look for.
                _onSince = null;
                return;
            }

            if (_onSince is null)
            {
                _onSince = _time.GetUtcNow();
                _risingEdges++;
            }
            else
            {
                _writesWhileOn++;
            }
        }
    }

    /// <summary>The PLC program resetting the bit by itself (for <see cref="SimulatedPlcReset.Never"/> tests: an engineer's reset).</summary>
    public void ResetByPlc()
    {
        lock (_gate)
        {
            if (_onSince is not null)
            {
                _onSince = null;
                _resets++;
            }
        }
    }

    private void Advance()
    {
        if (reset == SimulatedPlcReset.AfterDelay && _onSince is { } since && _time.GetUtcNow() - since >= resetDelay)
        {
            _onSince = null;
            _resets++;
        }
    }
}

/// <summary>How a simulated SetDevice behaves.</summary>
public enum SimulatedWrite
{
    /// <summary>Applied to the bit; returns 0.</summary>
    Normal,

    /// <summary>Not applied; returns a non-zero code (an error answer).</summary>
    ErrorCode,

    /// <summary>Applied to the bit, then the answer is lost (a COM exception).</summary>
    AppliedReplyLost,

    /// <summary>Applied to the bit, then no answer until released; then returns 0 (a late answer).</summary>
    AppliedLateAnswer,
}

/// <summary>
/// A simulated ActUtlType session over a <see cref="SimulatedPlcRelay"/>: Open, SetDevice and Close
/// with injectable faults and hangs. Records every call. Never touches a device.
/// </summary>
public sealed class SimulatedMxComponentSession(SimulatedPlcRelay relay) : IMxComponentSession
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];

    public int OpenResult { get; set; }

    public bool OpenThrows { get; set; }

    public SimulatedWrite Write { get; set; } = SimulatedWrite.Normal;

    public int ErrorCode { get; set; } = 0x01800001;

    /// <summary>Holds a <see cref="SimulatedWrite.AppliedLateAnswer"/> write until set.</summary>
    public ManualResetEventSlim Release { get; } = new(false);

    public IReadOnlyList<string> Calls { get { lock (_gate) { return [.. _calls]; } } }

    public bool Disposed { get; private set; }

    public int Open()
    {
        Record("Open");
        if (OpenThrows)
        {
            throw new COMException("simulated: the logical station could not be reached");
        }

        return OpenResult;
    }

    public int SetDevice(string device, int value)
    {
        Record($"SetDevice {device}={value}");
        switch (Write)
        {
            case SimulatedWrite.ErrorCode:
                return ErrorCode;
            case SimulatedWrite.AppliedReplyLost:
                relay.Write(device, value);
                throw new COMException("simulated: the answer to the write was lost");
            case SimulatedWrite.AppliedLateAnswer:
                relay.Write(device, value);
                Release.Wait(TimeSpan.FromSeconds(60));
                return 0;
            default:
                relay.Write(device, value);
                return 0;
        }
    }

    public int Close()
    {
        Record("Close");
        return 0;
    }

    public void Dispose()
    {
        Record("Dispose");
        Disposed = true;
    }

    private void Record(string call)
    {
        lock (_gate)
        {
            _calls.Add(call);
        }
    }
}

/// <summary>Creates simulated sessions over one relay; <paramref name="configure"/> sets each new session's faults.</summary>
public sealed class SimulatedMxComponentFactory(SimulatedPlcRelay relay, Action<SimulatedMxComponentSession, int>? configure = null)
    : IMxComponentSessionFactory
{
    private readonly object _gate = new();
    private readonly List<SimulatedMxComponentSession> _sessions = [];

    public SimulatedPlcRelay Relay { get; } = relay;

    public IReadOnlyList<SimulatedMxComponentSession> Sessions { get { lock (_gate) { return [.. _sessions]; } } }

    public bool IsAvailable(out string unavailableReason)
    {
        unavailableReason = "";
        return true;
    }

    public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
    {
        unavailableReason = "";
        var session = new SimulatedMxComponentSession(Relay);
        int index;
        lock (_gate)
        {
            index = _sessions.Count;
            _sessions.Add(session);
        }

        configure?.Invoke(session, index);
        return session;
    }
}
