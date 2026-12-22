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
}
