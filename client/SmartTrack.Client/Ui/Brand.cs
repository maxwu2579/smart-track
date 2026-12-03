using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;

namespace SmartTrack.Client.Ui;

/// <summary>
/// The AuraPlex pictures and the release name. The pictures are embedded in the client (Assets\splash.jpg: the start
/// screen, its progress bar left empty for the client to fill; Assets\logo-mark.png: the triangle for the top bar).
/// Without them the client still starts: the start screen shows the name only and the top bar keeps its text mark.
/// </summary>
internal static class Brand
{
    public const string Product = "SMART TRACK V2";

    /// <summary>A new copy each time: a GDI+ picture is never drawn by two threads (the start screen has its own).</summary>
    public static Bitmap? LoadSplash() => Load("splash.jpg");

    public static Bitmap? LoadMark() => Load("logo-mark.png");

    /// <summary>The release name the installer was built as (for example 0.11.1-nl), without the source revision.</summary>
    public static string Version
    {
        get
        {
            var assembly = typeof(Brand).Assembly;
            var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString(3) ?? "";
            var plus = text.IndexOf('+');
            return plus >= 0 ? text[..plus] : text;
        }
    }

    private static Bitmap? Load(string name)
    {
        try
        {
            using var stream = typeof(Brand).Assembly.GetManifestResourceStream("SmartTrack.Client.Assets." + name);
            if (stream is null)
            {
                return null;
            }

            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }
        catch (ArgumentException)
        {
            return null; // Not a readable picture: the text mark is used instead.
        }
    }

    /// <summary>Draws a picture into a box, keeping its proportions, centred, with an opacity of 0 to 1.</summary>
    public static void DrawFitted(Graphics g, Image image, RectangleF box, float opacity = 1f)
    {
        var scale = Math.Min(box.Width / image.Width, box.Height / image.Height);
        var w = image.Width * scale;
        var h = image.Height * scale;
        var target = new RectangleF(box.X + ((box.Width - w) / 2), box.Y + ((box.Height - h) / 2), w, h);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (opacity >= 1f)
        {
            g.DrawImage(image, target);
            return;
        }

        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix { Matrix33 = Math.Clamp(opacity, 0f, 1f) });
        g.DrawImage(image, [target.Location, new PointF(target.Right, target.Top), new PointF(target.Left, target.Bottom)],
            new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, attributes);
    }
}

/// <summary>
/// The top bar's left corner: the company mark, the product name ("Smart Track"), then a smaller grey suffix ("V2")
/// on the same baseline. Text only when no mark is embedded.
/// </summary>
internal sealed class BrandLabel : Label
{
    private const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    private readonly Bitmap? _mark = Brand.LoadMark();
    private string _suffix = "";
    private Font _suffixFont = Theme.Body(10f);

    public BrandLabel()
    {
        AutoSize = true;
        UseMnemonic = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    public bool HasMark => _mark is not null;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color SuffixColor { get; set; } = Theme.Ink3;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Suffix
    {
        get => _suffix;
        set
        {
            _suffix = value;
            Relayout();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Font SuffixFont
    {
        get => _suffixFont;
        set
        {
            _suffixFont = value;
            Relayout();
        }
    }

    private void Relayout()
    {
        if (AutoSize)
        {
            Size = GetPreferredSize(Size.Empty);
        }

        Parent?.PerformLayout(this, nameof(Suffix));
        Invalidate();
    }

    /// <summary>The mark is a little taller than a line of the name.</summary>
    private Size MarkSize
    {
        get
        {
            if (_mark is null)
            {
                return Size.Empty;
            }

            var h = (int)Math.Round(Font.Height * 1.15f);
            return new Size((int)Math.Round(h * (float)_mark.Width / _mark.Height), h);
        }
    }

    private int MarkGap => _mark is null ? 0 : (int)Math.Round(Font.Height * 0.45f);

    private int SuffixGap => _suffix.Length == 0 ? 0 : Math.Max(2, Font.Height / 6);

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font, Size.Empty, Flags);
        var suffix = _suffix.Length == 0 ? Size.Empty : TextRenderer.MeasureText(_suffix, _suffixFont, Size.Empty, Flags);
        var mark = MarkSize;
        return new Size(mark.Width + MarkGap + text.Width + SuffixGap + suffix.Width + Padding.Horizontal,
            Math.Max(mark.Height, text.Height) + Padding.Vertical);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Top);
        var x = Padding.Left;
        if (_mark is not null)
        {
            var m = MarkSize;
            Brand.DrawFitted(g, _mark, new RectangleF(x, (Height - m.Height) / 2f, m.Width, m.Height));
            x += m.Width + MarkGap;
        }

        var text = TextRenderer.MeasureText(g, Text, Font, Size.Empty, Flags);
        var top = (Height - text.Height) / 2;
        TextRenderer.DrawText(g, Text, Font, new Point(x, top), ForeColor, Flags);
        if (_suffix.Length > 0)
        {
            // Same baseline as the name.
            var baseline = top + Ascent(Font);
            TextRenderer.DrawText(g, _suffix, _suffixFont, new Point(x + text.Width + SuffixGap, baseline - Ascent(_suffixFont)), SuffixColor, Flags);
        }
    }

    private static int Ascent(Font font) => (int)Math.Round(
        font.Height * (float)font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetLineSpacing(font.Style));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mark?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// The user manuals installed with the program: {app}\manual, next to {app}\client. The installer copies them from
/// docs\说明书 (packaging\same_machine\build.py uses the same file names).
/// </summary>
internal static class UserManual
{
    public static readonly (string Title, string File)[] Files =
    [
        ("中文说明书", "Smart Track V2 使用说明.pdf"),
        ("English manual", "Smart Track V2 User Manual.pdf"),
    ];

    public static string PathOf(string file) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "manual", file));
}
