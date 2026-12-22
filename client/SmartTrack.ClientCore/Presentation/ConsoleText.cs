namespace SmartTrack.ClientCore.Presentation;

/// <summary>Display only. Never used to determine scan or PLC outcomes.</summary>
public static class ConsoleText
{
    public static (int Severity, int Category) AlertOrder(bool bad, bool reject) =>
        (bad ? 0 : 1, reject ? 0 : 1);

    public static string Reason(string code) => code switch
    {
        "PASS" => "Checks passed",
        "DUPLICATE" => "Duplicate barcode",
        "LOW_SCORE" => "Score below minimum",
        "COUNT_TOO_SHORT" => "Count too low",
        "NO_READ" => "Barcode not read",
        _ => code,
    };

    public static string Request(string code) => code switch
    {
        "DISPATCHED" => "Request sent",
        "DISPATCH_FAILED" => "Request failed",
        "OUTCOME_UNCERTAIN" => "PLC receipt unknown",
        "NOT_DISPATCHED" => "Request not sent",
        "SIMULATED" => "Simulation only",
        _ => "",
    };

    public static string WarningSummary(int shown, int total, bool more, string? error)
    {
        var text = $"{shown} shown · {total} total";
        if (more) text += " More available: tap Load more.";
        else if (shown < total) text += $" Count mismatch: {total} total, {shown} shown.";
        return error is null ? text : $"{text} Refresh failed. Showing older warnings. {error}";
    }
}
