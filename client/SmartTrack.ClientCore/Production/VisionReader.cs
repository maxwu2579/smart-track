using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.ClientCore.Production;

/// <summary>
/// The USB camera reader (vision, <c>SmartTrack.Vision.exe</c>) on this PC: whether Smart Track starts it, which camera
/// it uses, where the taught label layout is, and the camera's delay. Saved in the client's state folder.
/// </summary>
public sealed record VisionReaderSettings(bool Enabled, int Camera, string LayoutFile, int LatencyMilliseconds)
{
    public const int MaxCamera = 9;
    public const int MaxLatencyMilliseconds = 1000;

    public static VisionReaderSettings Off { get; } = new(false, 0, "", 0);

    /// <summary>Why these values cannot be saved, or null. A layout file is required only when the reader is on.</summary>
    public string? Problem()
    {
        if (Camera is < 0 or > MaxCamera)
        {
            return $"The camera number must be 0 to {MaxCamera} (0 is the first camera Windows found).";
        }

        if (LatencyMilliseconds is < 0 or > MaxLatencyMilliseconds)
        {
            return $"The camera delay must be 0 to {MaxLatencyMilliseconds} ms.";
        }

        if (Enabled && (string.IsNullOrWhiteSpace(LayoutFile) || !Path.IsPathFullyQualified(LayoutFile)))
        {
            return "Choose the label layout file (layout.json, made with the reader's teach command).";
        }

        return null;
    }
}

public sealed class VisionReaderStore(string directory)
{
    public const string FileName = "vision-reader.json";

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public VisionReaderSettings Load()
    {
        try
        {
            var stored = JsonSerializer.Deserialize<VisionReaderSettings>(File.ReadAllText(FilePath));
            return stored is not null && stored.Problem() is null ? stored with { LayoutFile = stored.LayoutFile ?? "" } : VisionReaderSettings.Off;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return VisionReaderSettings.Off;
        }
    }

    /// <summary>Null when saved, otherwise why not.</summary>
    public string? Save(VisionReaderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Problem() is { } problem)
        {
            return problem;
        }

        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            return $"The reader settings could not be saved ({exception.GetType().Name}).";
        }
    }
}

public enum VisionReaderState
{
    Off,
    Running,

    /// <summary>It stopped by itself; Smart Track starts it again after a pause.</summary>
    Restarting,

    /// <summary>It cannot be started with these settings (for example the program or the layout file is missing).</summary>
    Problem,
}

public sealed record VisionReaderStatus(VisionReaderState State, string Text);

/// <summary>
/// Starts the USB camera reader with Smart Track and keeps it running: when it stops by itself it is started again after
/// a growing pause (1 s up to 30 s; back to 1 s after a minute of running). It is a child of Smart Track in a Windows
/// job, so it also ends when Smart Track ends in any way. Its output goes to <c>logs\vision-reader.log</c> in the state
/// folder. It answers on the Camera connection (127.0.0.1 and the Camera port), one result per trigger, so it needs the
/// bottle counter (Settings › Machine link).
/// </summary>
public sealed class VisionReaderHost : IAsyncDisposable, IDisposable
{
    public const string ProgramName = "SmartTrack.Vision";
    public const long MaxLogBytes = 10L * 1024 * 1024;

    private static readonly TimeSpan[] Pauses =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private static readonly TimeSpan Healthy = TimeSpan.FromMinutes(1);

    private readonly Func<string?> _program;
    private readonly VisionReaderStore _store;
    private readonly Func<CameraOptions> _camera;
    private readonly Func<MachineOptions> _machine;
    private readonly string _logDirectory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _supervisor;
    private VisionReaderStatus _status = new(VisionReaderState.Off, "USB camera reader: off.");
    private bool _disposed;

    public VisionReaderHost(
        Func<string?> program, VisionReaderStore store, Func<CameraOptions> camera, Func<MachineOptions> machine,
        string logDirectory, ILogger<VisionReaderHost> logger)
    {
        _program = program;
        _store = store;
        _camera = camera;
        _machine = machine;
        _logDirectory = logDirectory;
        _logger = logger;
    }

