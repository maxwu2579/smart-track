using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Logging;

/// <summary>Explicit display-only allowlist. Never serializes configuration, options or environment wholesale.</summary>
public sealed class DiagnosticsSnapshot
{
    public static readonly IReadOnlyList<string> AllowedKeys = Array.AsReadOnly(new[]
    {
        "Version", "Snapshot", "StateDirectory", "Camera.Mode", "Camera.Host", "Camera.Port",
        "Camera.StartupApproved", "Camera.LiveView", "ImagePreview.Folder", "ImagePreview.Match",
        "ImagePreview.NumberField", "ImagePreview.MatchTimeoutMilliseconds", "PLC.Mode", "PLC.LogicalStationNumber",
        "PLC.RejectDevice", "PLC.Signal", "PLC.PulseMilliseconds", "PLC.StartupApproved", "PLC.EngineeringRecord", "PLC.EngineeringConfirmed",
        "PLC.RejectTimeWindowMilliseconds", "PLC.Interlock", "Backend.Address", "Backend.LastCheck",
    });

    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public List<string> Faults { get; } = new();
    public List<string> Notes { get; } = new();

    public void Camera(CameraOptions options, CameraOptions? previewOptions = null)
    {
        Values["Camera.Mode"] = options.Mode;
        Values["Camera.Host"] = options.Host;
        Values["Camera.Port"] = options.Port.ToString(CultureInfo.InvariantCulture);
        Values["Camera.StartupApproved"] = options.RealDeviceConnectionApproved.ToString();
        var preview = previewOptions ?? options;
        Values["Camera.LiveView"] = NovaLiveViewAddress.Resolve(preview.LiveView.Url, options.Host)?.AbsoluteUri ?? "not configured";
        Values["ImagePreview.Folder"] = preview.ImagePreview.Folder;
        Values["ImagePreview.Match"] = preview.ImagePreview.Match;
        Values["ImagePreview.NumberField"] = preview.ImagePreview.NumberField;
        Values["ImagePreview.MatchTimeoutMilliseconds"] = preview.ImagePreview.MatchTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture);
    }

    public void Plc(PlcOptions options)
    {
        Values["PLC.Mode"] = options.Mode;
        Values["PLC.LogicalStationNumber"] = options.LogicalStationNumber.ToString(CultureInfo.InvariantCulture);
        Values["PLC.RejectDevice"] = options.RejectDevice;
        Values["PLC.Signal"] = options.RejectSignalBehaviour;
        Values["PLC.PulseMilliseconds"] = options.RejectPulseMilliseconds.ToString(CultureInfo.InvariantCulture);
        Values["PLC.StartupApproved"] = options.RealDeviceWriteApproved.ToString();
        Values["PLC.EngineeringConfirmed"] = options.FieldInterfaceConfirmed.ToString();
        Values["PLC.RejectTimeWindowMilliseconds"] = options.RejectTimeWindowMilliseconds.ToString(CultureInfo.InvariantCulture);
    }

    public string Summary(DateTimeOffset now, IEnumerable<string> notes)
    {
        var text = new StringBuilder();
        text.AppendLine($"Generated local: {now.ToLocalTime():O}");
        text.AppendLine($"Generated UTC: {now.UtcDateTime:O}");
        text.AppendLine($"Computer: {Environment.MachineName}");
        text.AppendLine($"OS: {Environment.OSVersion.VersionString}");
        text.AppendLine($"Collector process: {(Environment.Is64BitProcess ? 64 : 32)} bit");
        foreach (var key in AllowedKeys)
        {
            var value = Values.GetValueOrDefault(key, "unknown / unavailable");
            // URLs have no query, fragment or user information in a diagnostic summary.
            if (key is "Camera.LiveView" or "Backend.Address" && Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                value = uri.GetLeftPart(UriPartial.Path);
                value = DiagnosticsRedactor.Redact(value);
            }
            if (DiagnosticsRedactor.Sensitive(value))
            {
                value = "***";
            }
            text.AppendLine($"{key}: {value.ReplaceLineEndings(" ")}");
        }
        text.AppendLine("Recent faults (at most 50; no device or backend query performed):");
        foreach (var fault in Faults.TakeLast(50))
        {
            text.AppendLine(fault.ReplaceLineEndings(" "));
        }
        text.AppendLine("Network adapters (IPv4 / subnet mask):");
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var address in adapter.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    text.AppendLine($"{adapter.Name}: {address.Address} / {address.IPv4Mask}");
                }
            }
        }
        catch
        {
            text.AppendLine("Adapter information unavailable.");
        }
        text.AppendLine("Skipped / omitted / collection notes:");
        foreach (var note in notes)
        {
            text.AppendLine(note);
        }
        return DiagnosticsRedactor.Redact(text.ToString());
    }
}
