using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.MxSdkCheck;

internal enum StepStatus
{
    Ok,
    Failed,
    NotRun,
    TimedOut,
}

internal sealed record StepResult(string Step, StepStatus Status, double Milliseconds, string Detail, string? Error);

/// <param name="Verdict">MATCH, DIFFERENT, NOT FOUND or NOT READ. Never a pass of anything by itself.</param>
internal sealed record SignatureCheck(string Member, string Kind, string Assumed, bool CalledByB1, string? Found, string Verdict);

internal sealed record ProcessFacts(
    bool Is64BitProcess, string ProcessArchitecture, string OsArchitecture, string Os, string Framework, int ProcessId, string? Path, string Machine);

internal sealed record B1Report(
    DateTimeOffset StartedAt,
    ProcessFacts Process,
    string ComStatus,
    string? ProgId,
    IReadOnlyList<ComDetails> Registrations,
    IReadOnlyList<string> InstalledProducts,
    TypeLibDescription? TypeLibrary,
    IReadOnlyList<StepResult> Steps,
    IReadOnlyList<SignatureCheck> Signatures,
    bool Executed,
    IReadOnlyList<string> Summary,
    int ExitCode);

/// <summary>What B1 reads and creates; the real one is <see cref="WindowsB1Host"/>.</summary>
internal interface IB1Host
{
    ProcessFacts Process { get; }

    IComRegistrationSource Registrations { get; }

    ComDetails Details(string progId);

    IReadOnlyList<string> InstalledProducts();

    TypeLibDescription ReadTypeLibrary(string path, Guid clsid);

    IB1Target CreateTarget(string progId);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsB1Host : IB1Host
{
    public ProcessFacts Process { get; } = new(
        Environment.Is64BitProcess, RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.OSArchitecture.ToString(),
        RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription, Environment.ProcessId, Environment.ProcessPath,
        Environment.MachineName);

    public IComRegistrationSource Registrations { get; } = new WindowsComRegistrationSource();

    public ComDetails Details(string progId) => ComRegistryDetails.Read(progId);

    public IReadOnlyList<string> InstalledProducts() => ComRegistryDetails.InstalledProducts();

    public TypeLibDescription ReadTypeLibrary(string path, Guid clsid) => TypeLibReader.Describe(path, clsid);

    public IB1Target CreateTarget(string progId) => ComB1Target.Create(progId);
}

/// <summary>
/// B1, the offline MX Component SDK check. Allowed: report the process bitness; read the COM registration,
/// component version and type library; create ActUtlType on a dedicated STA thread; set and read back
/// <c>ActLogicalStationNumber = 1</c>; release the object on that same thread; report each step's result, time
/// and exception. Never: Open, SetDevice, GetDevice, Close (their declarations are compared, never called),
/// Camera or PLC connections, Utility changes, installing or registering anything, real writes.
/// Whether a message loop is needed and how a failed Open is cleaned up are B2 questions: B1 does not answer them.
/// </summary>
internal sealed class B1Check(IB1Host host, TimeSpan stepTimeout)
{
    public const int LogicalStationNumber = 1;

    /// <summary>The only member of the object B1 touches (set and read; never a method).</summary>
    public const string LogicalStationProperty = "ActLogicalStationNumber";

    /// <summary>The binding's assumptions (ActUtlTypeControl), normalised as <see cref="TypeLibMember.Signature"/>.</summary>
    public static readonly IReadOnlyList<(string Member, string Kind, string Signature, bool CalledByB1)> Assumed =
    [
        (LogicalStationProperty, "put", "(I4) -> void", true),
        (LogicalStationProperty, "get", "() -> I4", true),
        ("Open", "method", "() -> I4", false),
        ("SetDevice", "method", "(BSTR, I4) -> I4", false),
        ("Close", "method", "() -> I4", false),
    ];

