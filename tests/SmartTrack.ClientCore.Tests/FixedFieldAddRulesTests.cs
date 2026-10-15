using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The Add Fixed Field rules of the Fixed Fields tab (Phase 1.1G-M3-0, correction of
/// the M2 P2: after a Scope change and a valid target choice, Add stayed disabled, and
/// the previous Scope's target id was kept). The window wires these rules to its Scope,
/// target, name and value controls; the real-window check is in the UI driver.
/// </summary>
public class FixedFieldAddRulesTests
{
    private static readonly Guid Factory = Guid.Parse("f0000000-0000-4000-8000-000000000001");
    private static readonly Guid ProductA = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid ProductB = Guid.Parse("a0000000-0000-4000-8000-000000000002");
    private static readonly Guid Batch1 = Guid.Parse("b0000000-0000-4000-8000-000000000001");

    private static readonly Guid[] FactoryTargets = [Factory];
    private static readonly Guid[] ProductTargets = [ProductA, ProductB];
    private static readonly Guid[] BatchTargets = [Batch1];

    [Fact]
    public void Factory_then_Product_then_Batch_never_keeps_the_previous_scopes_target()
    {
        // FACTORY: the only target is chosen.
        var target = FixedFieldAddRules.TargetAfterChange(FactoryTargets, previous: null);
        Assert.Equal(Factory, target);

        // PRODUCT: the Factory id is not offered; two Products, so none is chosen for the operator.
        target = FixedFieldAddRules.TargetAfterChange(ProductTargets, target);
        Assert.Null(target);
        Assert.False(FixedFieldAddRules.CanAdd(true, "PRODUCT", target, ProductTargets, "Brand", "MOTUL"));
        Assert.False(FixedFieldAddRules.CanAdd(true, "PRODUCT", Factory, ProductTargets, "Brand", "MOTUL"));

        // The operator chooses P-B: Add becomes available at once.
        target = ProductB;
        Assert.True(FixedFieldAddRules.CanAdd(true, "PRODUCT", target, ProductTargets, "Brand", "MOTUL"));

        // BATCH: P-B is not offered; the only Batch is chosen.
        target = FixedFieldAddRules.TargetAfterChange(BatchTargets, target);
        Assert.Equal(Batch1, target);
        Assert.True(FixedFieldAddRules.CanAdd(true, "BATCH", target, BatchTargets, "Line", "A"));
    }

    [Fact]
    public void A_target_still_offered_after_a_list_change_stays_selected()
    {
        Assert.Equal(ProductB, FixedFieldAddRules.TargetAfterChange(ProductTargets, ProductB));
        Assert.Equal(ProductA, FixedFieldAddRules.TargetAfterChange([ProductA], ProductA));
    }

    [Fact]
    public void A_removed_or_unavailable_target_is_dropped_and_Add_is_unavailable()
    {
        // P-B disappeared (another Factory selected, or the list read again without it).
        Assert.Null(FixedFieldAddRules.TargetAfterChange([ProductA, Guid.NewGuid()], ProductB));
        Assert.False(FixedFieldAddRules.CanAdd(true, "PRODUCT", ProductB, [ProductA], "Brand", "MOTUL"));
        // Nothing offered at all (no Batch yet).
        Assert.Null(FixedFieldAddRules.TargetAfterChange([], Batch1));
        Assert.False(FixedFieldAddRules.CanAdd(true, "BATCH", Batch1, [], "Line", "A"));
    }

    [Theory]
    [InlineData("", "MOTUL")]
    [InlineData("   ", "MOTUL")]
    [InlineData(null, "MOTUL")]
    [InlineData("Brand", "")]
    [InlineData("Brand", " ")]
    [InlineData("Brand", null)]
    public void Add_needs_a_name_and_a_value(string? name, string? value) =>
        Assert.False(FixedFieldAddRules.CanAdd(true, "PRODUCT", ProductA, ProductTargets, name, value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("product")]
    [InlineData("GLOBAL")]
    public void Add_needs_a_known_scope(string? scope) =>
        Assert.False(FixedFieldAddRules.CanAdd(true, scope, ProductA, ProductTargets, "Brand", "MOTUL"));

    [Fact]
    public void While_the_window_cannot_edit_Add_is_unavailable_whatever_the_inputs()
    {
        // Not editable: production running in this window (D9), no Factory, or an operation in progress.
        Assert.False(FixedFieldAddRules.CanAdd(false, "FACTORY", Factory, FactoryTargets, "Country", "Malaysia"));
        Assert.True(FixedFieldAddRules.CanAdd(true, "FACTORY", Factory, FactoryTargets, "Country", "Malaysia"));
    }

    [Fact]
    public void The_scopes_offered_are_exactly_the_backends_three()
    {
        Assert.Equal(["FACTORY", "PRODUCT", "BATCH"], FixedFieldAddRules.Scopes);
    }
}
