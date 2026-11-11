namespace SmartTrack.ClientCore.Api;

/// <summary>Presentation permissions for the current user; backend checks still apply.</summary>
public static class Permissions
{
    public static bool CanOpenPage(CurrentUser? user, string pageKey) => pageKey switch
    {
        "console" => true,
        "history" => user is not null,
        "profiles" or "batches" or "settings" or "camera" or "system" or "fixed" or "diagnostics"
            or "export-templates" or "accounts" or "audit" or "license" or "bench" or "sap-mappings" => CanEditConfiguration(user),
        "production-data" => CanClearProductionData(user),
        _ => false,
    };

    public static bool CanOperateConsole(CurrentUser? user) => user is not null;

    public static bool CanExportHistory(CurrentUser? user) => user is not null
        && (CanEditConfiguration(user) || (user.Role == UserRole.Operator && user.CanExportHistory));

    public static bool CanEditConfiguration(CurrentUser? user) => user?.Role is UserRole.Super or UserRole.FactoryAdmin;

    /// <summary>Clearing a Factory's production data (scans, optionally Batches and SAP mappings): SUPER only.</summary>
    public static bool CanClearProductionData(CurrentUser? user) => user?.Role is UserRole.Super;
}
