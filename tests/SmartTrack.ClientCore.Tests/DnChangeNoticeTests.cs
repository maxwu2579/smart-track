using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

public sealed class DnChangeNoticeTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 21, 6, 32, 0, TimeSpan.Zero);

    [Fact]
    public void The_same_dn_and_customer_say_nothing()
    {
        Assert.Null(DnChangeNotice.Describe("S26082000008", "HIGH N", "S26082000008", "HIGH N", At));
        Assert.Null(DnChangeNotice.Describe(null, null, null, null, At));
    }

    [Fact]
    public void A_new_dn_names_the_old_and_the_new_one_and_the_time()
    {
        var text = DnChangeNotice.Describe("S26082000008", "HIGH N", "S26082000015", "HIGH N", At)!;
        Assert.Contains("DN S26082000008 → S26082000015 · HIGH N.", text);
        Assert.StartsWith(At.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), text);
        Assert.Contains("recorded with the new DN", text);
    }

    [Fact]
    public void Another_customer_a_first_dn_and_a_removed_dn_are_each_said()
    {
        Assert.Contains("DN S1 → S2 · A → B.", DnChangeNotice.Describe("S1", "A", "S2", "B", At));
        Assert.Contains("DN S1, customer changed · A → B.", DnChangeNotice.Describe("S1", "A", "S1", "B", At));
        Assert.Contains("NO DN → S1 · A.", DnChangeNotice.Describe(null, null, "S1", "A", At));
        Assert.Contains("no longer has a DN (was S1)", DnChangeNotice.Describe("S1", "A", null, null, At));
    }
}
