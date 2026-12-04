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

    public bool UsesMxComponent => string.Equals(Source, MxComponent, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads 16-bit words from the PLC. Read only: no implementation writes anything.</summary>
public interface IMachineWordReader : IDisposable
{
    /// <summary>For the page: where the values come from.</summary>
    string Source { get; }

    bool IsSimulated { get; }

    /// <summary>Each device read as one 16-bit word. Throws <see cref="MachineReadException"/> when the PLC cannot be read.</summary>
    Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken);
}

/// <summary>The PLC could not be read; the message is fixed text for the operator.</summary>
public sealed class MachineReadException(string message) : Exception(message);

/// <summary>Reads the machine and decodes it for the page.</summary>
public sealed class MachineMonitor(IMachineWordReader reader) : IDisposable
{
    public string Source => reader.Source;

    public bool IsSimulated => reader.IsSimulated;

    public async Task<MachineStatus> ReadAsync(CancellationToken cancellationToken) =>
        FukaMc3.Decode(await reader.ReadAsync(FukaMc3.Words, cancellationToken).ConfigureAwait(false));

    public void Dispose() => reader.Dispose();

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
        var lowLabel = tick % 40 is >= 30;
        Put("D100", 0);
        Put("D101", 0);
        if (lowLabel)
        {
            Put("D100", 1 << 9); // alarm 10, Top Label Low
        }
        Put("D12", 31 + (int)(tick % 3));
        PutDouble("D130", "D131", products);
        PutDouble("D132", "D133", products + 3);
        PutDouble("D140", "D141", 48_200 + products);
        PutDouble("D142", "D143", 48_260 + products);
        PutDouble("D150", "D151", 1_204_500 + products);
        PutDouble("D152", "D153", 1_205_100 + products);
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
        foreach (var device in devices)
        {
            words.TryAdd(device, 0);
        }

        return Task.FromResult<IReadOnlyDictionary<string, short>>(words);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Reads the PLC through MX Component (ActUtlType, the logical station set up in its Communication Setup Utility):
/// one <c>ReadDeviceBlock(device, 1)</c> per word, on its own STA thread, its own control (never the Reject
/// driver's). Opens on the first read and again after a failure. Never calls a write method.
/// **Not yet tried against the machine.**
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MxComponentMachineReader(int logicalStationNumber) : IMachineWordReader
{
    private readonly StaComWorker _sta = new("MachineReader");
    private StaComObject? _control;

    public string Source => $"MX Component, logical station {logicalStationNumber}";

    public bool IsSimulated => false;

    public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken) =>
        _sta.InvokeAsync<IReadOnlyDictionary<string, short>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var control = Open();
            var words = new Dictionary<string, short>(StringComparer.Ordinal);
            foreach (var device in devices)
            {
                var arguments = new object?[] { device, 1, 0 };
                var code = control.CallWithReference("ReadDeviceBlock", arguments, 2) is int result ? result : -1;
                if (code != 0)
                {
                    Drop();
                    throw new MachineReadException($"The PLC did not answer the read of {device} (MX Component code 0x{code:X8}).");
                }
                words[device] = unchecked((short)(Convert.ToInt32(arguments[2], System.Globalization.CultureInfo.InvariantCulture) & 0xFFFF));
            }

            return words;
        });

    private StaComObject Open()
    {
        if (_control is { } open)
        {
            return open;
        }

        var status = MxComponentComProbe.Probe(new WindowsComRegistrationSource());
        if (!status.Registered || status.ProgId is null)
        {
            throw new MachineReadException(status.Reason);
        }

        StaComObject control;
        try
        {
            control = StaComObject.Create(_sta, status.ProgId);
            control.Set("ActLogicalStationNumber", logicalStationNumber);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidCastException or MissingMethodException)
        {
            throw new MachineReadException("MX Component could not be started for the Machine page.");
        }

        var code = control.Call("Open") is int result ? result : -1;
        if (code != 0)
        {
            control.Dispose();
            throw new MachineReadException($"Could not connect to the PLC (MX Component code 0x{code:X8}). Check the network cable and the logical station.");
        }

        return _control = control;
    }

    private void Drop()
    {
        if (_control is { } control)
        {
            _control = null;
            try
            {
                control.Call("Close");
            }
            catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException)
            {
            }
            control.Dispose();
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
