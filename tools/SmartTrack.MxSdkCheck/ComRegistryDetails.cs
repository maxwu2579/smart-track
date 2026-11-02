using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace SmartTrack.MxSdkCheck;

/// <summary>A server or type library file: its version resource and hash. Read as a file; never loaded.</summary>
internal sealed record FileFacts(
    string Path, bool Exists, string? FileVersion, string? ProductVersion, string? ProductName, string? Company, long? Length, string? Sha256);

/// <summary>One registered version of a type library.</summary>
internal sealed record TypeLibFacts(string Version, string? Name, string? Win32Path, string? Win64Path);

/// <summary>A ProgID's registration as one registry view (32-bit or 64-bit processes) sees it.</summary>
internal sealed record ViewDetails(
    string View,
    string? Clsid,
    string? CurVer,
    string? ClassProgId,
    string? VersionIndependentProgId,
    string? ClassVersion,
    bool MarkedAsControl,
    string? InprocServer,
    string? ThreadingModel,
    string? LocalServer,
    string? TypeLibId,
    IReadOnlyList<TypeLibFacts> TypeLibs,
    FileFacts? Server);

internal sealed record ComDetails(string ProgId, IReadOnlyList<ViewDetails> Views);

/// <summary>
/// Read-only registry and file facts for B1. Opens keys read-only, never creates, writes or deletes a key or
/// value, never registers anything and never starts a process. File facts are read only for this process's
/// own view (a 32-bit process sees System32 redirected, so the other view's paths are shown, not read).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ComRegistryDetails
{
    public static ComDetails Read(string progId) => new(progId,
    [
        ReadView(progId, RegistryView.Registry32, readFiles: !Environment.Is64BitProcess),
        ReadView(progId, RegistryView.Registry64, readFiles: Environment.Is64BitProcess),
    ]);

    /// <summary>Installed products whose name mentions MX Component or MELSOFT (uninstall entries, both views).</summary>
    public static IReadOnlyList<string> InstalledProducts()
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.CurrentUser, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Registry64),
        })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null)
            {
                continue;
            }

            foreach (var name in uninstall.GetSubKeyNames())
            {
                using var entry = uninstall.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is string display
                    && (display.Contains("MX Component", StringComparison.OrdinalIgnoreCase)
                        || display.Contains("MELSOFT", StringComparison.OrdinalIgnoreCase)))
                {
                    found.Add($"{display} | version {entry.GetValue("DisplayVersion") ?? "?"} | {entry.GetValue("Publisher") ?? "?"}");
                }
            }
        }

        return [.. found];
    }

    public static FileFacts File(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (!System.IO.File.Exists(expanded))
        {
            return new(expanded, false, null, null, null, null, null, null);
        }

        var version = FileVersionInfo.GetVersionInfo(expanded);
        using var stream = System.IO.File.OpenRead(expanded);
        return new(expanded, true, version.FileVersion, version.ProductVersion, version.ProductName, version.CompanyName,
            stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    private static ViewDetails ReadView(string progId, RegistryView view, bool readFiles)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
        var name = view == RegistryView.Registry32 ? "32-bit view" : "64-bit view";
        var clsid = Default(root, progId + @"\CLSID");
        var curVer = Default(root, progId + @"\CurVer");
        using var classKey = clsid is null ? null : root.OpenSubKey(@"CLSID\" + clsid);
        if (classKey is null)
        {
            return new(name, clsid, curVer, null, null, null, false, null, null, null, null, [], null);
        }

        using var inProcess = classKey.OpenSubKey("InprocServer32");
        using var local = classKey.OpenSubKey("LocalServer32");
        using var control = classKey.OpenSubKey("Control");
        var inprocPath = inProcess?.GetValue(null) as string;
        var localPath = local?.GetValue(null) as string;
        var libId = Default(classKey, "TypeLib");
        var serverPath = inprocPath ?? ExecutablePart(localPath);
        return new(
            name, clsid, curVer, Default(classKey, "ProgID"), Default(classKey, "VersionIndependentProgID"), Default(classKey, "Version"),
            control is not null, inprocPath, inProcess?.GetValue("ThreadingModel") as string, localPath, libId,
            libId is null ? [] : TypeLibs(root, libId),
            readFiles && serverPath is not null ? File(serverPath) : null);
    }

    private static IReadOnlyList<TypeLibFacts> TypeLibs(RegistryKey root, string libId)
    {
        using var lib = root.OpenSubKey(@"TypeLib\" + libId);
        if (lib is null)
        {
            return [];
        }

        var versions = new List<TypeLibFacts>();
        foreach (var version in lib.GetSubKeyNames())
        {
            using var versionKey = lib.OpenSubKey(version);
            if (versionKey is null)
            {
                continue;
            }

            string? win32 = null, win64 = null;
            foreach (var locale in versionKey.GetSubKeyNames().Where(IsLocale))
            {
                win32 ??= Default(versionKey, locale + @"\win32");
                win64 ??= Default(versionKey, locale + @"\win64");
            }

            versions.Add(new(version, versionKey.GetValue(null) as string, win32, win64));
        }

        return versions;
    }

    private static bool IsLocale(string name) => name.Length > 0 && name.All(Uri.IsHexDigit);

    private static string? Default(RegistryKey parent, string path)
    {
        using var key = parent.OpenSubKey(path);
        return key?.GetValue(null) as string is { Length: > 0 } value ? value : null;
    }

    // A LocalServer32 value may carry arguments: "C:\x\y.exe" /Automation.
    private static string? ExecutablePart(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : trimmed.Trim('"');
        }

        var exe = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? trimmed[..(exe + 4)] : trimmed;
    }
}
