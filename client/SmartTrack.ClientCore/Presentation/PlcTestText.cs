namespace SmartTrack.ClientCore.Presentation;

/// <summary>Short operator text for why PLC Test is unavailable. The full technical reason stays under DETAILS.</summary>
public static class PlcTestText
{
    public static string Blocked(string reason) => reason switch
    {
        var r when r.Contains("mode", StringComparison.OrdinalIgnoreCase) => "Simulation mode. Restart with MX Component selected.",
        var r when r.Contains("approval", StringComparison.OrdinalIgnoreCase) => "Real PLC writes are not approved for this start.",
        var r when r.Contains("readiness", StringComparison.OrdinalIgnoreCase) || r.Contains("FieldInterface", StringComparison.OrdinalIgnoreCase) => "PLC engineer readiness is not recorded.",
        var r when r.Contains("interlock", StringComparison.OrdinalIgnoreCase) => "Reject interlock is latched. Check and resume on the Console.",
        var r when r.Contains("production", StringComparison.OrdinalIgnoreCase) || r.Contains("scan", StringComparison.OrdinalIgnoreCase) => "Stop production and wait for scans to finish.",
        var r when r.Contains("not installed", StringComparison.OrdinalIgnoreCase) || r.Contains("unavailable", StringComparison.OrdinalIgnoreCase) => "MX Component is not available. See DETAILS.",
        var r when r.Contains("progress", StringComparison.OrdinalIgnoreCase) || r.Contains("running", StringComparison.OrdinalIgnoreCase) || r.Contains("call", StringComparison.OrdinalIgnoreCase) => "A PLC call is in progress. Wait for it to end.",
        _ => "A condition is not met. See DETAILS.",
    };
}
