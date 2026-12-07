using System.Drawing.Text;
using SmartTrack.ClientCore.Presentation;

namespace SmartTrack.Client.Ui;

/// <summary>
/// The R2.1 dark industrial look: colours, fonts and the colours of each status. Presentation only:
/// every status shown with these colours comes from ClientCore, and is always written out as text too.
/// </summary>
internal static class Theme
{
    public static readonly Color Bg = Hex(0x070B14);
    public static readonly Color Top = Hex(0x0A101C);
    public static readonly Color Panel = Hex(0x0E1726);
    public static readonly Color Panel2 = Hex(0x122036);
    public static readonly Color Well = Hex(0x0A1220);
    public static readonly Color Line = Hex(0x1E2C45);
    public static readonly Color Line2 = Hex(0x17233A);
    public static readonly Color Ink = Hex(0xE8EEF8);
    public static readonly Color Ink2 = Hex(0xA6B4CA);
    public static readonly Color Ink3 = Hex(0x8090A8);
    public static readonly Color Disabled = Hex(0x5A6A84);
    public static readonly Color Cyan = Hex(0x22D3EE);
    public static readonly Color Pass = Hex(0x22C55E);
    public static readonly Color Red = Hex(0xEF4444);
    public static readonly Color Amber = Hex(0xF5A524);
    public static readonly Color Fault = Hex(0xB26CFF);
    public static readonly Color Unconfirmed = Hex(0x94A3B8);
    public static readonly Color Blue = Hex(0x93C5FD);
    public static readonly Color FakeYellow = Hex(0xF5C518);

    // Message text on the dark pages (the old pages' dark red / dark green / system text, readable on the dark panels).
    public static readonly Color BadText = Hex(0xFF9B9B);
    public static readonly Color GoodText = Hex(0x6EE7A0);
    public static readonly Color WarnText = Hex(0xFDE3A7);
    public static readonly Color InfoText = Hex(0x7DE6F7);

    /// <summary>
    /// Font sizes are written for the 9 pt default font. At any real display scaling the default font stays 9 pt
    /// (Windows scales points), so this is 1; it follows the default font only when that is enlarged.
    /// </summary>
    private static readonly float FontScale = Control.DefaultFont.SizeInPoints / 9f;
    internal static readonly string HeadFamily = Installed("Bahnschrift") ? "Bahnschrift" : "Segoe UI";
    private static readonly string MonoFamily = Installed("Cascadia Mono") ? "Cascadia Mono" : "Consolas";
    private static readonly Dictionary<(string, float, FontStyle), Font> Fonts = [];

    public static Font Head(float points, FontStyle style = FontStyle.Regular) => Get(HeadFamily, points, style);

    /// <summary>
    /// A touch size in device pixels for a size in 96-dpi pixels: follows the display scaling (and an enlarged default
    /// font). Used instead of fixed pixel minimums, which the form scaling does not adjust.
    /// </summary>
    public static int Touch(Control control, int logical) => (int)Math.Ceiling(logical * Scale(control));

    /// <summary>
    /// Device pixels per 96-dpi pixel for this control: the real display scaling (DeviceDpi), times an enlarged default
    /// font. 3 at 300 %. Used for logical window sizes and runtime sizes.
    /// </summary>
    public static float Scale(Control control) => control.DeviceDpi / 96f * FontScale;

    public static Font Body(float points, FontStyle style = FontStyle.Regular) => Get("Segoe UI", points, style);

    /// <summary>The product name in the top bar: Segoe UI Semibold (Segoe UI Bold where it is missing).</summary>
    public static Font BrandFont(float points) => SemiboldFamily is { } family ? Get(family, points, FontStyle.Regular) : Get("Segoe UI", points, FontStyle.Bold);

    private static readonly string? SemiboldFamily = Installed("Segoe UI Semibold") ? "Segoe UI Semibold" : null;

    public static Font Mono(float points, FontStyle style = FontStyle.Regular) => Get(MonoFamily, points, style);

