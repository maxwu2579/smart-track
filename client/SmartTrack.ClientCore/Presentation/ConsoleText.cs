namespace SmartTrack.ClientCore.Presentation;

/// <summary>Display only. Never used to determine scan or PLC outcomes.</summary>
public static class ConsoleText
{
    public static (int Severity, int Category) AlertOrder(bool bad, bool reject) =>
        (bad ? 0 : 1, reject ? 0 : 1);
}