    /// <summary>Where the installed reader is: <c>vision\SmartTrack.Vision\SmartTrack.Vision.exe</c> beside the client folder.</summary>
    public static string? InstalledProgram()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "vision", ProgramName, ProgramName + ".exe"));
        return File.Exists(path) ? path : null;
    }

    public VisionReaderStore Store => _store;

    public VisionReaderStatus Status => Volatile.Read(ref _status);

    public event EventHandler<VisionReaderStatus>? StatusChanged;

    /// <summary>
    /// The reader's command line, or null with why it cannot run. Pure: the caller supplies everything it looks at.
    /// </summary>
    public static IReadOnlyList<string>? Arguments(
        VisionReaderSettings settings, CameraOptions camera, MachineOptions machine, bool layoutExists, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(machine);
        problem = settings.Problem()
            ?? (!layoutExists ? $"the label layout file {settings.LayoutFile} does not exist." : null)
            ?? (!string.Equals(camera.Mode, CameraOptions.SickTcpMode, StringComparison.Ordinal)
                ? "the Camera is not set to the real camera connection (SICK TCP)." : null)
            ?? (!IsThisPc(camera.Host)
                ? "the Camera IP address must be 127.0.0.1 (the reader runs on this PC). Set it in the Camera result link above." : null)
            ?? (camera.Port is < 1 or > 65535 ? "the Camera TCP port is not set." : null)
            ?? (string.IsNullOrWhiteSpace(machine.BottleCounter)
                ? "the reader takes one picture per bottle, so it needs the bottle counter (Settings › Machine link)." : null);
        if (problem is not null)
        {
            return null;
        }

        var arguments = new List<string>
        {
            "serve", "--webcam", settings.Camera.ToString(CultureInfo.InvariantCulture),
            "--layout", settings.LayoutFile,
            "--host", "127.0.0.1", "--port", camera.Port.ToString(CultureInfo.InvariantCulture),
            "--trigger", "command",
            "--latency-ms", settings.LatencyMilliseconds.ToString(CultureInfo.InvariantCulture),
        };
        if (camera.ImagePreview.Folder is { Length: > 0 } folder
            && string.Equals(camera.ImagePreview.Match, "ImageNumber", StringComparison.Ordinal)
            && string.Equals(camera.ImagePreview.NumberField, "Img", StringComparison.Ordinal))
        {
            arguments.AddRange(["--image-folder", folder]);
        }

        return arguments;
    }

    private static bool IsThisPc(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>Stops the reader if it runs, then starts it with the saved settings when they are on. Safe to call again.</summary>
    public async Task ApplyAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            await StopCoreAsync().ConfigureAwait(false);
            var settings = _store.Load();
            if (!settings.Enabled)
            {
                SetStatus(VisionReaderState.Off, "USB camera reader: off.");
                return;
            }

            var program = _program();
            if (program is null)
            {
                SetStatus(VisionReaderState.Problem, "USB camera reader: NOT STARTED - the reader program is not installed with this Smart Track.");
                return;
            }

            if (Arguments(settings, _camera(), _machine(), File.Exists(settings.LayoutFile), out var problem) is not { } arguments)
            {
                SetStatus(VisionReaderState.Problem, $"USB camera reader: NOT STARTED - {problem}");
                return;
            }

            _stop = new CancellationTokenSource();
            var stop = _stop.Token;
            _supervisor = Task.Run(() => SuperviseAsync(program, arguments, settings, stop));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task SuperviseAsync(string program, IReadOnlyList<string> arguments, VisionReaderSettings settings, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            EndStrayReaders();
            Process? process;
            try
            {
                process = Launch(program, arguments);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
            {
                _logger.LogError("The USB camera reader could not be started ({ExceptionType}).", exception.GetType().Name);
                SetStatus(VisionReaderState.Problem, $"USB camera reader: NOT STARTED - Windows refused to start it ({exception.Message}).");
                return;
            }

            var started = Stopwatch.StartNew();
            TimeSpan pause;
            _logger.LogInformation("USB camera reader started (camera {Camera}, delay {Latency} ms). Pid={Pid}",
                settings.Camera, settings.LatencyMilliseconds, process.Id);
            SetStatus(VisionReaderState.Running, $"USB camera reader: RUNNING (camera {settings.Camera}, delay {settings.LatencyMilliseconds} ms).");
            using (process)
            {
                try
                {
                    await process.WaitForExitAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Kill(process);
                    return;
                }

                failures = started.Elapsed >= Healthy ? 1 : failures + 1;
                pause = Pauses[Math.Min(failures, Pauses.Length) - 1];
                _logger.LogWarning("The USB camera reader stopped by itself (exit code {Code}); starting it again in {Pause} s.",
                    process.ExitCode, pause.TotalSeconds);
                SetStatus(VisionReaderState.Restarting,
                    $"USB camera reader: STOPPED (exit code {process.ExitCode}) - starting again in {pause.TotalSeconds:0} s. "
                    + $"See {Path.Combine(_logDirectory, "vision-reader.log")}.");
            }

            try
            {
                await Task.Delay(pause, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private Process Launch(string program, IReadOnlyList<string> arguments)
    {
        Directory.CreateDirectory(_logDirectory);
        var log = Path.Combine(_logDirectory, "vision-reader.log");
        if (File.Exists(log) && new FileInfo(log).Length > MaxLogBytes)
        {
            File.Move(log, log + ".1", overwrite: true);
        }

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(program)!,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var writer = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var gate = new object();
        void Write(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                }
            }
        }

        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Exited += (_, _) =>
        {
            // The streams end after the exit; give them a moment, then close the file.
            _ = Task.Delay(1000).ContinueWith(_ => { lock (gate) { writer.Dispose(); } }, TaskScheduler.Default);
        };
        Write($"--- {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} start: {Path.GetFileName(program)} {string.Join(' ', arguments)}");
        process.Start();
        ChildJob.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    // A reader left from an earlier Smart Track that ended abnormally would hold the port. Only this product's reader has
    // this program name.
    private void EndStrayReaders()
    {
        foreach (var stray in Process.GetProcessesByName(ProgramName))
        {
            using (stray)
            {
                _logger.LogWarning("Ending a USB camera reader that was still running. Pid={Pid}", stray.Id);
                Kill(stray);
            }
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already ended.
        }
    }

    private async Task StopCoreAsync()
    {
        if (_stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_supervisor is not null)
        {
            await _supervisor.ConfigureAwait(false);
        }

        _stop.Dispose();
        _stop = null;
        _supervisor = null;
        _logger.LogInformation("USB camera reader stopped.");
    }

    private void SetStatus(VisionReaderState state, string text)
    {
        var status = new VisionReaderStatus(state, text);
        Volatile.Write(ref _status, status);
        if (state == VisionReaderState.Problem)
        {
            _logger.LogWarning("{Status}", text);
        }

        StatusChanged?.Invoke(this, status);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public void Dispose()
    {
        if (!Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).Wait(TimeSpan.FromSeconds(10)))
        {
            _logger.LogWarning("The USB camera reader did not stop in time at exit; Windows ends it with Smart Track.");
        }
    }

    /// <summary>
    /// A Windows job that ends its processes when Smart Track's handle to it closes, that is when Smart Track ends in any
    /// way. Best effort: if it cannot be made, the reader is still stopped on a normal exit and ended at the next start.
    /// </summary>
    private static class ChildJob
    {
        private static readonly Lazy<IntPtr> Handle = new(Create);

        public static void Add(Process process)
        {
            if (Handle.Value != IntPtr.Zero)
            {
                _ = AssignProcessToJobObject(Handle.Value, process.Handle);
            }
        }

        private static IntPtr Create()
        {
            if (!OperatingSystem.IsWindows())
            {
                return IntPtr.Zero;
            }

            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new JobObjectExtendedLimitInformation { BasicLimitInformation = { LimitFlags = KillOnJobClose } };
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, pointer, false);
                return SetInformationJobObject(job, ExtendedLimitInformation, pointer, (uint)size) ? job : IntPtr.Zero;
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
        }

        private const uint KillOnJobClose = 0x2000;
        private const int ExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}
