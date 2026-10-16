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
    /// The ProgIDs looked for. Unconfirmed until checked against the installed SDK (P-16): a wrong
    /// name only makes MX Component look not installed, never enables a write.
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
/// The MX Component session factory of this build: it reports, from the COM registration only,
/// whether MX Component is installed for this process, and creates no session. The call binding
/// (creating the ActUtlType object and calling it) is added only after it is validated with the
/// installed SDK (P-16): its ProgID, apartment threading and return codes are not verifiable on a
/// PC without MX Component, so none is guessed. Every request is therefore refused before anything
/// is opened or written.
/// </summary>
public sealed class ComMxComponentSessionFactory(IComRegistrationSource registrations) : IMxComponentSessionFactory
{
    public MxComponentComStatus Probe() => MxComponentComProbe.Probe(registrations);

    public bool IsAvailable(out string unavailableReason)
    {
        unavailableReason = Explain(Probe());
        return false;
    }

    public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason)
    {
        unavailableReason = Explain(Probe());
        return null;
    }

    private static string Explain(MxComponentComStatus status) => status.Registered
        ? $"MX Component unavailable: {status.Reason[..^1]}, but its call binding is not enabled until it is validated"
          + " with the installed SDK (P-16)."
        : status.Reason;
}
