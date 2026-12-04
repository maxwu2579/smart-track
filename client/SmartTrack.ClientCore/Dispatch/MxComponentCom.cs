using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>
/// How a COM class is registered in one registry view: its CLSID, whether it is an
/// in-process server (a DLL, loadable only by a process of the same bitness) or a
/// local server (an EXE), and the threading model it declares. Standard Windows COM
/// registration data, nothing vendor-specific.
/// </summary>
public sealed record ComClassRegistration(string Clsid, bool InProcess, string? ThreadingModel);

/// <summary>Reads COM registrations. Read-only: never creates an object and never loads a server.</summary>
public interface IComRegistrationSource
{
    bool IsWindows { get; }

    bool Is64BitProcess { get; }

    /// <summary>
    /// The registration of <paramref name="progId"/> as 64-bit (<paramref name="sixtyFourBitView"/> true)
    /// or 32-bit processes see it, or null when it has none there.
    /// </summary>
    ComClassRegistration? Find(string progId, bool sixtyFourBitView);
}

/// <summary>The Windows registry (HKEY_CLASSES_ROOT, 32-bit and 64-bit views). Read-only.</summary>
public sealed class WindowsComRegistrationSource : IComRegistrationSource
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public bool Is64BitProcess => Environment.Is64BitProcess;

    public ComClassRegistration? Find(string progId, bool sixtyFourBitView) =>
        OperatingSystem.IsWindows() ? Read(progId, sixtyFourBitView ? RegistryView.Registry64 : RegistryView.Registry32) : null;

    [SupportedOSPlatform("windows")]
    private static ComClassRegistration? Read(string progId, RegistryView view)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
        using var progIdKey = root.OpenSubKey(progId + @"\CLSID");
        if (progIdKey?.GetValue(null) is not string { Length: > 0 } clsid)
        {
            return null;
        }

        // The ProgID is shared by both views; the class itself is registered per view.
        using var classKey = root.OpenSubKey(@"CLSID\" + clsid);
        if (classKey is null)
        {
            return null;
        }

        using var inProcess = classKey.OpenSubKey("InprocServer32");
        if (inProcess is not null)
        {
            return new(clsid, InProcess: true, inProcess.GetValue("ThreadingModel") as string);
        }

        using var local = classKey.OpenSubKey("LocalServer32");
        return local is null ? null : new(clsid, InProcess: false, ThreadingModel: null);
    }
}

/// <summary>What the registry says about MX Component for this process.</summary>
/// <param name="Registered">An ActUtlType class is registered for this process's bitness.</param>
/// <param name="ProgId">The ProgID found, if any.</param>
/// <param name="Registration">Its registration, if any.</param>
/// <param name="Reason">For the operator and the log; never contains a path.</param>
public sealed record MxComponentComStatus(bool Registered, string? ProgId, ComClassRegistration? Registration, string Reason);

/// <summary>
/// Looks for MX Component's <c>ActUtlType</c> control (the interface the factory application
/// uses) without creating it. Distinguishes "not installed" from "installed for the other
/// bitness" (an in-process server built for 32-bit cannot be loaded by a 64-bit client).
/// </summary>
public static class MxComponentComProbe
{
    /// <summary>
    /// The ProgIDs looked for, in order. Unconfirmed until checked against the installed MX Component V4
    /// (P-16, stage B): a wrong name only makes MX Component look not installed, never enables a write.
    /// </summary>
    public static readonly IReadOnlyList<string> ProgIds = ["ActUtlType.ActUtlType", "ActUtlType64.ActUtlType64"];

