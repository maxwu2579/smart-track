using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

public enum ScannerProductSelectionKind
{
    Select,
    AlreadySelected,
    UnknownProduct,
    ConfirmSwitch,
    ConfirmUnlockAndSwitch,
    Running,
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

        if (isRunning || isStarting)
        {
            return new ScannerProductSelectionDecision(ScannerProductSelectionKind.Running, product);
        }

        var kind = currentProduct is null
            ? ScannerProductSelectionKind.Select
            : isBatchLocked
                ? ScannerProductSelectionKind.ConfirmUnlockAndSwitch
                : ScannerProductSelectionKind.ConfirmSwitch;
        return new ScannerProductSelectionDecision(kind, product);
    }
}
