using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

public class ProductDetailsTests
{
    private static readonly Guid Product = Guid.NewGuid();
    private static CustomFieldResponse Field(string name = "Brand", string value = "Old", bool enabled = true) => new()
    {
        Id = Guid.NewGuid(), FactoryId = Guid.NewGuid(), Scope = "PRODUCT", TargetId = Product,
        Name = name, Value = value, Enabled = enabled, VersionNumber = 1, CreatedAt = DateTimeOffset.UtcNow,
    };
    private static ProductDetailOperation Plan(CustomFieldResponse[] fields, string value) =>
        ProductDetails.Plan(fields, Product, ["Brand"], [value, ""])[0];

    [Fact] public void Creates_nonempty_trimmed_value() { var op = Plan([], " New "); Assert.Equal(ProductDetailAction.Create, op.Action); Assert.Equal("New", op.Value); }
    [Fact] public void Unchanged_enabled_value_does_nothing() => Assert.Equal(ProductDetailAction.None, Plan([Field()], "Old").Action);
    [Fact] public void Changed_value_is_updated() { var op = Plan([Field()], "New"); Assert.Equal(ProductDetailAction.Change, op.Action); Assert.True(op.Enabled); Assert.Equal("New", op.Value); }
    [Fact] public void Clearing_disables_and_preserves_value() { var op = Plan([Field()], " "); Assert.Equal(ProductDetailAction.Change, op.Action); Assert.False(op.Enabled); Assert.Equal("Old", op.Value); }
    [Fact] public void Disabled_field_is_reenabled() { var op = Plan([Field(enabled: false)], "Old"); Assert.Equal(ProductDetailAction.Change, op.Action); Assert.True(op.Enabled); }
    [Fact] public void Names_match_without_case_and_newest_wins()
    {
        var old = Field("BRAND") with { CreatedAt = DateTimeOffset.UnixEpoch };
        var newest = Field("brand", "New");
        Assert.Equal(ProductDetailAction.None, Plan([old, newest], "New").Action);
        Assert.Equal("New", ProductDetails.Read([old, newest], Product, ["Brand"])[0]);
    }
    private static EffectiveFieldResponse Effective(string name, string value) => new()
    {
        Name = name,
        Value = value,
        Scope = "PRODUCT",
        CustomFieldId = Guid.NewGuid(),
        Version = 1,
    };

    [Fact]
    public void Effective_summary_follows_definition_order_and_skips_empty_values()
    {
        var fields = new[]
        {
            Effective("PackSize", "12"),
            Effective("Type", " "),
            Effective("Model", "M1"),
            Effective("Brand", "Acme"),
            Effective("Other", "ignored"),
            Effective("Rating", ""),
        };

        Assert.Equal("PackSize: 12 · Model: M1 · Brand: Acme · Other: ignored", ProductDetails.FormatEffective(fields));
        Assert.Equal("", ProductDetails.FormatEffective([Effective("Brand", "")]));
    }

    [Fact]
    public void Effective_summary_matches_names_without_case()
    {
        var fields = new[] { Effective("pAcKsIzE", "6"), Effective("bRaNd", "Acme") };

        Assert.Equal("pAcKsIzE: 6 · bRaNd: Acme", ProductDetails.FormatEffective(fields));
    }
    private static ProductResponse TestProduct(string code) => new()
    {
        Id = Guid.NewGuid(),
        FactoryId = Guid.NewGuid(),
        Code = code,
        Name = code,
    };

    private static CustomFieldResponse Barcode(ProductResponse product, string value, bool enabled = true) =>
        Field("ProductBarcode", value, enabled) with { TargetId = product.Id, FactoryId = product.FactoryId };

    [Fact]
    public void Finds_product_by_barcode_before_product_code()
    {
        var product = TestProduct("PROD-A");
        var byCode = TestProduct("1234");
        var match = ProductDetails.MatchScannedCode("1234", [product, byCode], [Barcode(product, "1234")]);

        Assert.Equal(ProductBarcodeMatchKind.Found, match.Kind);
        Assert.Equal(product, match.Product);
    }

