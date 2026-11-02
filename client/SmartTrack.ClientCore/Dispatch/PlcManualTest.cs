using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>What one manual PLC test write did.</summary>
public enum PlcTestWriteOutcome
{
    /// <summary>A condition was not met: no COM object was created, nothing was connected or written.</summary>
    Blocked,

    /// <summary>SetDevice was not called: the session could not be created or the station not opened (or that did not answer).</summary>
    NotCalled,

    /// <summary>The write was still queued when the wait ended or was cancelled: it was withdrawn and never runs.</summary>
    Abandoned,

    /// <summary>MX Component returned 0 for the write. Not a confirmed machine action.</summary>
    Acknowledged,

    /// <summary>SetDevice began and its effect is unknown. The Reject interlock is latched; nothing is resent.</summary>
    Uncertain,
}

/// <param name="OpenCode">Open's return code, when Open answered.</param>
/// <param name="WriteCode">SetDevice's return code, when it returned one.</param>
public sealed record PlcTestWriteResult(PlcTestWriteOutcome Outcome, int? OpenCode, int? WriteCode, string Reason);

/// <summary>Which of the three PLC Test buttons: "1", "0" or "10" (1, then 0 after the pulse time).</summary>
public enum PlcTestKind
{
    On,
    Off,
    Pulse,
}

/// <summary>
/// The immutable parameters of one manual PLC test, taken once from the operator's input (saved or not). The same
/// object is shown in the confirmation and given to the driver, so what was confirmed is what is written. One address
/// (M, Y or D, the same rule as the Reject address) and one of "1", "0" or "10".
/// </summary>
public sealed class PlcManualTestRequest
{
    public const int OnValue = 1;

    private PlcManualTestRequest(Guid id, int logicalStationNumber, string device, PlcTestKind kind, int pulseMilliseconds, DateTimeOffset createdAt)
    {
        Id = id;
        LogicalStationNumber = logicalStationNumber;
        Device = device;
        Kind = kind;
        PulseMilliseconds = pulseMilliseconds;
        CreatedAt = createdAt;
    }

    /// <summary>Identifies the test in the local test log and, after an uncertain write, in the interlock record.</summary>
    public Guid Id { get; }

    public int LogicalStationNumber { get; }

    /// <summary>One address, normalised (upper case): M420, Y5, D1000.</summary>
    public string Device { get; }

    public PlcTestKind Kind { get; }

    /// <summary>For "10": how long the 1 stays before the 0. 0 otherwise.</summary>
    public int PulseMilliseconds { get; }

    /// <summary>The first (for "1" and "0" the only) value written: 0 for "0", otherwise 1.</summary>
    public int Value => Kind == PlcTestKind.Off ? 0 : OnValue;

    /// <summary>For the operator and the log: "1", "0" or "10 (1, then 0 after 200 ms)".</summary>
    public string Describe => Kind switch
    {
        PlcTestKind.On => "1",
        PlcTestKind.Off => "0",
        _ => $"10 (1, then 0 after {PulseMilliseconds} ms)",
    };

    public DateTimeOffset CreatedAt { get; }

    /// <summary>Checks the input. Messages never repeat the entered value. Creates nothing and contacts nothing.</summary>
    public static IReadOnlyList<string> Validate(
        string? stationText, string? deviceText, TimeProvider time, out PlcManualTestRequest? request,
        PlcTestKind kind = PlcTestKind.On, string? pulseText = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        request = null;
        var failures = new List<string>();
        var stationValue = (stationText ?? "").Trim();
        var station = -1;
        if (stationValue.Length == 0 || stationValue.Length > 4 || stationValue.Any(c => c is < '0' or > '9')
            || !int.TryParse(stationValue, NumberStyles.None, CultureInfo.InvariantCulture, out station) || station > 1023)
        {
            failures.Add("Logical Station Number: enter a whole number from 0 to 1023.");
        }

        var device = (deviceText ?? "").Trim().ToUpperInvariant();
        if (!PlcOptions.IsValidRejectDevice(device))
        {
            failures.Add("Test address: one M (M420), Y (octal: Y5, Y17; no Y8/Y9) or D (D1000) address. Other device types (X, ...) are not allowed.");
        }

        var pulse = 0;
        if (kind == PlcTestKind.Pulse)
        {
            var pulseValue = (pulseText ?? "").Trim();
            if (pulseValue.Length is 0 or > 4 || pulseValue.Any(c => c is < '0' or > '9')
                || !int.TryParse(pulseValue, NumberStyles.None, CultureInfo.InvariantCulture, out pulse)
                || pulse is < PlcOptions.MinPulseMilliseconds or > PlcOptions.MaxPulseMilliseconds)
            {
                failures.Add($"Pulse time: a whole number of milliseconds from {PlcOptions.MinPulseMilliseconds} to {PlcOptions.MaxPulseMilliseconds}.");
            }
        }

        if (failures.Count == 0)
        {
            request = new PlcManualTestRequest(Guid.NewGuid(), station, device, kind, kind == PlcTestKind.Pulse ? pulse : 0, time.GetUtcNow());
        }

        return failures;
    }
}

