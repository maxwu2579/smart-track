using System.Text.Json;

namespace SmartTrack.ClientCore.Logging;

/// <summary>Recovery entry: inspect a few public settings, without starting the host or decrypting credentials.</summary>
public static class DiagnosticsOffline
{
    public static string? PackageVersion(string installation)
    {
        string? result = null;
        ReadSettings(Path.Combine(installation, "manifest.json"), root =>
        {
            if (root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String)
            {
                result = version.GetString();
            }
        }, []);
        return result;
    }

    public static DiagnosticsSnapshot Read(string state, string installation)
    {
        var result = new DiagnosticsSnapshot();
        void ReadFile(string path, Action<JsonElement> read) => ReadSettings(path, read, result.Notes);
        result.Values["Snapshot"] = "Offline saved settings only; runtime state and approvals are unknown.";
        result.Values["StateDirectory"] = state;
        var camera = new Dictionary<string, string>
        {
            ["Mode"] = "Camera.Mode", ["Host"] = "Camera.Host", ["Port"] = "Camera.Port",
            ["LiveView:Url"] = "Camera.LiveView", ["ImagePreview:Folder"] = "ImagePreview.Folder",
            ["ImagePreview:Match"] = "ImagePreview.Match", ["ImagePreview:NumberField"] = "ImagePreview.NumberField",
            ["ImagePreview:MatchTimeoutMilliseconds"] = "ImagePreview.MatchTimeoutMilliseconds",
        };
        var plc = new Dictionary<string, string>
        {
            ["Mode"] = "PLC.Mode", ["LogicalStationNumber"] = "PLC.LogicalStationNumber",
            ["RejectDevice"] = "PLC.RejectDevice", ["RejectSignalBehaviour"] = "PLC.Signal",
            ["RejectPulseMilliseconds"] = "PLC.PulseMilliseconds",
            ["FieldInterfaceConfirmed"] = "PLC.EngineeringConfirmed",
            ["RejectTimeWindowMilliseconds"] = "PLC.RejectTimeWindowMilliseconds",
        };
        foreach (var name in new[] { "appsettings.json", "appsettings.Production.json" })
        {
            ReadFile(Path.Combine(installation, "client", name), root =>
            {
                Copy(root, "Camera", camera, result);
                Copy(root, "Plc", plc, result);
                Copy(root, "SmartTrack", new Dictionary<string, string> { ["ApiBaseUrl"] = "Backend.Address" }, result);
            });
        }
        ReadFile(Path.Combine(state, "camera-settings.json"), root => Copy(root, "", camera, result));
        ReadFile(Path.Combine(state, "plc-settings.json"), root => Copy(root, "", plc, result));
        ReadFile(Path.Combine(state, "plc-engineering.json"), root => Copy(root, "", plc, result));
        ReadFile(Path.Combine(state, "plc-reject-interlock.json"), root =>
        {
            if (root.TryGetProperty("Latched", out var latched) && latched.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result.Values["PLC.Interlock"] = $"saved Latched={latched.GetBoolean()}; runtime not checked";
            }
        });
        ReadFile(Path.Combine(Path.GetDirectoryName(state)!, "instance.json"), root =>
        {
            if (root.TryGetProperty("backend_port", out var port) && port.TryGetInt32(out var number) && number is >= 1 and <= 65535)
            {
                result.Values["Backend.Address"] = $"http://127.0.0.1:{number}";
            }
        });
        ReadFile(Path.Combine(installation, "manifest.json"), root =>
        {
            if (root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String)
            {
                result.Values["Version"] = version.GetString()!;
            }
        });
        return result;
    }

    private static void ReadSettings(string path, Action<JsonElement> read, List<string> notes)
    {
        try
        {
            if (!File.Exists(path))
            {
                notes.Add($"Settings {Path.GetFileName(path)}: not available; fields remain unknown.");
                return;
            }
            if (DiagnosticsCollector.IsPlainPath(path) && new FileInfo(path).Length <= 65536)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                read(document.RootElement);
            }
            else
            {
                notes.Add($"Settings {Path.GetFileName(path)}: linked, inaccessible or over 64 KB; skipped.");
            }
        }
        catch
        {
            // Missing or unreadable fields remain explicitly unknown; never print a JSON or exception body.
            notes.Add($"Settings {Path.GetFileName(path)}: unreadable; fields remain unknown.");
        }
    }

    private static void Copy(JsonElement root, string section, Dictionary<string, string> fields, DiagnosticsSnapshot target)
    {
        if (section.Length > 0 && !root.TryGetProperty(section, out root))
        {
            return;
        }
        foreach (var (source, destination) in fields)
        {
            var value = root;
            foreach (var key in source.Split(':'))
            {
                value = value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : default;
            }
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                target.Values[destination] = value.ToString();
            }
        }
    }
}