    public static Color Hex(int rgb) => Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);

    /// <summary>The accent of a result (bars, strip, word).</summary>
    public static Color Accent(ScanRowStatus status) => status switch
    {
        ScanRowStatus.Pass => Pass,
        ScanRowStatus.Red => Red,
        ScanRowStatus.NoRead => Amber,
        ScanRowStatus.Fault => Fault,
        ScanRowStatus.Unconfirmed => Unconfirmed,
        _ => Hex(0x475569),
    };

    /// <summary>Text, background and border of a result badge.</summary>
    public static (Color Fore, Color Back, Color Border) Badge(ScanRowStatus status) => status switch
    {
        ScanRowStatus.Pass => (Hex(0x4ADE80), Hex(0x0F2A1B), Hex(0x1F6B3C)),
        ScanRowStatus.Red => (Hex(0xFF8A8A), Hex(0x3A0F12), Hex(0x7F1D1D)),
        ScanRowStatus.NoRead => (Hex(0xFBBF24), Hex(0x2E2208), Hex(0x6B5310)),
        ScanRowStatus.Fault => (Hex(0xD4B0FF), Hex(0x24163D), Hex(0x5B3A92)),
        ScanRowStatus.Unconfirmed => (Hex(0xCBD5E1), Hex(0x141D2E), Hex(0x94A3B8)),
        _ => (Ink2, Panel2, Line),
    };

    /// <summary>Text, background and border of a dispatch badge. DISPATCHED is blue, never the PASS green.</summary>
    public static (Color Fore, Color Back, Color Border) Badge(DispatchBadgeKind kind) => kind switch
    {
        DispatchBadgeKind.Dispatched => (Blue, Hex(0x0D1A2E), Hex(0x1E3A5F)),
        DispatchBadgeKind.DispatchFailed => (Hex(0xFF9B9B), Hex(0x3A0F12), Hex(0x7F1D1D)),
        DispatchBadgeKind.Uncertain => (Hex(0xFBBF24), Hex(0x2E2208), Hex(0x78530F)),
        DispatchBadgeKind.NotCalled => (Hex(0xCBD5E1), Hex(0x141D2E), Hex(0x475569)),
        DispatchBadgeKind.NotDispatched => (Hex(0xCBD5E1), Hex(0x141D2E), Hex(0x475569)),
        _ => (Ink2, Panel2, Line),
    };

    /// <summary>Severity colours for banners, rail items and messages.</summary>
    public static (Color Fore, Color Back, Color Border) Tone(Tone tone) => tone switch
    {
        Ui.Tone.Bad => (Hex(0xFFC2C2), Hex(0x2A0B0E), Hex(0xB91C1C)),
        Ui.Tone.Warn => (Hex(0xFDE3A7), Hex(0x2E2208), Hex(0xA16207)),
        Ui.Tone.Good => (Hex(0x6EE7A0), Hex(0x0F2A1B), Hex(0x1F6B3C)),
        Ui.Tone.Info => (Hex(0x7DE6F7), Hex(0x0B2530), Hex(0x1F6F86)),
        _ => (Ink2, Well, Line2),
    };

    public static Color Dot(Tone tone) => tone switch
    {
        Ui.Tone.Bad => Red,
        Ui.Tone.Warn => Amber,
        Ui.Tone.Good => Pass,
        Ui.Tone.Info => Cyan,
        _ => Hex(0x64748B),
    };

    /// <summary>
    /// A grid painted off screen and shown at once: drawn straight to the screen, cell by cell, a full grid on a 4K screen
    /// took over half a second to appear. DataGridView keeps the switch protected.
    /// </summary>
    public static void DoubleBuffer(DataGridView grid) =>
        typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(grid, true);

    /// <summary>Native scroll bars (and list headers) in the Windows dark style, where Windows offers it.</summary>
    public static void DarkScrollBars(Control control)
    {
        void Apply()
        {
            try
            {
                _ = SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
            }
            catch (EntryPointNotFoundException)
            {
                // An older Windows: the light scroll bars stay.
            }
        }

        if (control.IsHandleCreated)
        {
            Apply();
        }

        control.HandleCreated += (_, _) => Apply();
    }

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    private static Font Get(string family, float points, FontStyle style)
    {
        var key = (family, points, style);
        lock (Fonts)
        {
            if (!Fonts.TryGetValue(key, out var font))
            {
                // Kept for the life of the process: shared by many controls, never disposed by one of them.
                font = new Font(family, points * FontScale, style);
                Fonts[key] = font;
            }

            return font;
        }
    }

    private static bool Installed(string family)
    {
        using var fonts = new InstalledFontCollection();
        return fonts.Families.Any(f => string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>How serious a status is. Neutral is used for "nothing to report" and for configuration facts.</summary>
internal enum Tone
{
    Neutral,
    Info,
    Good,
    Warn,
    Bad,
}