    public static MxComponentComStatus Probe(IComRegistrationSource registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        if (!registrations.IsWindows)
        {
            return new(false, null, null, "MX Component unavailable: it needs Windows.");
        }

        var own = registrations.Is64BitProcess;
        try
        {
            foreach (var progId in ProgIds)
            {
                if (registrations.Find(progId, own) is { } registration)
                {
                    var threading = registration.InProcess
                        ? $"in-process, ThreadingModel {registration.ThreadingModel ?? "not declared"}"
                        : "local server";
                    return new(true, progId, registration,
                        $"{progId} is registered for this {Bits(own)} process ({threading}).");
                }
            }

            foreach (var progId in ProgIds)
            {
                if (registrations.Find(progId, !own) is not null)
                {
                    return new(false, progId, null,
                        $"MX Component unavailable: {progId} is registered for {Bits(!own)} processes only and this client"
                        + $" runs as {Bits(own)} (architecture mismatch).");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(false, null, null, "MX Component unavailable: its COM registration could not be read.");
        }

        return new(false, null, null, "MX Component unavailable: not installed on this PC (no ActUtlType COM registration).");
    }

    private static string Bits(bool sixtyFour) => sixtyFour ? "64-bit" : "32-bit";
}

/// <summary>
/// One dedicated single-threaded apartment (STA) thread that owns COM objects: it creates,
/// calls and releases them, strictly one work item at a time and in order. A caller blocks
/// on its own thread (never this one) until its item has run. A caller that stops waiting
/// does not cancel the item: the item keeps the thread until it returns, and nothing else
/// runs meanwhile, so a COM object is never used concurrently or released under a call.
/// </summary>
public sealed class StaComWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public StaComWorker(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        if (OperatingSystem.IsWindows())
        {
            _thread.SetApartmentState(ApartmentState.STA);
        }

        _thread.Start();
    }

    public int ManagedThreadId => _thread.ManagedThreadId;

    /// <summary>Items queued and not yet started (for diagnostics and tests).</summary>
    public int QueuedItems => _queue.Count;

    /// <summary>Queues work for the STA thread; the task completes when it has run there.</summary>
    public Task<T> InvokeAsync<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    done.SetResult(work());
                }
                catch (Exception exception)
                {
                    done.SetException(exception);
                }
            });
        }
        catch (InvalidOperationException)
        {
            done.SetException(new ObjectDisposedException(nameof(StaComWorker)));
        }

        return done.Task;
    }

    /// <summary>Runs work on the STA thread and waits for it. Inline when already on that thread.</summary>
    public T Invoke<T>(Func<T> work) =>
        Thread.CurrentThread == _thread ? work() : InvokeAsync(work).GetAwaiter().GetResult();

    private void Run()
    {
        // A managed blocking wait on an STA thread pumps COM messages, so in-apartment calls are served.
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            item();
        }
    }

    /// <summary>Accepts no new work; work already queued still runs, then the thread ends.</summary>
    public void Dispose() => _queue.CompleteAdding();
}

/// <summary>
/// A COM object created from a ProgID and used only on its <see cref="StaComWorker"/>: late-bound
/// (IDispatch) property sets and method calls, and its release. The raw object never leaves the
/// STA thread. Generic COM mechanics; nothing vendor-specific.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StaComObject : IDisposable
{
    private readonly StaComWorker _sta;
    private object? _instance;

    private StaComObject(StaComWorker sta, object instance)
    {
        _sta = sta;
        _instance = instance;
    }

    /// <summary>Creates the object on the STA thread. Throws when the ProgID is not registered or creation fails.</summary>
    public static StaComObject Create(StaComWorker sta, string progId)
    {
        ArgumentNullException.ThrowIfNull(sta);
        return sta.Invoke(() =>
        {
            var type = Type.GetTypeFromProgID(progId, throwOnError: false)
                ?? throw new COMException($"The COM class {progId} is not registered for this process.");
            var instance = Activator.CreateInstance(type)
                ?? throw new COMException($"The COM class {progId} could not be created.");
            return new StaComObject(sta, instance);
        });
    }

    /// <summary>The thread the object lives on (for checks).</summary>
    public int OwnerThreadId => _sta.ManagedThreadId;

    public object? Call(string member, params object?[] arguments) =>
        _sta.Invoke(() => Dispatch(member, BindingFlags.InvokeMethod, arguments));

    public object? Get(string member) => _sta.Invoke(() => Dispatch(member, BindingFlags.GetProperty, []));

    /// <summary>
    /// A method call whose argument at <paramref name="referenceIndex"/> is passed by reference (an out value of the
    /// control); <paramref name="arguments"/> holds the value it returned there afterwards.
    /// </summary>
    public object? CallWithReference(string member, object?[] arguments, int referenceIndex) => _sta.Invoke(() =>
    {
        var instance = _instance ?? throw new ObjectDisposedException(nameof(StaComObject));
        var modifier = new ParameterModifier(arguments.Length);
        modifier[referenceIndex] = true;
        try
        {
            return instance.GetType().InvokeMember(member, BindingFlags.InvokeMethod, binder: null, instance, arguments, [modifier],
                CultureInfo.InvariantCulture, namedParameters: null);
        }
        catch (TargetInvocationException wrapped) when (wrapped.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(wrapped.InnerException).Throw();
            throw;
        }
    });

    public void Set(string member, object? value) => _sta.Invoke(() => Dispatch(member, BindingFlags.SetProperty, [value]));

    private object? Dispatch(string member, BindingFlags kind, object?[] arguments)
    {
        var instance = _instance ?? throw new ObjectDisposedException(nameof(StaComObject));
        try
        {
            return instance.GetType().InvokeMember(member, kind, binder: null, instance, arguments, CultureInfo.InvariantCulture);
        }
        catch (TargetInvocationException wrapped) when (wrapped.InnerException is not null)
        {
            // The COM exception itself (for example an HRESULT from the control), not the reflection wrapper.
            ExceptionDispatchInfo.Capture(wrapped.InnerException).Throw();
            throw;
        }
    }

    /// <summary>Releases the object on its STA thread. Calls nothing on it. Idempotent.</summary>
    public void Dispose() => _sta.Invoke(() =>
    {
        if (_instance is { } instance)
        {
            _instance = null;
            Marshal.FinalReleaseComObject(instance);
        }

        return 0;
    });
}

