using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

/// <summary>The 20-digit carton barcode: SAP code (6) + batch number (7) + 7 digits kept as they are (Leschaco).</summary>
public sealed record CartonCode(string SapCode, string BatchCode, string Extra);

public enum ScannedCodeKind
{
    /// <summary>Not a carton-style code: matched as a Product barcode or Product code, as before.</summary>
    Other,
    Carton,
    /// <summary>The 13-digit EAN product barcode at the top right of the label: the wrong barcode.</summary>
    Ean,
    /// <summary>Digits only, but not 20 of them (for example a cut-off scan of the carton barcode).</summary>
    WrongLength,
}

public enum CartonSelectionKind
{
    UnknownSap,
    /// <summary>The Product and the locked Batch are already the carton's: nothing to do.</summary>
    AlreadySelected,
    /// <summary>Nothing to ask: select the Product (if needed), then the carton's Batch, and lock it.</summary>
    Select,
    /// <summary>Another Product is selected (Batch not locked): ask before switching.</summary>
    ConfirmSwitch,
    /// <summary>A Batch is locked and the carton names another Product or Batch: ask before unlocking.</summary>
    ConfirmUnlockAndSwitch,
    /// <summary>Production is running and the carton names another Product or Batch: refuse.</summary>
    Running,
}

public sealed record CartonSelectionDecision(CartonSelectionKind Kind, ProductResponse? Product = null);

/// <summary>
/// Pure rules for a scanned carton barcode. Only used for a Factory whose Product codes are SAP codes (six digits),
/// and only when the scanned code matched no Product barcode or Product code exactly.
/// </summary>
public static class CartonBarcode
{
    public const int Length = 20;

    public static bool IsSapCode(string? value) => value is { Length: 6 } && value.All(char.IsAsciiDigit);

    /// <summary>True when the Factory's Product codes are SAP codes, so carton barcodes apply.</summary>
    public static bool FactoryUsesSapCodes(IEnumerable<ProductResponse> products) => products.Any(p => IsSapCode(p.Code));

    public static ScannedCodeKind Classify(string code, out CartonCode? carton)
    {
        carton = null;
        if (code.Length == 0 || !code.All(char.IsAsciiDigit))
        {
            return ScannedCodeKind.Other;
        }
        if (code.Length == Length)
        {
            carton = new CartonCode(code[..6], code[6..13], code[13..]);
            return ScannedCodeKind.Carton;
        }
        if (code.Length == 13)
        {
            return ScannedCodeKind.Ean;
        }
        // Six digits is a SAP / Product code typed or scanned on its own: matched as before.
        return code.Length > 6 ? ScannedCodeKind.WrongLength : ScannedCodeKind.Other;
    }

    public static CartonSelectionDecision Decide(
        CartonCode carton,
        IReadOnlyList<ProductResponse> products,
        ProductResponse? currentProduct,
        BatchResponse? currentBatch,
        bool isRunning,
        bool isStarting,
        bool isBatchLocked)
    {
        var product = products.FirstOrDefault(p => string.Equals(p.Code, carton.SapCode, StringComparison.Ordinal));
        if (product is null)
        {
            return new(CartonSelectionKind.UnknownSap);
        }

        var sameProduct = currentProduct?.Id == product.Id;
        var sameBatch = currentBatch is not null && string.Equals(currentBatch.Code, carton.BatchCode, StringComparison.Ordinal);
        if (sameProduct && sameBatch && (isBatchLocked || isRunning || isStarting))
        {
            return new(CartonSelectionKind.AlreadySelected, product);
        }
        if (isRunning || isStarting)
        {
            return new(CartonSelectionKind.Running, product);
        }
        if (isBatchLocked)
        {
            return new(CartonSelectionKind.ConfirmUnlockAndSwitch, product);
        }
        return currentProduct is null || sameProduct
            ? new(CartonSelectionKind.Select, product)
            : new(CartonSelectionKind.ConfirmSwitch, product);
    }
}
