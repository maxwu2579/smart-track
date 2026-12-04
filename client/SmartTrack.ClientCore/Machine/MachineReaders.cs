using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.ClientCore.Machine;

/// <summary>Where the Machine page reads from (configuration section "Machine").</summary>
public sealed class MachineOptions
{
    public const string SectionName = "Machine";
    public const string Simulated = "Simulated";
    public const string MxComponent = "MxComponent";

    /// <summary>"Simulated" (default: invented values, nothing is connected) or "MxComponent".</summary>
    public string Source { get; set; } = Simulated;

    /// <summary>The MX Component logical station of the machine's PLC (Communication Setup Utility).</summary>
    public int LogicalStationNumber { get; set; }

    public int RefreshMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Whether the Machine page may operate the machine (alarm and buzzer reset, LABEL/REJECT/BTJD, NG function,
    /// dispense, counter resets). Off by default: the page only reads. Set in Settings › Machine link.
    /// </summary>
    public bool ControlEnabled { get; set; }

    public bool UsesMxComponent => string.Equals(Source, MxComponent, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Reads and writes 16-bit words of the PLC. Writes are made only by <see cref="MachineMonitor.SendAsync"/>, which
/// checks <see cref="MachineOptions.ControlEnabled"/> first.
/// </summary>
public interface IMachineWordReader : IDisposable
{
    /// <summary>For the page: where the values come from.</summary>
    string Source { get; }

    bool IsSimulated { get; }

    /// <summary>Each device read as one 16-bit word. Throws <see cref="MachineReadException"/> when the PLC cannot be read.</summary>
    Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the values in one call: a bit device (M) takes 0 or 1, a word device (D) the 16-bit value. Throws
    /// <see cref="MachineReadException"/> when the PLC does not confirm the write.
    /// </summary>
    Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken);
}

/// <summary>The PLC could not be read; the message is fixed text for the operator.</summary>
public sealed class MachineReadException(string message) : Exception(message);

/// <summary>
/// Reads the machine and decodes it for the page. The source can be changed while the program runs (Settings,
/// Machine connection): the next read uses the new one; the old reader is closed in the background, after a read
/// it may still be doing.
/// </summary>
public sealed class MachineMonitor(IMachineWordReader reader, TimeProvider? time = null, MachineOptions? options = null) : IDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private IMachineWordReader _reader = reader;

    /// <summary>The source in use (for Settings).</summary>
    public MachineOptions Options { get; private set; } = options ?? new MachineOptions();

    /// <summary>Raised on the thread that changed the source.</summary>
    public event EventHandler? SourceChanged;

    public string Source => _reader.Source;

    public bool IsSimulated => _reader.IsSimulated;

    public async Task<MachineStatus> ReadAsync(CancellationToken cancellationToken) =>
        FukaMc3.Decode(await _reader.ReadAsync(FukaMc3.Words, cancellationToken).ConfigureAwait(false));

    public void Use(MachineOptions options)
    {
        Options = options;
        var old = Interlocked.Exchange(ref _reader, CreateReader(options, _time));
        _ = Task.Run(old.Dispose);
        SourceChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Connects with <paramref name="options"/> once (its own reader, closed afterwards), reads the recipe number and
    /// the run state, and says what happened in one sentence for the operator. Reads only.
    /// </summary>
    public async Task<(bool Ok, string Message)> TestAsync(MachineOptions options, CancellationToken cancellationToken)
    {
        using var reader = CreateReader(options, _time);
        try
        {
            var words = await reader.ReadAsync(["D250", "M0"], cancellationToken).ConfigureAwait(false);
            var running = (unchecked((ushort)words["M0"]) & (1 << 12)) != 0;
            var prefix = reader.IsSimulated ? "Simulated data works" : "Connected to the PLC";
            return (true, $"{prefix}: recipe no. {unchecked((ushort)words["D250"])}, machine {(running ? "running" : "stopped")}. "
                          + "Check that the HMI shows the same recipe number.");
        }
        catch (MachineReadException exception)
        {
            return (false, exception.Message);
        }
    }

    /// <summary>
    /// Carries out one operation (<see cref="FukaMc3"/> builds them) and says what happened in one sentence for the
    /// operator. Refused unless <see cref="MachineOptions.ControlEnabled"/>. One operation at a time. A press is
    /// written as 1, held <see cref="PressMilliseconds"/> (the HMI's momentary button), then 0; the 0 is written even
    /// when the 1 failed or the page closed. Afterwards the PLC is read again to check the result where one is expected.
    /// </summary>
    public async Task<MachineCommandResult> SendAsync(MachineCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Options.ControlEnabled)
        {
            return new(command, false, "Operating the machine is off. Turn it on in Settings › Machine link.");
        }

        if (!await _commandGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new(command, false, "Another operation is still being sent. Try again in a moment.");
        }

        var reader = _reader;
        try
        {
            if (command.PressDevice is { } press)
            {
                try
                {
                    await reader.WriteAsync([(press, 1)], cancellationToken).ConfigureAwait(false);
                    await Task.Delay(PressTime, _time, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await reader.WriteAsync([(press, 0)], CancellationToken.None).ConfigureAwait(false);
                }
            }
            else
            {
                await reader.WriteAsync(command.Writes, cancellationToken).ConfigureAwait(false);
            }

            if (command.Expect is { } expect)
            {
                await Task.Delay(CheckDelay, _time, cancellationToken).ConfigureAwait(false);
                var status = FukaMc3.Decode(await reader.ReadAsync(FukaMc3.Words, cancellationToken).ConfigureAwait(false));
                if (!expect(status))
                {
                    return new(command, false, $"{command.Text} — sent, but the PLC does not show the change. Its program may have refused it "
                        + "(for example a FORCED ON is cleared at power-up, or the NG function turns REJECT off). Check the HMI.");
                }
            }

            return new(command, true, $"{command.Text} — done.");
        }
        catch (MachineReadException exception)
        {
            return new(command, false, $"{command.Text} — not done. {exception.Message}");
        }
        catch (OperationCanceledException)
        {
            return new(command, false, $"{command.Text} — cancelled.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>How long a press is held: several PLC scans, like a finger on the HMI button.</summary>
    public const int PressMilliseconds = 300;

    private static readonly TimeSpan PressTime = TimeSpan.FromMilliseconds(PressMilliseconds);
    private static readonly TimeSpan CheckDelay = TimeSpan.FromMilliseconds(150);
    private readonly SemaphoreSlim _commandGate = new(1, 1);

    public void Dispose() => _reader.Dispose();

    public static IMachineWordReader CreateReader(MachineOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.UsesMxComponent && OperatingSystem.IsWindows())
        {
            return new MxComponentMachineReader(options.LogicalStationNumber);
        }

        return new SimulatedMachineReader(time);
    }
}

/// <summary>
/// Invented values that change like a running labeller (counters rising, sensors blinking, now and then a
/// "Top Label Low" alarm), so the page can be seen without a machine. Never connects to anything.
/// </summary>
public sealed class SimulatedMachineReader(TimeProvider time) : IMachineWordReader
{
    private readonly DateTimeOffset _start = time.GetUtcNow();
    private readonly object _gate = new();
    // Switch bits as written (LABEL, REJECT, BTJD on; FORCED ON and the NG stop off), and the counter values a reset
    // subtracts from.
    private readonly Dictionary<string, bool> _bits = new(StringComparer.Ordinal) { ["M400"] = true, ["M404"] = true, ["M430"] = true };
    private readonly Dictionary<string, int> _zero = new(StringComparer.Ordinal);
    private bool _alarmsCleared;

    public string Source => "Simulated data (not connected to the machine)";

    public bool IsSimulated => true;

    public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken)
    {
        var seconds = (time.GetUtcNow() - _start).TotalSeconds;
        var tick = (long)seconds;
        var words = new Dictionary<string, short>(StringComparer.Ordinal);
        void Put(string device, int value) => words[device] = unchecked((short)value);
        void PutDouble(string low, string high, int value)
        {
            Put(low, value & 0xFFFF);
            Put(high, (value >> 16) & 0xFFFF);
        }

        var products = 1250 + (int)(seconds * 32 / 60);
        var lowLabel = tick % 40 is >= 30 && !_alarmsCleared;
        if (tick % 40 < 30)
        {
            _alarmsCleared = false;
        }
        Put("D100", 0);
        Put("D101", 0);
        if (lowLabel)
        {
            Put("D100", 1 << 9); // alarm 10, Top Label Low
        }
        Put("D12", 31 + (int)(tick % 3));
        int Counter(string low, int value)
        {
            lock (_gate)
            {
                return value - _zero.GetValueOrDefault(low);
            }
        }
        PutDouble("D130", "D131", Counter("D130", products));
        PutDouble("D132", "D133", Counter("D132", products + 3));
        PutDouble("D140", "D141", Counter("D140", 48_200 + products));
        PutDouble("D142", "D143", Counter("D142", 48_260 + products));
        PutDouble("D150", "D151", Counter("D150", 1_204_500 + products));
        PutDouble("D152", "D153", Counter("D152", 1_205_100 + products));
        PutDouble("D236", "D237", BitConverter.SingleToInt32Bits((float)Math.Round(250.0 + Math.Sin(seconds) * 1.5, 1)));
        Put("D250", 3);
        PutDouble("D20", "D21", (int)(42.50 / FukaMc3.PulsesToMm));
        PutDouble("D30", "D31", (int)(118.20 / FukaMc3.PulsesToMm));
        PutDouble("D50", "D51", (int)(86.00 / FukaMc3.PulsesToMm));
        Put("D45", 0);
        Put("D46", 0);
        Put("D47", 0);
        Put("M0", (1 << 11) | (1 << 12));   // machine OK, running
        Put("M112", 0);
        var product = tick % 2 == 0;
        // X4 product sensor, X5 camera sensor, X7 label gap blinking; X12 stop and X13 E-stop are normally closed (on).
        Put("X0", (product ? (1 << 4) | (1 << 5) : 0) | (tick % 3 == 0 ? 1 << 7 : 0) | (1 << 10) | (1 << 11));
        Put("X20", product ? 1 : 0);
        // Y0 dispense pulse, Y11 green light, Y14 inverter run, Y16 camera signal.
        Put("Y0", (product ? 1 : 0) | (1 << 9) | (1 << 12) | (product ? 1 << 14 : 0) | (lowLabel ? 1 << 11 : 0));
        lock (_gate)
        {
            int Bits(int first) => Enumerable.Range(0, 16).Sum(bit => _bits.GetValueOrDefault($"M{first + bit}") ? 1 << bit : 0);
            Put("M400", Bits(400));
            Put("M416", Bits(416));
        }
        foreach (var device in devices)
        {
            words.TryAdd(device, 0);
        }

        return Task.FromResult<IReadOnlyDictionary<string, short>>(words);
    }

    /// <summary>Applies a write to the invented values: switches stay as written, a counter reset starts it at 0.</summary>
    public async Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken)
    {
        var current = await ReadAsync(FukaMc3.Words, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var (device, value) in values)
            {
                if (device == "M300" && value == 1)
                {
                    _alarmsCleared = true;
                }
                else if (device.StartsWith('M'))
                {
                    _bits[device] = value != 0;
                }
                else if (FukaMc3.CounterLowWords.Contains(device) && value == 0)
                {
                    var high = "D" + (int.Parse(device[1..], System.Globalization.CultureInfo.InvariantCulture) + 1);
                    _zero[device] = _zero.GetValueOrDefault(device)
                        + (unchecked((ushort)current[device]) | (unchecked((ushort)current[high]) << 16));
                }
            }
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// MX Component 5's 64-bit control (ActUtlType64.exe, ProgID ActUtlType64.ActUtlWrap): an out-of-process server
/// without IDispatch, so it is called through this interface, taken from its type library (checked on MX Component
/// 5.002C, 2026-12-04). Every method returns an HRESULT and gives the MX Component return code (0 = success).
/// The slot after ReadDeviceBlock2 (a block write) is never called; writes use WriteDeviceRandom2.
/// </summary>
[ComImport, Guid("174dd3f4-961e-4833-a4d2-6bffe5ddfc6c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActUtlType64
{
    [PreserveSig] int GetActLogicalStationNumber(out int value);
    [PreserveSig] int SetActLogicalStationNumber(int value);
    [PreserveSig] int GetActPassword([MarshalAs(UnmanagedType.BStr)] out string value);
    [PreserveSig] int SetActPassword([MarshalAs(UnmanagedType.BStr)] string value);
    [PreserveSig] int Open(out int returnCode);
    [PreserveSig] int Close(out int returnCode);
    [PreserveSig] int ReadDeviceBlock2([MarshalAs(UnmanagedType.BStr)] string device, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    [PreserveSig] int NotUsedWriteDeviceBlock2();
    [PreserveSig] int ReadDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    [PreserveSig] int WriteDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
}

/// <summary>
/// MX Component's 32-bit control (ActUtlType.dll, ProgID ActUtlType.ActUtlType, in-process): the one the installed
/// client uses, since the package is 32-bit. Its dual interface IActUtlType, in vtable order from its type library
/// (checked on MX Component 5.002C, 2026-12-04). The members between Close and ReadDeviceBlock2, and the block write after
/// it, are placeholders that keep the order and are never called.
/// </summary>
[ComImport, Guid("f4a6601a-130d-4fee-b4cd-7facae1011c6"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IActUtlType32
{
    [PreserveSig] int GetActLogicalStationNumber(out int value);
    [PreserveSig] int SetActLogicalStationNumber(int value);
    [PreserveSig] int Open(out int returnCode);
    [PreserveSig] int Close(out int returnCode);
    void NotUsedGetCpuType();
    void NotUsedSetCpuStatus();
    void NotUsedReadDeviceBlock();
    void NotUsedWriteDeviceBlock();
    void NotUsedReadDeviceRandom();
    void NotUsedWriteDeviceRandom();
    void NotUsedReadBuffer();
    void NotUsedWriteBuffer();
    void NotUsedGetClockData();
    void NotUsedSetClockData();
    void NotUsedSetDevice();
    void NotUsedGetDevice();
    void NotUsedCheckDeviceString();
    void NotUsedEntryDeviceStatus();
    void NotUsedFreeDeviceStatus();
    void NotUsedGetActPassword();
    void NotUsedSetActPassword();
    [PreserveSig] int ReadDeviceBlock2([MarshalAs(UnmanagedType.BStr)] string device, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    void NotUsedWriteDeviceBlock2();
    [PreserveSig] int ReadDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
    [PreserveSig] int WriteDeviceRandom2([MarshalAs(UnmanagedType.BStr)] string devices, int size,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] data, out int returnCode);
}

/// <summary>The reading calls of either control; each returns the HRESULT and gives the MX Component code.</summary>
internal sealed class MxReadControl
{
    public delegate int Station(int number);
    public delegate int Call(out int code);
    public delegate int Read(string devices, int size, short[] data, out int code);
    public delegate int Write(string devices, int size, short[] data, out int code);

    public required Station SetStation { get; init; }
    public required Call Open { get; init; }
    public required Call Close { get; init; }
    public required Read ReadRandom { get; init; }
    public required Read ReadBlock { get; init; }
    public required Write WriteRandom { get; init; }

    public static MxReadControl From(object instance) => instance switch
    {
        IActUtlType64 x64 => new()
        {
            SetStation = x64.SetActLogicalStationNumber, Open = x64.Open, Close = x64.Close,
            ReadRandom = x64.ReadDeviceRandom2, ReadBlock = x64.ReadDeviceBlock2, WriteRandom = x64.WriteDeviceRandom2,
        },
        IActUtlType32 x86 => new()
        {
            SetStation = x86.SetActLogicalStationNumber, Open = x86.Open, Close = x86.Close,
            ReadRandom = x86.ReadDeviceRandom2, ReadBlock = x86.ReadDeviceBlock2, WriteRandom = x86.WriteDeviceRandom2,
        },
        _ => throw new InvalidCastException("Not an MX Component ActUtlType control."),
    };
}

/// <summary>
/// Reads the PLC through MX Component, the logical station set up in its Communication Setup Utility: D registers in
/// one ReadDeviceRandom2 call, bit devices (M, X, Y) as 16-bit blocks with ReadDeviceBlock2. Uses the 32-bit control
/// in a 32-bit process (the installed client) and the 64-bit one in a 64-bit process. Its own control on its own STA
/// thread, never the Reject driver's. Opens on the first read and again after a failure. Writes only what
/// MachineMonitor.SendAsync asks for.
/// Tried on 2026-12-04 against a bench FX5U-32M (both bitnesses); not yet against the labeller itself.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MxComponentMachineReader(int logicalStationNumber) : IMachineWordReader
{
    public const string ProgId64 = "ActUtlType64.ActUtlWrap";
    public const string ProgId32 = "ActUtlType.ActUtlType";

    private static string ProgId => Environment.Is64BitProcess ? ProgId64 : ProgId32;

    private readonly StaComWorker _sta = new("MachineReader");
    private object? _instance;
    private MxReadControl? _control;

    public string Source => $"MX Component, logical station {logicalStationNumber}";

    public bool IsSimulated => false;

    /// <summary>Why MX Component cannot be used by this program (its bitness decides which control), or null when it can.</summary>
    public static string? Unavailable() =>
        Type.GetTypeFromProgID(ProgId, throwOnError: false) is null
            ? $"MX Component ({(Environment.Is64BitProcess ? "64" : "32")}-bit control {ProgId}) is not installed on this PC."
            : null;

    public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken) =>
        _sta.InvokeAsync<IReadOnlyDictionary<string, short>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var control = Open();
            var words = new Dictionary<string, short>(StringComparer.Ordinal);
            var registers = devices.Where(device => device.StartsWith('D')).ToList();
            if (registers.Count > 0)
            {
                var data = new short[registers.Count];
                Check(control.ReadRandom(string.Join('\n', registers), registers.Count, data, out var code), code, registers[0]);
                for (var i = 0; i < registers.Count; i++)
                {
                    words[registers[i]] = data[i];
                }
            }

            foreach (var device in devices.Where(device => !device.StartsWith('D')))
            {
                var data = new short[1];
                Check(control.ReadBlock(device, 1, data, out var code), code, device);
                words[device] = data[0];
            }

            return words;
        });

    public Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken) =>
        _sta.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (values.Count == 0)
            {
                return 0;
            }

            var control = Open();
            var data = values.Select(value => value.Value).ToArray();
            Check(control.WriteRandom(string.Join('\n', values.Select(value => value.Device)), values.Count, data, out var code), code,
                values[0].Device, writing: true);
            return 0;
        });

    private void Check(int hresult, int code, string device, bool writing = false)
    {
        if (hresult != 0 || code != 0)
        {
            Drop();
            throw new MachineReadException(hresult != 0
                ? $"MX Component failed while {(writing ? "writing" : "reading")} {device} (HRESULT 0x{hresult:X8})."
                : $"The PLC did not answer the {(writing ? "write" : "read")} of {device} (MX Component code 0x{code:X8}).");
        }
    }

    private MxReadControl Open()
    {
        if (_control is { } open)
        {
            return open;
        }

        if (Unavailable() is { } reason)
        {
            throw new MachineReadException(reason);
        }

        object instance;
        try
        {
            instance = Activator.CreateInstance(Type.GetTypeFromProgID(ProgId, throwOnError: true)!)!;
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or TypeLoadException or UnauthorizedAccessException)
        {
            throw new MachineReadException("MX Component could not be started for the Machine page.");
        }

        MxReadControl control;
        try
        {
            control = MxReadControl.From(instance);
        }
        catch (InvalidCastException)
        {
            Marshal.FinalReleaseComObject(instance);
            throw new MachineReadException("This MX Component version is not supported by the Machine page.");
        }

        var hresult = control.SetStation(logicalStationNumber);
        var code = 0;
        var opened = hresult == 0 ? control.Open(out code) : hresult;
        if (opened != 0 || code != 0)
        {
            Marshal.FinalReleaseComObject(instance);
            throw new MachineReadException(code == unchecked((int)0xF0000002)
                ? $"Logical station {logicalStationNumber} is not set up in MX Component's Communication Setup Utility."
                : $"Could not connect to the PLC (MX Component code 0x{code:X8}, HRESULT 0x{opened:X8}). Check the network cable and the logical station.");
        }

        _instance = instance;
        return _control = control;
    }

    private void Drop()
    {
        if (_control is { } control && _instance is { } instance)
        {
            _control = null;
            _instance = null;
            try
            {
                control.Close(out _);
            }
            catch (COMException)
            {
            }
            Marshal.FinalReleaseComObject(instance);
        }
    }

    public void Dispose()
    {
        try
        {
            _sta.Invoke(() =>
            {
                Drop();
                return 0;
            });
        }
        finally
        {
            _sta.Dispose();
        }
    }
}
