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

    [Theory]
    [InlineData("PASS", "Checks passed")]
    [InlineData("NO_READ", "Barcode not read")]
    [InlineData("DUPLICATE", "Duplicate barcode")]
    [InlineData("LOW_SCORE", "Score below minimum")]
    [InlineData("COUNT_TOO_SHORT", "Count too low")]
    [InlineData("NEW_REASON", "NEW_REASON")]
    public void Reason_preserves_unknown_codes(string code, string expected) =>
        Assert.Equal(expected, ConsoleText.Reason(code));
}