/// <summary>The vendor control's calls. Called only on the STA thread that owns the control.</summary>
public interface IMxComponentControl
{
    int Open();

    int SetDevice(string device, int value);

    int Close();

    /// <summary>Releases the control. Calls nothing on the PLC.</summary>
    void Release();
}

/// <summary>
/// An <see cref="IMxComponentSession"/> whose every call is one work item on a <see cref="StaComWorker"/>.
/// The Reject write checks, inside that same work item and immediately before the vendor call, whether it
/// may still start (deadline, interlock, driver closed, cancellation, request abandoned): a write that was
/// queued behind another item and lost its permission meanwhile never reaches the control. Once the vendor
/// call has begun nothing can stop or undo it. Vendor-neutral, so the queueing can be tested without MX Component.
/// </summary>
public sealed class StaMxComponentSession(StaComWorker sta, IMxComponentControl control) : IMxComponentSession
{
    public int Open() => sta.Invoke(control.Open);

    public int SetDevice(string device, int value) => sta.Invoke(() => control.SetDevice(device, value));

    public int SetDeviceIfStillAllowed(string device, int value, Func<bool> mayStart) =>
        sta.Invoke(() => mayStart() ? control.SetDevice(device, value) : throw new RejectWriteNotStartedException());

    public int Close() => sta.Invoke(control.Close);

    public void Dispose() => sta.Invoke(() =>
    {
        control.Release();
        return 0;
    });
}

/// <summary>
/// MX Component's ActUtlType control. Member names from the MX Component Version 4 manual: property
/// <c>ActLogicalStationNumber</c>, methods <c>Open()</c>, <c>SetDevice(device, value)</c> and <c>Close()</c>,
/// each returning 0 on success and an error code otherwise. **Not checked against an installed type library,
/// and its threading, message-loop and lifetime requirements are unknown (P-16, stage B).** Release never
/// calls SetDevice.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ActUtlTypeControl : IMxComponentControl
{
    private readonly StaComObject _control;

    private ActUtlTypeControl(StaComObject control) => _control = control;

    /// <summary>Creates the control on the STA thread and sets its logical station. Throws when that fails.</summary>
    public static ActUtlTypeControl Create(StaComWorker sta, string progId, int logicalStationNumber)
    {
        var control = StaComObject.Create(sta, progId);
        try
        {
            control.Set("ActLogicalStationNumber", logicalStationNumber);
        }
        catch
        {
            control.Dispose();
            throw;
        }

        return new ActUtlTypeControl(control);
    }

    public int Open() => Code(_control.Call("Open"));

    public int SetDevice(string device, int value) => Code(_control.Call("SetDevice", device, value));

    public int Close() => Code(_control.Call("Close"));

    public void Release() => _control.Dispose();

    private static int Code(object? result) => result switch
    {
        int code => code,
        null => throw new InvalidDataException("MX Component returned no value."),
        _ => Convert.ToInt32(result, CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// The MX Component session factory: finds ActUtlType in the COM registration for this process's
/// bitness (<see cref="MxComponentComProbe"/>) and creates sessions on one dedicated STA thread.
/// Availability means "registered for this process", nothing more: it is not a validated binding
/// and never enables a write (see <see cref="Configuration.PlcOptions.WriteBlockReason"/>). When the
/// class is missing, registered for the other bitness, or cannot be created, it says so and creates
/// nothing; it never pretends to be connected.
/// </summary>
public sealed class ComMxComponentSessionFactory(IComRegistrationSource registrations) : IMxComponentSessionFactory, IDisposable
{
    private readonly Lazy<StaComWorker> _sta = new(() => new StaComWorker("MX Component STA"));

    public MxComponentComStatus Probe() => MxComponentComProbe.Probe(registrations);

    public bool IsAvailable(out string unavailableReason)
    {
        var status = Probe();
        unavailableReason = status.Registered ? "" : status.Reason;
        return status.Registered;
    }

    public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
    {
        var status = Probe();
        if (!status.Registered || status.ProgId is null || !OperatingSystem.IsWindows())
        {
            unavailableReason = status.Reason;
            return null;
        }

        try
        {
            unavailableReason = "";
            return new StaMxComponentSession(_sta.Value, ActUtlTypeControl.Create(_sta.Value, status.ProgId, logicalStationNumber));
        }
        catch (Exception exception)
        {
            // Nothing was opened: an object that cannot be created or configured is not a session.
            unavailableReason = $"MX Component unavailable: {status.ProgId} could not be created ({exception.GetType().Name}).";
            return null;
        }
    }

    public void Dispose()
    {
        if (_sta.IsValueCreated)
        {
            _sta.Value.Dispose();
        }
    }
}
