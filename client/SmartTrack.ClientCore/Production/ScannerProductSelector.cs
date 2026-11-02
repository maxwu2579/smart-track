using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

public enum ScannerProductSelectionKind
{
    Select,
    AlreadySelected,
    UnknownProduct,
    Locked,
}

public sealed record ScannerProductSelectionDecision(
    ScannerProductSelectionKind Kind,
    ProductResponse? Product = null);

/// <summary>Pure exact-code matching for keyboard-wedge scanner input.</summary>
public static class ScannerProductSelector
{
    public static ScannerProductSelectionDecision Decide(
        string code,
        IReadOnlyList<ProductResponse> products,
        ProductResponse? currentProduct,
        bool isRunning,
        bool isStarting,
        bool isBatchLocked)
    {
        var product = products.FirstOrDefault(candidate =>
            string.Equals(candidate.Code, code, StringComparison.Ordinal));

        if (product is null)
        {
            return new ScannerProductSelectionDecision(ScannerProductSelectionKind.UnknownProduct);
        }

        if (currentProduct?.Id == product.Id)
        {
            return new ScannerProductSelectionDecision(ScannerProductSelectionKind.AlreadySelected, product);
        }

        if (isRunning || isStarting || isBatchLocked)
        {
            return new ScannerProductSelectionDecision(ScannerProductSelectionKind.Locked, product);
        }

        return new ScannerProductSelectionDecision(ScannerProductSelectionKind.Select, product);
    }
}
