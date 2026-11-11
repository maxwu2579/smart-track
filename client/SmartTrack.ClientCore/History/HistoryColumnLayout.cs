namespace SmartTrack.ClientCore.History;

/// <summary>
/// Column widths of the History list (Phase 1.1G-M3-2), designed at 96 dpi and scaled to the
/// list's actual DPI. Scaling uses the control's DeviceDpi because, in this per-monitor DPI-aware
/// client, a font-scaled view reports AutoScaleDimensions equal to CurrentAutoScaleDimensions
/// after it has scaled, so their ratio is 1 and cannot scale columns added later.
/// </summary>
public static class HistoryColumnLayout
{
    /// <summary>Design widths (96 dpi) of the core columns, in the order of <see cref="HistoryPresentation.CoreHeaders"/>.</summary>
    public static readonly IReadOnlyList<int> CoreDesignWidths = [165, 165, 70, 90, 80, 150, 90, 90, 100, 100, 75, 170, 200, 110, 70, 130, 220, 95];

    /// <summary>A CAMERA: / FIXED: column (header and value).</summary>
    public const int FieldDesignWidth = 130;

    /// <summary>The source-labelled Fields / Other fields column.</summary>
    public const int AggregateDesignWidth = 380;

    public const int DesignDpi = 96;

    /// <summary>A design width at <paramref name="deviceDpi"/>; a missing DPI counts as the design DPI.</summary>
    public static int Scaled(int designWidth, int deviceDpi)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(designWidth);
        var dpi = deviceDpi > 0 ? deviceDpi : DesignDpi;
        return (int)Math.Round(designWidth * (double)dpi / DesignDpi, MidpointRounding.AwayFromZero);
    }
}
