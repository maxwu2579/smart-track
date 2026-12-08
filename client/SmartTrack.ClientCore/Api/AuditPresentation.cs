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
        "role_features_changed" => "Role permissions changed",
        "password_changed" => "Password changed",
        "password_reset" => "Password reset",
        "setting_changed" => "Setting changed",
        "settings_changed" => "Settings changed",
        "production_started" => "Production started",
        "production_stopped" => "Production stopped",
        "product_switched" => "Product switched",
        "batch_created_by_carton" => "Batch created by carton scan",
        "sap_mappings_imported" => "SAP picklist imported",
        "sap_mappings_rejected" => "SAP picklist refused",
        "sap_mapping_changed" => "SAP mapping changed",
        "sap_mapping_deleted" => "SAP mapping deleted",
        "sap_export_written" => "Automatic export written",
        "sap_export_failed" => "Automatic export failed",
        "production_data_cleared" => "Production data cleared",
        "machine_command" => "Machine operated",
        "machine_write" => "Machine operated",
        _ => action,
    };

    /// <summary>The actions offered in the Audit log filter, in display order.</summary>
    public static readonly IReadOnlyList<string> FilterActions =
    [
        "login", "logout", "login_failed", "login_locked", "user_created", "user_updated", "password_changed",
        "password_reset", "setting_changed", "settings_changed", "production_started", "production_stopped", "product_switched",
        "batch_created_by_carton", "sap_mappings_imported", "sap_mappings_rejected", "sap_mapping_changed", "sap_mapping_deleted",
        "sap_export_written", "sap_export_failed", "production_data_cleared", "machine_write", "role_features_changed",
    ];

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
        if (entry.Action == "product_switched")
        {
            var parts = new List<string>();
            if (Text("from_product_code") is { Length: > 0 } from)
            {
                parts.Add("From " + from);
            }
            if (Text("to_product_code") is { Length: > 0 } to)
            {
                parts.Add("To " + to);
            }
            if (Text("batch_code") is { Length: > 0 } batch)
            {
                parts.Add("Batch " + batch);
            }
            if (details.TryGetValue("unlocked", out var unlocked)
                && unlocked.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                parts.Add(unlocked.GetBoolean() ? "Batch unlocked" : "Batch not unlocked");
            }
            return string.Join(" · ", parts);
        }
        string? Number(string key) => details.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number) ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        switch (entry.Action)
        {
            case "role_features_changed":
                string FeatureNames(string key) => details.TryGetValue(key, out var items) && items.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString())) : "";
                return $"{Text("role")} · Enabled {FeatureNames("enabled")} · Disabled {FeatureNames("disabled")}"
                    + $" · OP also disabled {FeatureNames("operator_disabled")}";
            case "batch_created_by_carton":
                return $"Batch {Text("batch_code")} · Product {Text("product_code")}";
            case "sap_mappings_imported":
                return $"{Text("file")} · {Number("rows")} rows";
            case "sap_mappings_rejected":
                var line = Number("line");
                return $"{Text("file")} · {Presentation.SapPresentation.PicklistErrorText(Text("error") ?? "")}"
                    + (line is null ? "" : $" (line {line})");
            case "sap_mapping_changed":
                return $"SAP {Text("sap_code")} · DN {Text("dn_number")}"
                    + (Text("previous_dn_number") is { Length: > 0 } previous ? $" (was {previous})" : " (new)");
            case "sap_mapping_deleted":
                return $"SAP {Text("sap_code")} · DN {Text("dn_number")}";
            case "sap_export_written":
                return Text("file") ?? "";
            case "sap_export_failed":
                return Presentation.SapPresentation.ErrorText(Text("error"));
            case "machine_command":
                return $"{Text("command")?.Replace('_', ' ')} · {(Text("result") == "done" ? "done" : "failed")}"
                    + (details.TryGetValue("simulated", out var simulatedCommand) && simulatedCommand.ValueKind == JsonValueKind.True ? " · simulated data" : "");
            case "machine_write":
                var operation = Text("operation") switch
                {
                    "press" => "pressed",
                    "on" => "turned ON",
                    "off" => "turned OFF",
                    "set" => "set to " + (Number("value") ?? "?"),
                    "reset" => "reset to 0",
                    "test_write" => "written " + (Number("value") ?? "?") + " (write test)",
                    "test_press" => "pressed (write test)",
                    "recipe" => "loaded recipe " + (Number("value") ?? "?"),
                    "lock" => "machine lock set to " + (Number("value") ?? "?") + " (licence)",
                    "hold" => "held (jog)",
                    "release" => "released (jog)",
                    var other => other ?? "",
                };
                return $"{Text("address")} {operation} · {(Text("result") == "done" ? "done" : "failed")}"
                    + (details.TryGetValue("simulated", out var simulatedWrite) && simulatedWrite.ValueKind == JsonValueKind.True ? " · simulated data" : "");
            case "production_data_cleared":
                var scans = Number("event_receipts") ?? "0";
                var parts = new List<string> { $"{scans} scans deleted" };
                if (details.TryGetValue("include_batches", out var batches) && batches.ValueKind == JsonValueKind.True)
                {
                    parts.Add($"{Number("batches") ?? "0"} batches");
                }
                if (details.TryGetValue("include_sap_mappings", out var mappings) && mappings.ValueKind == JsonValueKind.True)
                {
                    parts.Add($"{Number("sap_mappings") ?? "0"} SAP mappings");
                }
                parts.Add($"backup {Text("backup")}");
                return string.Join(" · ", parts);
        }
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
                "machine" => "Machine link",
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
