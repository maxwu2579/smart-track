using System.Text.Json;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Api;

/// <summary>Safe presentation of recognized audit details and changed setting names.</summary>
public static class AuditPresentation
{
    public static string ActionText(string action) => action switch
    {
        "login" => "Logged in",
        "logout" => "Logged out",
        "login_failed" => "Login failed",
        "login_locked" => "Login refused (account locked)",
        "user_created" => "Account created",
        "user_updated" => "Account changed",
        "password_changed" => "Password changed",
        "password_reset" => "Password reset",
        "setting_changed" => "Setting changed",
        "settings_changed" => "Settings changed",
        "production_started" => "Production started",
        "production_stopped" => "Production stopped",
        _ => action,
    };

    public static string UserText(AuditEntry entry) => string.IsNullOrEmpty(entry.ActorUsername) ? "—" : entry.ActorUsername;
    public static string TargetText(AuditEntry entry) => entry.TargetUsername ?? "";

    public static string Details(AuditEntry entry)
    {
        var details = entry.Details;
        if (details is null)
        {
            return "";
        }
        string? Text(string key) => details.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (entry.Action.StartsWith("production_", StringComparison.Ordinal))
        {
            var parts = new List<string>();
            if (Text("product_code") is { Length: > 0 } product)
            {
                parts.Add("Product " + product);
            }
            if (Text("batch_code") is { Length: > 0 } batch)
            {
                parts.Add("Batch " + batch);
            }
            if (details.TryGetValue("session", out var session) && session.ValueKind == JsonValueKind.Number
                && session.TryGetInt32(out var number))
            {
                parts.Add("Session " + number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return string.Join(" · ", parts);
        }
        if (entry.Action == "settings_changed")
        {
            var area = Text("area") switch
            {
                "camera" => "Camera",
                "plc" => "PLC",
                "plc_engineering" => "PLC engineering",
                "image_preview" => "Image preview",
                _ => null,
            };
            var fields = Text("fields");
            if (area is null)
            {
                return "";
            }
            return string.IsNullOrEmpty(fields) ? area : area + ": " + string.Join(", ", fields.Split(','));
        }
        if (entry.Action == "setting_changed" && Text("setting") == "record_operator"
            && details.TryGetValue("enabled", out var enabled)
            && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return "Record the logged-in operator with scans: " + (enabled.GetBoolean() ? "on" : "off");
        }
        if (entry.Action == "user_updated" && details.TryGetValue("fields", out var changed)
            && changed.ValueKind == JsonValueKind.Array)
        {
            var names = changed.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()).Where(item => !string.IsNullOrEmpty(item));
            var text = string.Join(", ", names);
            return text.Length == 0 ? "" : "Changed: " + text;
        }
        return "";
    }

    public static IReadOnlyList<string> ChangedFields(CameraConnectionSettings? old, CameraConnectionSettings current)
    {
        var names = new List<string>();
        if (old is null ? !string.IsNullOrEmpty(current.Mode) : old.Mode != current.Mode)
        {
            names.Add(nameof(current.Mode));
        }
        if (old is null ? !string.IsNullOrEmpty(current.Host) : old.Host != current.Host)
        {
            names.Add(nameof(current.Host));
        }
        if (old is null ? current.Port is not null : old.Port != current.Port)
        {
            names.Add(nameof(current.Port));
        }
        return names;
    }

    public static IReadOnlyList<string> ChangedFields(PlcFieldSettings? old, PlcFieldSettings current)
    {
        var names = new List<string>();
        if (old is null ? !string.IsNullOrEmpty(current.Mode) : old.Mode != current.Mode)
        {
            names.Add(nameof(current.Mode));
        }
        if (old is null ? current.LogicalStationNumber is not null : old.LogicalStationNumber != current.LogicalStationNumber)
        {
            names.Add(nameof(current.LogicalStationNumber));
        }
        if (old is null ? !string.IsNullOrEmpty(current.RejectDevice) : old.RejectDevice != current.RejectDevice)
        {
            names.Add(nameof(current.RejectDevice));
        }
        if (old is null ? !string.IsNullOrEmpty(current.RejectSignalBehaviour) : old.RejectSignalBehaviour != current.RejectSignalBehaviour)
        {
            names.Add(nameof(current.RejectSignalBehaviour));
        }
        if (old is null || old.RejectPulseMilliseconds != current.RejectPulseMilliseconds)
        {
            names.Add(nameof(current.RejectPulseMilliseconds));
        }
        return names;
    }
}
