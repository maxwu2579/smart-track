using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

public enum ProductDetailAction { None, Create, Change }
public sealed record ProductDetailOperation(string Name, string Label, string Value, bool Enabled, CustomFieldResponse? Field, ProductDetailAction Action);

public enum ProductBarcodeMatchKind
{
    Found,
    Conflict,
    NotFound,
}

public sealed record ProductBarcodeMatch(ProductBarcodeMatchKind Kind, ProductResponse? Product = null);

public static class ProductDetails
{
    public const string BarcodeName = "ProductBarcode";
    public const string BarcodeLabel = "Product barcode";
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "timestamp", "captured", "factory", "product", "batch", "barcode", "ocr", "score", "count", "result", "reasons",
        BarcodeName,
    };

    // CreatedAt identifies the newest field; Id breaks ties deterministically.
    private static CustomFieldResponse? Find(IEnumerable<CustomFieldResponse> fields, Guid productId, string name) =>
        fields.Where(f => f.Scope == "PRODUCT" && f.TargetId == productId && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).FirstOrDefault();

    public static string[] Titles(IEnumerable<ProductResponse> products, IEnumerable<CustomFieldResponse> fields)
    {
        var ids = products.Select(product => product.Id).ToHashSet();
        return fields.Where(field => field.Scope == "PRODUCT" && field.Enabled && ids.Contains(field.TargetId)
                && !string.Equals(field.Name, BarcodeName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(field => field.CreatedAt).ThenBy(field => field.Id)
            .DistinctBy(field => field.Name, StringComparer.OrdinalIgnoreCase)
            .Select(field => field.Name).ToArray();
    }

    public static string? TitleError(string name, IEnumerable<string> existing)
    {
        var normalized = name.Normalize(System.Text.NormalizationForm.FormC);
        static bool Letter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'
            or >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff';
        if (normalized.Length is < 1 or > 32 || !Letter(normalized[0])
            || normalized.Skip(1).Any(c => !Letter(c) && !(c is >= '0' and <= '9') && c is not ('_' or '.' or '-')))
        {
            return "Use 1–32 characters: start with a letter or Chinese character; then use letters, digits, Chinese characters, _, . or -.";
        }
        if (ReservedNames.Contains(normalized))
        {
            return "This title is reserved.";
        }
        if (existing.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return "This title already exists.";
        }
        return null;
    }

    public static string[] Read(IEnumerable<CustomFieldResponse> fields, Guid productId, IReadOnlyList<string> titles) =>
        titles.Append(BarcodeName).Select(name => Find(fields, productId, name) is { Enabled: true } field ? field.Value : "").ToArray();

    /// <summary>Shows effective fields in backend order without the Product barcode.</summary>
    public static string FormatEffective(IEnumerable<EffectiveFieldResponse> fields) =>
        string.Join(" · ", fields.Where(field => !string.Equals(field.Name, BarcodeName, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(field.Value))
            .Select(field => $"{field.Name}: {field.Value}"));

    /// <summary>Trims input and removes exactly one repeated copy of a scanner value.</summary>
    public static string NormalizeScannedCode(string text)
    {
        var value = text.Trim();
        var half = value.Length / 2;
        if (value.Length % 2 == 0 && half >= 4
            && value.AsSpan(0, half).SequenceEqual(value.AsSpan(half)))
        {
            return value[..half];
        }

        return value;
    }

    /// <summary>Matches enabled product barcodes first, then falls back to the exact Product code.</summary>
    public static ProductBarcodeMatch MatchScannedCode(
        string code, IReadOnlyList<ProductResponse> products, IEnumerable<CustomFieldResponse> fields)
    {
        var matches = fields.Where(field => field.Scope == "PRODUCT" && field.Enabled
                && string.Equals(field.Name, "ProductBarcode", StringComparison.OrdinalIgnoreCase)
                && string.Equals(field.Value, code, StringComparison.Ordinal))
            .Select(field => field.TargetId)
            .ToHashSet();
        var matchedProducts = products.Where(product => matches.Contains(product.Id)).ToArray();
        if (matchedProducts.Length > 1)
        {
            return new ProductBarcodeMatch(ProductBarcodeMatchKind.Conflict);
        }
        if (matchedProducts.Length == 1)
        {
            return new ProductBarcodeMatch(ProductBarcodeMatchKind.Found, matchedProducts[0]);
        }

        var byCode = products.FirstOrDefault(product => string.Equals(product.Code, code, StringComparison.Ordinal));
        return byCode is null
            ? new ProductBarcodeMatch(ProductBarcodeMatchKind.NotFound)
            : new ProductBarcodeMatch(ProductBarcodeMatchKind.Found, byCode);
    }

    public static ProductDetailOperation[] Plan(
        IEnumerable<CustomFieldResponse> fields, Guid productId, IReadOnlyList<string> titles, IReadOnlyList<string> values)
    {
        var names = titles.Append(BarcodeName).ToArray();
        if (values.Count != names.Length)
        {
            throw new ArgumentException($"{names.Length} values are required.", nameof(values));
        }
        return names.Select((name, index) =>
        {
            var field = Find(fields, productId, name);
            var value = values[index].Trim();
            var action = field is null ? (value.Length == 0 ? ProductDetailAction.None : ProductDetailAction.Create)
                : value.Length == 0 ? (field.Enabled ? ProductDetailAction.Change : ProductDetailAction.None)
                : field.Enabled && field.Value == value ? ProductDetailAction.None : ProductDetailAction.Change;
            return new ProductDetailOperation(name, name == BarcodeName ? BarcodeLabel : name,
                value.Length == 0 && field is not null ? field.Value : value, value.Length != 0, field, action);
        }).ToArray();
    }
}
