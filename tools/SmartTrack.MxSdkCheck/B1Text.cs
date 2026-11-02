using System.Globalization;
using System.Text;

namespace SmartTrack.MxSdkCheck;

/// <summary>The human-readable B1 log.</summary>
internal static class B1Text
{
    public static string Render(B1Report report)
    {
        var text = new StringBuilder();
        void Line(string value = "") => text.Append(value).Append("\r\n");

        Line("Smart Track V2 - MX Component B1 offline SDK check / B1 离线 SDK 核验");
        Line($"Started {report.StartedAt:yyyy-MM-dd HH:mm:ss zzz} on {report.Process.Machine}; tool {typeof(B1Text).Assembly.GetName().Version}");
        Line("Allowed: bitness, COM registration, version, type library, create on STA, ActLogicalStationNumber = 1 set/read, release on STA.");
        Line("Never:   Open, SetDevice, GetDevice, Close; Camera or PLC connection; Utility change; install/register; real write.");
        Line();
        Line("== Steps");
        foreach (var step in report.Steps)
        {
            Line(string.Create(CultureInfo.InvariantCulture, $"[{step.Status,-8}] {step.Step,-34} {step.Milliseconds,9:0.0} ms  {step.Detail}"));
            if (step.Error is not null)
            {
                Line($"           exception: {step.Error}");
            }
        }

        Line();
        Line("== COM registration (read-only)");
        Line($"Client's ProgID choice: {report.ProgId ?? "none"} - {report.ComStatus}");
        foreach (var details in report.Registrations)
        {
            foreach (var view in details.Views)
            {
                Line($"{details.ProgId} [{view.View}]: CLSID {view.Clsid ?? "-"}, CurVer {view.CurVer ?? "-"}, ProgID {view.ClassProgId ?? "-"}, "
                    + $"VersionIndependentProgID {view.VersionIndependentProgId ?? "-"}, Version {view.ClassVersion ?? "-"}, Control {(view.MarkedAsControl ? "yes" : "no")}");
                if (view.Clsid is null)
                {
                    continue;
                }

                Line($"    InprocServer32 {view.InprocServer ?? "-"} (ThreadingModel {view.ThreadingModel ?? "-"}); LocalServer32 {view.LocalServer ?? "-"}; TypeLib {view.TypeLibId ?? "-"}");
                foreach (var library in view.TypeLibs)
                {
                    Line($"    type library {library.Version} \"{library.Name}\": win32 {library.Win32Path ?? "-"}; win64 {library.Win64Path ?? "-"}");
                }

                if (view.Server is { } server)
                {
                    Line(server.Exists
                        ? $"    server file {server.Path}: FileVersion {server.FileVersion}, ProductVersion {server.ProductVersion}, {server.ProductName}, {server.Company}, {server.Length} bytes, SHA-256 {server.Sha256}"
                        : $"    server file {server.Path}: NOT FOUND");
                }
            }
        }

        Line($"Installed products (MX Component / MELSOFT): {(report.InstalledProducts.Count == 0 ? "none found" : string.Join("; ", report.InstalledProducts))}");
        Line();
        Line("== Type library: declarations compared, never called");
        if (report.TypeLibrary is { } read)
        {
            Line($"{read.Path}: {read.LibraryName} {read.LibraryVersion} {read.LibraryGuid}; class {read.ClassName ?? "not found"}{(read.ClassIsControl ? " (ActiveX control)" : string.Empty)}");
            foreach (var face in read.Interfaces)
            {
                Line($"  {face.Name} {face.Guid} [{face.TypeKind}{(face.Dual ? ", dual" : string.Empty)}{(face.Default ? ", default" : string.Empty)}{(face.Source ? ", source" : string.Empty)}]: {face.Members.Count} members");
                foreach (var member in face.Members)
                {
                    Line($"      {member.Kind,-6} {member.Name} {member.Signature}   declared {member.Declared}   DISPID {member.MemberId}");
                }
            }
        }
        else
        {
            Line("not read (see step 3).");
        }

        Line();
        Line("== Signatures assumed by the binding");
        foreach (var check in report.Signatures)
        {
            Line($"[{check.Verdict,-9}] {check.Member} {check.Kind} assumed {check.Assumed}{(check.CalledByB1 ? " (used by B1)" : " (never called by B1)")}");
            if (check.Found is not null)
            {
                Line($"            found {check.Found}");
            }
        }

        Line();
        Line("== Summary");
        foreach (var line in report.Summary)
        {
            Line(line);
        }

        return text.ToString();
    }
}
