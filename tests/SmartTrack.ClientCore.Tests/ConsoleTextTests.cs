using SmartTrack.ClientCore.Presentation;

namespace SmartTrack.ClientCore.Tests;

public class ConsoleTextTests
{
    [Fact]
    public void Alert_order_is_stable_within_severity_and_reject_groups()
    {
        var alerts = new[] { "DN", "Bad server", "Bad reject", "PLC", "PLC open", "Limits" };
        Assert.Equal(new[] { "Bad reject", "Bad server", "PLC", "PLC open", "DN", "Limits" },
            alerts.OrderBy(a => ConsoleText.AlertOrder(a.StartsWith("Bad"), a.StartsWith("PLC") || a.EndsWith("reject"))));
    }
}