/// <summary>The result of one manual PLC test, as shown and logged.</summary>
public sealed record PlcManualTestResult(
    PlcManualTestRequest Request, PlcTestWriteOutcome Outcome, int? OpenCode, int? WriteCode, string Reason,
    DateTimeOffset FinishedAt, string? LogProblem)
{
    /// <summary>The headline for the operator. Never claims a Reject or a machine action.</summary>
    public string Headline => Outcome switch
    {
        PlcTestWriteOutcome.Acknowledged => "PLC write acknowledged — confirm the action on site.",
        PlcTestWriteOutcome.Blocked => "Not run: a condition is not met (nothing created, connected or sent).",
        PlcTestWriteOutcome.NotCalled => "SetDevice was not called: the station could not be opened.",
        PlcTestWriteOutcome.Abandoned => "Write withdrawn: it was still queued when the wait ended or was cancelled; it will never run and is not resent.",
        _ => "Outcome unknown: the PLC may have received the write. Reject output is now blocked (kept after restart) and nothing is resent. Check on site, then resume on the Console.",
    };

    public static string Code(int? code) => code is { } c ? $"{c} (0x{unchecked((uint)c):X8})" : "—";
}

/// <summary>
/// The manual PLC test of Settings › PLC: "1", "0" or "10" to one address (M, Y or D) on a logical station the operator entered,
/// through the production MX Component driver (<see cref="MxComponentRejectDriver.SendManualTestAsync"/>), so it shares
/// the device gate, the STA session factory, the write permission and the persistent Reject interlock with production.
/// Allowed only when production is fully stopped (<see cref="ProductionConsole.TryBeginPlcTest"/>), every test gate
/// (<see cref="PlcOptions.ManualTestBlockReason"/>) is met and no PLC call is running. It changes no configuration,
/// creates no scan, Reject Request, attempt or History row and calls no backend. Every confirmed attempt is recorded in
/// a local JSON-lines log in the state folder (<see cref="LogFileName"/>): test ID, station, device, value, outcome,
/// return codes and reason only.
/// </summary>
public sealed class PlcManualTest
{
    public const string LogFileName = "plc-manual-test.log";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly PlcOptions _options;
    private readonly MxComponentRejectDriver _driver;
    private readonly IMxComponentSessionFactory _factory;
    private readonly ProductionConsole _console;
    private readonly TimeProvider _time;
    private readonly ILogger<PlcManualTest> _logger;
    private readonly object _logGate = new();
    private int _running;
    private string? _mxUnavailable;
    private bool _mxChecked;

    /// <param name="logDirectory">The client state folder; null keeps no log file (tests only).</param>
    public PlcManualTest(
        IOptions<PlcOptions> options, MxComponentRejectDriver driver, IMxComponentSessionFactory factory, ProductionConsole console,
        string? logDirectory, TimeProvider time, ILogger<PlcManualTest> logger)
    {
        _options = options.Value;
        _driver = driver;
        _factory = factory;
        _console = console;
        _time = time;
        _logger = logger;
        LogPath = logDirectory is null ? null : Path.Combine(logDirectory, LogFileName);
    }

    /// <summary>Raised when a test starts or ends. Any thread.</summary>
    public event EventHandler? Changed;

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public string? LogPath { get; }

    /// <summary>
    /// Why a test may not be started now, or null. The first unmet condition; a snapshot for the button. The test
    /// itself checks again, and the driver decides at the device gate.
    /// </summary>
    public string? BlockReason() => IsRunning ? "a PLC test is running." : ConditionBlocker();

