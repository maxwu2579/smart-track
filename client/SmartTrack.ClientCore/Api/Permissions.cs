namespace SmartTrack.ClientCore.Api;

public sealed record FeatureDefinition(string Key, string Title, bool OperatorAllowed);

/// <summary>Presentation permissions. The backend enforces the same feature keys on every action.</summary>
public static class Permissions
{
    public static readonly IReadOnlyList<FeatureDefinition> Features = [
        new("history_export", "Export History", true), new("profiles", "Products and profiles", true),
        new("batches", "Batches", true), new("sap_mappings", "SAP mappings", true),
        new("export_templates", "Export templates", true), new("fixed_fields", "Fixed fields", true),
        new("diagnostics", "Diagnostics", true), new("camera", "Camera settings", false),
        new("plc", "PLC settings", false), new("accounts", "Accounts", false),
        new("audit", "Audit log", false), new("license", "License", false),
    ];

    public static bool Has(CurrentUser? user, string feature) => user is not null
        && Features.Any(item => item.Key == feature && (user.Role != UserRole.Operator || item.OperatorAllowed))
        && (user.Role == UserRole.Super || user.Features.Contains(feature, StringComparer.Ordinal));

    public static bool CanManagePermissions(CurrentUser? user) => user?.Role is UserRole.Super or UserRole.FactoryAdmin;
    public static bool CanChangeFactory(CurrentUser? user) => user?.Role is UserRole.Super or UserRole.FactoryAdmin;
    public static bool CanEditRole(CurrentUser? user, UserRole role) => role == UserRole.FactoryAdmin
        ? user?.Role == UserRole.Super : role == UserRole.Operator && CanManagePermissions(user);
    public static bool CanGrantOperator(CurrentUser? user, string feature, IReadOnlyList<string> admin) =>
        CanManagePermissions(user) && admin.Contains(feature, StringComparer.Ordinal)
        && Features.Any(item => item.Key == feature && item.OperatorAllowed);

    public static bool CanOpenPage(CurrentUser? user, string pageKey) => pageKey switch
    {
        "console" => true,
        "history" => user is not null,
        "permissions" => CanManagePermissions(user),
        "settings" => CanManagePermissions(user) || new[] { "camera", "plc", "fixed_fields", "diagnostics",
            "export_templates", "accounts", "audit", "license", "sap_mappings" }.Any(feature => Has(user, feature)),
        "production-data" => CanClearProductionData(user),
        "bench" => user?.Role != UserRole.Operator && Has(user, "diagnostics"),
        "system" => Has(user, "plc"),
        "fixed" => Has(user, "fixed_fields"),
        "export-templates" => Has(user, "export_templates"),
        "sap-mappings" => Has(user, "sap_mappings"),
        _ => Has(user, pageKey),
    };
    /// <summary>
    /// No business API (no station credential): nobody can log in. Console and the read-only
    /// Diagnostics stay open so support can still check the station and export its logs.
    /// </summary>
    public static bool CanOpenPageWithoutBusinessApi(string pageKey) => pageKey is "console" or "settings" or "diagnostics";
    public static bool CanOperateConsole(CurrentUser? user) => user is not null;
    public static bool CanExportHistory(CurrentUser? user) => Has(user, "history_export");
    public static bool CanClearProductionData(CurrentUser? user) => user?.Role == UserRole.Super;
}