    [Fact]
    public void Same_barcode_on_two_products_is_a_conflict()
    {
        var first = TestProduct("A");
        var second = TestProduct("B");
        var match = ProductDetails.MatchScannedCode("1234", [first, second],
            [Barcode(first, "1234"), Barcode(second, "1234")]);

        Assert.Equal(ProductBarcodeMatchKind.Conflict, match.Kind);
        Assert.Null(match.Product);
    }

    [Fact]
    public void Disabled_barcode_is_not_matched()
    {
        var product = TestProduct("A");
        var match = ProductDetails.MatchScannedCode("1234", [product], [Barcode(product, "1234", enabled: false)]);

        Assert.Equal(ProductBarcodeMatchKind.NotFound, match.Kind);
    }

    [Fact]
    public void Falls_back_to_exact_product_code()
    {
        var product = TestProduct("AbCd");
        Assert.Equal(product, ProductDetails.MatchScannedCode("AbCd", [product], []).Product);
        Assert.Equal(ProductBarcodeMatchKind.NotFound, ProductDetails.MatchScannedCode("abcd", [product], []).Kind);
    }

    [Fact]
    public void Normalizes_duplicate_scans_but_preserves_normal_values()
    {
        Assert.Equal("123456", ProductDetails.NormalizeScannedCode(" 123456123456 "));
        Assert.Equal("123456", ProductDetails.NormalizeScannedCode(" 123456 "));
        Assert.Equal("abcabc", ProductDetails.NormalizeScannedCode("abcabc"));
    }

    [Fact]
    public void Effective_summary_excludes_product_barcode()
    {
        Assert.Equal("Brand: Acme", ProductDetails.FormatEffective(
            [Effective("ProductBarcode", "123456"), Effective("Brand", "Acme")]));
    }
    [Fact]
    public void Titles_are_deduplicated_ordered_and_exclude_barcode()
    {
        var product = TestProduct("P");
        var early = Field("Material") with { TargetId = product.Id, CreatedAt = DateTimeOffset.UnixEpoch };
        var later = Field("material") with { TargetId = product.Id, CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(2) };
        var middle = Field("Colour") with { TargetId = product.Id, CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(1) };
        Assert.Equal(["Material", "Colour"], ProductDetails.Titles([product], [later, middle, early, Barcode(product, "1234")]));
    }

    [Fact]
    public void Titles_only_include_current_factory_products()
    {
        var current = TestProduct("P");
        var outside = TestProduct("Q");
        Assert.Equal(["Local"], ProductDetails.Titles([current],
            [Field("Local") with { TargetId = current.Id }, Field("Other") with { TargetId = outside.Id }]));
    }

    [Fact]
    public void Disabled_fields_do_not_create_titles()
    {
        var product = TestProduct("P");
        Assert.Empty(ProductDetails.Titles([product], [Field("Hidden", enabled: false) with { TargetId = product.Id }]));
    }

    [Fact]
    public void Title_validation_checks_syntax_reserved_and_duplicates()
    {
        Assert.Null(ProductDetails.TitleError("产品_Grade-1", []));
        Assert.NotNull(ProductDetails.TitleError("has space", []));
        Assert.NotNull(ProductDetails.TitleError("barcode", []));
        Assert.NotNull(ProductDetails.TitleError("ProductBarcode", []));
        Assert.NotNull(ProductDetails.TitleError("material", ["Material"]));
    }

    [Fact]
    public void Effective_fields_keep_backend_order_and_names_without_barcode()
    {
        Assert.Equal("Colour: red · FactoryNote: X", ProductDetails.FormatEffective(
            [Effective("Colour", "red"), Effective("productbarcode", "1234"), Effective("FactoryNote", "X")]));
    }

    [Fact]
    public void Plan_supports_custom_titles_and_keeps_barcode_last()
    {
        var field = Field("Colour", "blue");
        var plan = ProductDetails.Plan([field], Product, ["Colour", "Material"], ["", "steel", "1234"]);
        Assert.Equal(ProductDetailAction.Change, plan[0].Action);
        Assert.False(plan[0].Enabled);
        Assert.Equal("blue", plan[0].Value);
        Assert.Equal(ProductDetailAction.Create, plan[1].Action);
        Assert.Equal("ProductBarcode", plan[2].Name);
        Assert.Equal(ProductDetailAction.Create, plan[2].Action);
    }
}
