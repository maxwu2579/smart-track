using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;
using Xunit;

namespace SmartTrack.ClientCore.Tests;

public sealed class ProductChangeLogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);

    private static CustomFieldVersionResponse Field(Guid id, int version, string name, string value, bool enabled, int minutes) => new()
    {
        CustomFieldId = id, VersionNumber = version, Name = name, Value = value, Enabled = enabled, CreatedAt = T0.AddMinutes(minutes),
    };

    private static BarcodeProfileVersionResponse Limits(int version, decimal score, int count, int minutes) => new()
    {
        Id = Guid.NewGuid(), ProductId = Guid.Empty, VersionNumber = version, MinCameraScore = score, ExpectedCameraCount = count,
        CreatedAt = T0.AddMinutes(minutes),
    };

    [Fact]
    public void Every_stored_version_becomes_one_line_newest_first_with_old_and_new_values()
    {
        var spec = Guid.NewGuid();
        var barcode = Guid.NewGuid();
        var log = ProductChangeLog.Build(
            [
                [Field(spec, 1, "Spec", "A100", true, 1), Field(spec, 2, "Spec", "A200", true, 5), Field(spec, 3, "Size", "A200", true, 6),
                 Field(spec, 4, "Size", "A200", false, 7)],
                [Field(barcode, 1, ProductDetails.BarcodeName, "690123", true, 2)],
            ],
            [Limits(1, 30, 6, 0), Limits(2, 40, 6, 8), Limits(3, 40, 6, 9)]);

        Assert.Equal(
            [
                "Limits version 3: saved with the same values",
                "Limits version 2: Minimum score 30 → 40",
                "Size: removed (was \"A200\")",
                "Title renamed: Spec → Size",
                "Spec: \"A100\" → \"A200\"",
                "Product barcode: set to \"690123\"",
                "Spec: set to \"A100\"",
                "Limits version 1: Minimum score 30, Expected count 6",
            ],
            log.Select(change => change.What));
    }

    [Fact]
    public void A_title_used_again_after_removal_and_an_empty_value_are_written_out()
    {
        var id = Guid.NewGuid();
        var log = ProductChangeLog.Build(
            [[Field(id, 1, "Colour", "", true, 1), Field(id, 2, "Colour", "", false, 2), Field(id, 3, "Colour", "Red", true, 3)]], []);

        Assert.Equal(["Colour: set to \"Red\"", "Colour: removed (was (empty))", "Colour: set to (empty)"], log.Select(change => change.What));
    }
}