    private string? ConditionBlocker()
    {
        if (_options.ManualTestBlockReason is { } gate)
        {
            return gate;
        }

        if (!_mxChecked)
        {
            // A registry read only; never creates or calls anything. Read once.
            _mxUnavailable = _factory.IsAvailable(out var why) ? null : why;
            _mxChecked = true;
        }

        return _mxUnavailable
            ?? (_driver.Interlock.IsLatched ? "the Reject interlock is latched after an uncertain write; resume it on the Console first."
                : _console.PlcTestBlocker is { } console ? console
                : _driver.CallInProgress ? "a PLC call (or its clean-up) has not ended yet."
                : null);
    }

    /// <summary>
    /// Runs one confirmed test with exactly <paramref name="request"/>. A second call while one runs is refused and
    /// writes nothing. Never throws for a device problem; never retries.
    /// </summary>
    public async Task<PlcManualTestResult> RunAsync(PlcManualTestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return Finish(request, new(PlcTestWriteOutcome.Blocked, null, null, "a PLC test is already running; this request was not sent."));
        }

        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            if (ConditionBlocker() is { } blocked)
            {
                return Finish(request, new(PlcTestWriteOutcome.Blocked, null, null, blocked));
            }

            // Reserves the stopped production state: Start is refused until the test ends.
            if (!_console.TryBeginPlcTest(out var busy))
            {
                return Finish(request, new(PlcTestWriteOutcome.Blocked, null, null, busy!));
            }

            try
            {
                if (Append(request, "confirmed", null) is { } logProblem)
                {
                    return Finish(request, new(PlcTestWriteOutcome.Blocked, null, null,
                        $"the local test log could not be written ({logProblem}); nothing was created, connected or written."));
                }

                PlcTestWriteResult written;
                try
                {
                    // Off the caller's thread: opening, closing and releasing COM objects may block.
                    written = await Task.Run(() => _driver.SendManualTestAsync(request, cancellationToken), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Not expected. Whether SetDevice began is unknown: fail closed as for an uncertain write.
                    _driver.Interlock.Latch(request.Id,
                        $"Reject output BLOCKED: a manual PLC test ({request.Describe}) to {request.Device} ended with {ex.GetType().Name}; its outcome is unknown."
                        + " Check the machine, then resume.");
                    written = new(PlcTestWriteOutcome.Uncertain, null, null, $"the test ended with {ex.GetType().Name}; the outcome is unknown.");
                }

                return Finish(request, written);
            }
            finally
            {
                _console.EndPlcTest();
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private PlcManualTestResult Finish(PlcManualTestRequest request, PlcTestWriteResult written)
    {
        var finished = _time.GetUtcNow();
        var problem = Append(request, "result", written);
        var level = written.Outcome switch
        {
            PlcTestWriteOutcome.Acknowledged => LogLevel.Information,
            PlcTestWriteOutcome.Uncertain => LogLevel.Error,
            _ => LogLevel.Warning,
        };
        _logger.Log(level, "PLC test {Outcome}: {Signal} to {Device} on logical station {Station}; open {OpenCode}, write {WriteCode}. {Reason} TestId={TestId}",
            written.Outcome, request.Describe, request.Device, request.LogicalStationNumber, written.OpenCode, written.WriteCode, written.Reason, request.Id);
        return new(request, written.Outcome, written.OpenCode, written.WriteCode, written.Reason, finished, problem);
    }

    // One JSON line, flushed. Null when written (or no log is kept), otherwise the exception type.
    private string? Append(PlcManualTestRequest request, string stage, PlcTestWriteResult? written)
    {
        if (LogPath is null)
        {
            return null;
        }

        var entry = new LogEntry(
            _time.GetUtcNow(), request.Id, stage, request.LogicalStationNumber, request.Device, request.Value, request.Describe,
            written?.Outcome.ToString(), written?.OpenCode, written?.WriteCode, written?.Reason);
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + Environment.NewLine);
        lock (_logGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                using var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(line);
                stream.Flush(flushToDisk: true);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                           or System.Security.SecurityException)
            {
                _logger.LogWarning("The local PLC test log could not be written ({ExceptionType}). TestId={TestId}", ex.GetType().Name, request.Id);
                return ex.GetType().Name;
            }
        }
    }

    private sealed record LogEntry(
        DateTimeOffset At, Guid TestId, string Stage, int LogicalStationNumber, string Device, int Value, string Signal,
        string? Outcome, int? OpenCode, int? WriteCode, string? Reason);
}