    public B1Report Run()
    {
        var started = DateTimeOffset.Now;
        var steps = new List<StepResult>();
        var facts = host.Process;

        steps.Add(new("1 process bitness", StepStatus.Ok, 0,
            $"{(facts.Is64BitProcess ? "64-bit" : "32-bit")} process ({facts.ProcessArchitecture}) on {facts.OsArchitecture} {facts.Os}; {facts.Framework}; PID {facts.ProcessId}",
            null));

        // 2. Registration (read-only).
        MxComponentComStatus status = new(false, null, null, "not read");
        var details = new List<ComDetails>();
        IReadOnlyList<string> products = [];
        steps.Add(Measured("2 COM registration and version", () =>
        {
            status = MxComponentComProbe.Probe(host.Registrations);
            details.AddRange(MxComponentComProbe.ProgIds.Select(host.Details));
            products = host.InstalledProducts();
            return (StepStatus.Ok, $"{status.Reason} Installed products found: {(products.Count == 0 ? "none" : string.Join("; ", products))}.");
        }));

        var own = status.ProgId is null ? null : details.First(d => d.ProgId == status.ProgId).Views
            .FirstOrDefault(v => v.View.StartsWith(facts.Is64BitProcess ? "64" : "32", StringComparison.Ordinal));

        // 3. Type library (read-only; declarations compared, nothing invoked).
        TypeLibDescription? typeLibrary = null;
        var libraryPath = own?.TypeLibs.Select(t => facts.Is64BitProcess ? t.Win64Path : t.Win32Path).FirstOrDefault(p => p is not null);
        if (!status.Registered || own?.Clsid is null)
        {
            steps.Add(NotRun("3 type library", "no ActUtlType class registered for this process's bitness."));
        }
        else if (libraryPath is null)
        {
            steps.Add(NotRun("3 type library", $"no {(facts.Is64BitProcess ? "win64" : "win32")} type library registered for {own.Clsid}."));
        }
        else
        {
            steps.Add(Measured("3 type library", () =>
            {
                typeLibrary = host.ReadTypeLibrary(libraryPath, Guid.Parse(own.Clsid));
                return typeLibrary.ClassName is null
                    ? (StepStatus.Failed, $"{libraryPath} ({typeLibrary.LibraryName} {typeLibrary.LibraryVersion}) does not describe {own.Clsid}.")
                    : (StepStatus.Ok, $"{libraryPath}: {typeLibrary.LibraryName} {typeLibrary.LibraryVersion}, class {typeLibrary.ClassName}"
                        + $"{(typeLibrary.ClassIsControl ? " (marked as an ActiveX control)" : string.Empty)}; interfaces "
                        + string.Join(", ", typeLibrary.Interfaces.Select(i => $"{i.Name} [{i.TypeKind}{(i.Dual ? ", dual" : string.Empty)}{(i.Default ? ", default" : string.Empty)}{(i.Source ? ", source" : string.Empty)}]"))
                        + ".");
            }));
        }

        var signatures = Signatures(typeLibrary);

        // 4-8. The object, on its own STA thread.
        var blocked = facts.Is64BitProcess
            ? "B1 is for the x86 deployment and this process is 64-bit: run the win-x86 build. Nothing was created."
            : !status.Registered || status.ProgId is null ? $"{status.Reason} Nothing was created." : null;
        var executed = blocked is null;
        IB1Target? target = null;
        var owner = 0;
        var stuck = false;
        if (blocked is not null)
        {
            foreach (var step in new[] { "4 create on STA", "5 set ActLogicalStationNumber", "6 read ActLogicalStationNumber", "7 release on STA", "8 end STA thread" })
            {
                steps.Add(NotRun(step, blocked));
            }
        }
        else
        {
            var progId = status.ProgId!;
            steps.Add(Guarded("4 create on STA", () =>
            {
                target = host.CreateTarget(progId);
                var (thread, apartment) = target.Owner();
                owner = thread;
                return apartment == "STA"
                    ? (StepStatus.Ok, $"{progId} created on thread {thread} (apartment {apartment}). Nothing called on it.")
                    : (StepStatus.Failed, $"{progId} created on thread {thread} in apartment {apartment}, not STA.");
            }, ref stuck));

            var set = false;
            steps.Add(target is null || stuck
                ? NotRun("5 set ActLogicalStationNumber", stuck ? Stuck : "nothing was created.")
                : Guarded("5 set ActLogicalStationNumber", () =>
                {
                    var thread = target.SetLogicalStationNumber(LogicalStationNumber);
                    set = thread == owner;
                    return set
                        ? (StepStatus.Ok, $"set to {LogicalStationNumber} on thread {thread}. The Utility's logical stations are not changed by this.")
                        : (StepStatus.Failed, $"ran on thread {thread}, not the owner thread {owner}.");
                }, ref stuck));

            steps.Add(target is null || stuck || !set
                ? NotRun("6 read ActLogicalStationNumber", stuck ? Stuck : target is null ? "nothing was created." : "the set did not succeed.")
                : Guarded("6 read ActLogicalStationNumber", () =>
                {
                    var (value, thread) = target.GetLogicalStationNumber();
                    return value == LogicalStationNumber && thread == owner
                        ? (StepStatus.Ok, $"read back {value} on thread {thread}.")
                        : (StepStatus.Failed, $"read back {value} on thread {thread} (expected {LogicalStationNumber} on {owner}).");
                }, ref stuck));

            steps.Add(target is null || stuck
                ? NotRun("7 release on STA", stuck ? Stuck : "nothing was created.")
                : Guarded("7 release on STA", () =>
                {
                    var thread = target.Release();
                    return thread == owner
                        ? (StepStatus.Ok, $"released on thread {thread} (the creating STA thread). Nothing called on it.")
                        : (StepStatus.Failed, $"released on thread {thread}, not the creating thread {owner}.");
                }, ref stuck));

            steps.Add(stuck
                ? NotRun("8 end STA thread", Stuck)
                : Measured("8 end STA thread", () =>
                {
                    target?.End();
                    return (StepStatus.Ok, "the STA thread accepts no more work and ends.");
                }));
        }

        return Report(started, facts, status, details, products, typeLibrary, steps, signatures, executed);
    }

