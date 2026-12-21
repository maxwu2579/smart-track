using System.Globalization;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

/// <summary>One change of a Product: when, and what (old and new value).</summary>
public sealed record ProductChange(DateTimeOffset At, string What);

/// <summary>
/// The change history of one Product, made from what the backend already keeps and never rewrites: every version of
/// its fixed fields (the titles' values and the Product barcode) and every version of its limits. Nothing here can be
/// skipped by changing a Product another way: each change the backend accepts is a new stored version. The backend does
/// not record who made a change (this edition has no accounts), so neither does this.
/// </summary>
public static class ProductChangeLog
{
    public static IReadOnlyList<ProductChange> Build(
        IEnumerable<IReadOnlyList<CustomFieldVersionResponse>> fieldHistories,
        IReadOnlyList<BarcodeProfileVersionResponse> limits)
    {
        var changes = new List<ProductChange>();
        foreach (var history in fieldHistories)
        {
            CustomFieldVersionResponse? previous = null;
            foreach (var version in history.OrderBy(v => v.VersionNumber))
            {
                if (Describe(previous, version) is { Length: > 0 } what)
                {
                    changes.Add(new ProductChange(version.CreatedAt, what));
                }

                previous = version;
            }
        }

        BarcodeProfileVersionResponse? before = null;
        foreach (var version in limits.OrderBy(v => v.VersionNumber))
        {
            changes.Add(new ProductChange(version.CreatedAt, Describe(before, version)));
            before = version;
        }

        return [.. changes.OrderByDescending(change => change.At)];
    }

    public static string Label(string name) =>
        string.Equals(name, ProductDetails.BarcodeName, StringComparison.OrdinalIgnoreCase) ? ProductDetails.BarcodeLabel : name;

    private static string Shown(string value) => value.Length == 0 ? "(empty)" : $"\"{value}\"";

    private static string Describe(CustomFieldVersionResponse? previous, CustomFieldVersionResponse version)
    {
        var label = Label(version.Name);
        if (previous is null)
        {
            return version.Enabled ? $"{label}: set to {Shown(version.Value)}" : $"{label}: added, not in use";
        }

        var parts = new List<string>();
        if (!string.Equals(previous.Name, version.Name, StringComparison.Ordinal))
        {
            parts.Add($"Title renamed: {Label(previous.Name)} → {label}");
        }

        if (previous.Enabled && !version.Enabled)
        {
            parts.Add($"{label}: removed (was {Shown(previous.Value)})");
        }
        else if (!previous.Enabled && version.Enabled)
        {
            parts.Add($"{label}: set to {Shown(version.Value)}");
        }
        else if (!string.Equals(previous.Value, version.Value, StringComparison.Ordinal))
        {
            parts.Add($"{label}: {Shown(previous.Value)} → {Shown(version.Value)}");
        }

        return string.Join("; ", parts);
    }

    private static string Describe(BarcodeProfileVersionResponse? before, BarcodeProfileVersionResponse version)
    {
        static string Score(decimal value) => value.ToString(CultureInfo.InvariantCulture);
        var number = version.VersionNumber.ToString(CultureInfo.InvariantCulture);
        if (before is null)
        {
            return $"Limits version {number}: Minimum score {Score(version.MinCameraScore)}, "
                + $"Expected count {version.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)}";
        }

        var parts = new List<string>();
        if (before.MinCameraScore != version.MinCameraScore)
        {
            parts.Add($"Minimum score {Score(before.MinCameraScore)} → {Score(version.MinCameraScore)}");
        }

        if (before.ExpectedCameraCount != version.ExpectedCameraCount)
        {
            parts.Add($"Expected count {before.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)} → "
                + version.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture));
        }

        return $"Limits version {number}: " + (parts.Count == 0 ? "saved with the same values" : string.Join("; ", parts));
    }
}