    private string Stuck => $"an earlier step did not return within {stepTimeout.TotalSeconds:0} s: the object's state is unknown and nothing more was done.";

    private static StepResult NotRun(string step, string why) => new(step, StepStatus.NotRun, 0, "NOT RUN: " + why, null);

    private static StepResult Measured(string step, Func<(StepStatus Status, string Detail)> work)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var (status, detail) = work();
            return new(step, status, watch.Elapsed.TotalMilliseconds, detail, null);
        }
        catch (Exception exception)
        {
            return new(step, StepStatus.Failed, watch.Elapsed.TotalMilliseconds, "raised an exception.", Describe(exception));
        }
    }

    // A COM step, waited for at most the step timeout. One that does not return is not waited for again.
    private StepResult Guarded(string step, Func<(StepStatus Status, string Detail)> work, ref bool stuck)
    {
        var watch = Stopwatch.StartNew();
        var running = Task.Run(() => Measured(step, work));
        if (!running.Wait(stepTimeout))
        {
            stuck = true;
            return new(step, StepStatus.TimedOut, watch.Elapsed.TotalMilliseconds,
                $"did not return within {stepTimeout.TotalSeconds:0} s; outcome unknown.", null);
        }

        return running.Result;
    }

    private static string Describe(Exception exception)
    {
        var text = new StringBuilder();
        for (var e = exception; e is not null; e = e.InnerException)
        {
            text.Append(CultureInfo.InvariantCulture, $"{(text.Length > 0 ? " <- " : string.Empty)}{e.GetType().FullName} (HRESULT 0x{e.HResult:X8}): {e.Message}");
        }

        return text.ToString();
    }

    internal static IReadOnlyList<SignatureCheck> Signatures(TypeLibDescription? library)
    {
        var members = library?.Interfaces.Where(i => i.Default && !i.Source).SelectMany(i => i.Members).ToList();
        return [.. Assumed.Select(a =>
        {
            if (members is null)
            {
                return new SignatureCheck(a.Member, a.Kind, a.Signature, a.CalledByB1, null, "NOT READ");
            }

            var named = members.Where(m => string.Equals(m.Name, a.Member, StringComparison.OrdinalIgnoreCase)).ToList();
            var asProperty = a.Kind is "get" or "put"
                ? named.Where(m => m.Kind == "var").Select(m => m with { Signature = m.Signature.Contains(a.Kind, StringComparison.Ordinal) ? VarAs(a.Kind, m) : m.Signature })
                : [];
            var candidates = named.Where(m => m.Kind == a.Kind).Concat(asProperty).ToList();
            if (candidates.Count == 0)
            {
                return new SignatureCheck(a.Member, a.Kind, a.Signature, a.CalledByB1,
                    named.Count == 0 ? null : string.Join("; ", named.Select(m => $"{m.Kind} {m.Signature}")), named.Count == 0 ? "NOT FOUND" : "DIFFERENT");
            }

            var match = candidates.FirstOrDefault(m => m.Signature == a.Signature);
            var shown = match ?? candidates[0];
            return new SignatureCheck(a.Member, a.Kind, a.Signature, a.CalledByB1,
                $"{shown.Name} {shown.Kind} {shown.Signature}   declared {shown.Declared}   DISPID {shown.MemberId}", match is null ? "DIFFERENT" : "MATCH");
        })];
    }

    // A dispinterface property declared as a variable: compared as its get or put.
    private static string VarAs(string kind, TypeLibMember variable)
    {
        var type = variable.Signature[(variable.Signature.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        return kind == "get" ? $"() -> {type}" : $"({type}) -> void";
    }

    private static B1Report Report(
        DateTimeOffset started, ProcessFacts facts, MxComponentComStatus status, IReadOnlyList<ComDetails> details, IReadOnlyList<string> products,
        TypeLibDescription? library, IReadOnlyList<StepResult> steps, IReadOnlyList<SignatureCheck> signatures, bool executed)
    {
        var summary = new List<string>();
        int exitCode;
        if (steps.Any(s => s.Status == StepStatus.TimedOut))
        {
            exitCode = 3;
            summary.Add("B1 INCOMPLETE / B1 未完成: a step did not return in time; the object's state is unknown. Not a pass.");
        }
        else if (!executed)
        {
            exitCode = 2;
            summary.Add("B1 NOT EXECUTED / B1 未执行: " + steps.First(s => s.Status == StepStatus.NotRun && s.Step.StartsWith('4')).Detail[9..]);
            summary.Add("This is not a pass. No Fake or simulated component substitutes for B1. / 不是通过，不能用 Fake 替代。");
        }
        else if (steps.Any(s => s.Status == StepStatus.Failed) || signatures.Any(s => s.Verdict != "MATCH"))
        {
            exitCode = 1;
            summary.Add("B1 EXECUTED WITH FAILURES OR DIFFERENCES / B1 已执行，有失败或差异: review each step and signature below.");
        }
        else
        {
            exitCode = 0;
            summary.Add("B1 steps executed without failure; declarations as the binding assumes. / B1 步骤已执行，无失败，签名与绑定假设一致。");
            summary.Add("Owner / independent review of this log is still required. / 仍需 Owner 与独立审查核对本日志。");
        }

        summary.Add("Not called: Open, SetDevice, GetDevice, Close. No Camera or PLC connection, no Utility change, nothing installed or registered, no real write.");
        summary.Add("Not answered by B1 (stage B2, isolated endpoint): whether a message loop is needed, Open/SetDevice/Close behaviour, clean-up after a failed Open.");
        return new(started, facts, status.Reason, status.ProgId, details, products, library, steps, signatures, executed, summary, exitCode);
    }
}
