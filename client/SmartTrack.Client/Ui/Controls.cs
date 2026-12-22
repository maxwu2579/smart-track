using System.ComponentModel;
using System.Drawing.Drawing2D;
using SmartTrack.ClientCore.Presentation;

namespace SmartTrack.Client.Ui;

internal enum ButtonKind
{
    Neutral,
    Primary,
    Start,
    Stop,
    Warn,
    Nav,
    Bench,
}

/// <summary>A flat button drawn in the theme, readable when disabled, with a keyboard focus cue.</summary>
internal sealed class DarkButton : Button
{
    private ButtonKind _kind;
    private int _touch = 44;
    private bool _selected;
    private bool _hover;
    private bool _down;

    public DarkButton(string text, ButtonKind kind = ButtonKind.Neutral, float points = 10f)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Text = text;
        _kind = kind;
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        Font = Theme.Head(points, FontStyle.Bold);
        Cursor = Cursors.Hand;
        Padding = new Padding(10, 0, 10, 0);
        ApplyTouch();
    }

    /// <summary>The minimum height in 96-dpi pixels (44 = the touch minimum); scaled with the display.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int TouchHeight
    {
        get => _touch;
        set { _touch = value; ApplyTouch(); }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTouch();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        _measured = null;
        base.OnDpiChangedAfterParent(e);
        ApplyTouch();
    }

    // The form's automatic scaling would multiply the touch minimum, which is already in device pixels, a second time.
    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        base.ScaleControl(factor, specified);
        ApplyTouch();
    }

    private void ApplyTouch()
    {
        var height = Theme.Touch(this, _touch);
        if (MinimumSize.Height != height)
        {
            MinimumSize = new Size(MinimumSize.Width, height);
        }

        // The height itself too: the form scaling multiplies it, and a table row takes a fixed-size button's own height.
        if (!AutoSize)
        {
            var wanted = Math.Max(height, GetPreferredSize(Size.Empty).Height);
            if (Height != wanted)
            {
                Height = wanted;
            }
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonKind Kind
    {
        get => _kind;
        set { _kind = value; Invalidate(); }
    }

    /// <summary>For navigation buttons: the page shown.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => _selected;
        set { _selected = value; Invalidate(); }
    }

    /// <summary>As wide as its text and padding (the stock button adds more), at least the touch height.</summary>
    public override Size GetPreferredSize(Size proposedSize)
    {
        // Measured once per text and font: a table asks a button its size many times in one layout (the MACHINE page's
        // first layout measured its buttons thousands of times, half a second).
        if (_measured is not { } known || known.Text != Text || !ReferenceEquals(known.Font, Font))
        {
            known = (Text, Font, TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix));
            _measured = known;
        }

        var text = known.Size;
        return new Size(text.Width + Padding.Horizontal + 4, Math.Max(text.Height + 12, MinimumSize.Height));
    }

    private (string Text, Font Font, Size Size)? _measured;

    protected override void OnFontChanged(EventArgs e)
    {
        _measured = null;
        base.OnFontChanged(e);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }

    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs mevent) { _down = true; Invalidate(); base.OnMouseDown(mevent); }

    protected override void OnMouseUp(MouseEventArgs mevent) { _down = false; Invalidate(); base.OnMouseUp(mevent); }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        if (!Enabled)
        {
            _hover = false;
            _down = false;
        }

        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        var (back, border, fore) = Colours();
        if (Enabled && _down)
        {
            back = ControlPaint.Dark(back, 0.08f);
        }
        else if (Enabled && _hover)
        {
            back = Blend(back, Color.White, 0.07f);
        }

        g.Clear(Parent?.BackColor ?? Theme.Bg);
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var fill = new SolidBrush(back))
        {
            g.FillRectangle(fill, r);
        }

        if (border != Color.Transparent)
        {
            var penWidth = Math.Max(1f, (float)Math.Round(Theme.Scale(this)));
            using var pen = new Pen(border, penWidth);
            if (!Enabled && _kind != ButtonKind.Nav)
            {
                pen.DashStyle = DashStyle.Dash;
            }

            var inset = (int)(penWidth / 2f);
            g.DrawRectangle(pen, inset, inset, Math.Max(1, Width - 1 - (inset * 2)), Math.Max(1, Height - 1 - (inset * 2)));
        }

        if (_kind == ButtonKind.Nav && _selected)
        {
            var bar = Math.Max(3, Height / 16);
            using var accent = new SolidBrush(Theme.Cyan);
            g.FillRectangle(accent, Padding.Left, Height - bar, Width - Padding.Horizontal, bar);
        }

        var text = Rectangle.FromLTRB(Padding.Left, 0, Width - Padding.Right, Height);
        TextRenderer.DrawText(g, Text, Font, text, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        if (Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4), fore, back);
        }
    }

    private (Color Back, Color Border, Color Fore) Colours()
    {
        if (!Enabled)
        {
            // Unified neutral disabled look (no green/red/cyan tint) with higher-contrast ink and dashed border.
            return _kind == ButtonKind.Nav
                ? (Theme.Top, Color.Transparent, Theme.Hex(0x7B8CA6))
                : (Theme.Hex(0x0E1626), Theme.Hex(0x334866), Theme.Hex(0x8A9BB5));
        }

        return _kind switch
        {
            ButtonKind.Primary => (Theme.Hex(0x0E7490), Theme.Cyan, Color.White),
            ButtonKind.Start => (Theme.Hex(0x15803D), Theme.Pass, Color.White),
            ButtonKind.Stop => (Theme.Hex(0xB91C1C), Theme.Red, Color.White),
            ButtonKind.Warn => (Theme.Hex(0x3A2A08), Theme.Hex(0xA16207), Theme.Hex(0xFDE68A)),
            ButtonKind.Bench => (Theme.Hex(0x221A04), Theme.Hex(0x6B5310), Theme.Hex(0xFBBF24)),
            ButtonKind.Nav => _selected ? (Theme.Hex(0x0B2230), Color.Transparent, Theme.Cyan) : (Theme.Top, Color.Transparent, Theme.Ink2),
            _ => (Theme.Panel2, Theme.Line, Theme.Ink),
        };
    }

    private static Color Blend(Color a, Color b, float t) =>
        Color.FromArgb((int)(a.R + ((b.R - a.R) * t)), (int)(a.G + ((b.G - a.G) * t)), (int)(a.B + ((b.B - a.B) * t)));
}

/// <summary>A drop-down list with touch-sized rows, drawn in the theme.</summary>
internal sealed class DarkCombo : ComboBox
{
    public DarkCombo()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        BackColor = Theme.Well;
        ForeColor = Theme.Ink;
        Font = Theme.Head(11f);
        IntegralHeight = false;
        MaxDropDownItems = 12;
        ItemHeight = RowHeight();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ItemHeight = RowHeight();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ItemHeight = RowHeight();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        ItemHeight = RowHeight();
    }

    // The wheel over a closed drop-down scrolls the column it is in; it never changes the selection by accident.
    protected override void WndProc(ref Message m)
    {
        const int WmMouseWheel = 0x020A;
        if (m.Msg == WmMouseWheel && !DroppedDown)
        {
            var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            for (var parent = Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is ScrollableControl { AutoScroll: true, VerticalScroll.Visible: true } scrollable)
                {
                    var step = Math.Max(1, scrollable.VerticalScroll.SmallChange) * 3;
                    var position = scrollable.AutoScrollPosition;
                    scrollable.AutoScrollPosition = new Point(-position.X, Math.Max(0, -position.Y - (Math.Sign(delta) * step)));
                    break;
                }
            }

            m.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref m);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        var edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
        var selected = !edit && (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(selected ? Theme.Panel2 : Enabled ? Theme.Well : Theme.Hex(0x0B1322)))
        {
            e.Graphics.FillRectangle(back, e.Bounds);
        }

        if (e.Index >= 0)
        {
            var text = Rectangle.FromLTRB(e.Bounds.Left + 8, e.Bounds.Top, e.Bounds.Right - 4, e.Bounds.Bottom);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, text, Enabled ? Theme.Ink : Theme.Ink2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    // Touch-sized: 44 logical px outer height (ComboBox adds 6 px chrome around ItemHeight) and about two text lines high.
    private int RowHeight() => Math.Max(Theme.Touch(this, 38), (int)(Font.Height * 2.2));
}

/// <summary>A titled panel: a header line (title left, note right) above its content.</summary>
internal sealed class Card : Panel
{
    private readonly Label _title;
    private readonly Label _note;

    public Card(string title)
    {
        BackColor = Theme.Panel;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Padding = new Padding(1);
        _title = new Label
        {
            Text = title.ToUpperInvariant(), AutoSize = true, Font = Theme.Head(9.5f, FontStyle.Bold), ForeColor = Theme.Ink2,
            Margin = new Padding(0), Anchor = AnchorStyles.Left,
        };
        // One line, cut with an ellipsis when narrow (never wrapped letter by letter).
        _note = new Label
        {
            AutoSize = false, Font = Theme.Body(9f), ForeColor = Theme.Ink3, Margin = new Padding(8, 0, 0, 0), Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true,
        };
        Header = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1,
            Padding = new Padding(12, 10, 12, 9), BackColor = Theme.Panel,
        };
        Header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Header.Controls.Add(_title, 0, 0);
        Header.Controls.Add(_note, 1, 0);
        Header.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line2);
            e.Graphics.DrawLine(pen, 0, Header.Height - 1, Header.Width, Header.Height - 1);
        };
        Controls.Add(Header);
    }

    public TableLayoutPanel Header { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Title { get => _title.Text; set => _title.Text = value.ToUpperInvariant(); }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Note { get => _note.Text; set => _note.Text = value; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color NoteColor { get => _note.ForeColor; set => _note.ForeColor = value; }

    /// <summary>Adds the body below the header, filling the rest of the card.</summary>
    public void SetBody(Control body)
    {
        body.Dock = DockStyle.Fill;
        Controls.Add(body);
        body.BringToFront();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.Line);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}

/// <summary>A small bordered badge: a status or a dispatch state, always as text.</summary>
internal sealed class Chip : Label
{
    private Color _back = Theme.Panel2;
    private Color _border = Theme.Line;

    public Chip(float points = 9f)
    {
        AutoSize = true;
        Font = Theme.Head(points, FontStyle.Bold);
        Padding = new Padding(7, 3, 7, 3);
        Margin = new Padding(0, 2, 6, 2);
        ForeColor = Theme.Ink2;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    public void Show(string text, (Color Fore, Color Back, Color Border) colours)
    {
        Text = text;
        ForeColor = colours.Fore;
        _back = colours.Back;
        _border = colours.Border;
        Visible = text.Length > 0;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Panel);
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var fill = new SolidBrush(_back))
        {
            e.Graphics.FillRectangle(fill, r);
        }

        using (var pen = new Pen(_border))
        {
            e.Graphics.DrawRectangle(pen, r);
        }

        // Wraps (never cut, never an ellipsis) when the chip is limited to a narrow width.
        TextRenderer.DrawText(e.Graphics, Text, Font, Rectangle.Inflate(ClientRectangle, -Padding.Left / 2, 0), ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak);
    }
}

/// <summary>A message line with a coloured left edge (neutral, warning, error).</summary>
internal sealed class NoteLabel : Label
{
    private Tone _tone;

    public NoteLabel(float points = 9.5f)
    {
        AutoSize = true;
        Font = Theme.Body(points);
        Padding = new Padding(10, 6, 8, 6);
        Margin = new Padding(0, 4, 0, 0);
        BackColor = Theme.Well;
        ForeColor = Theme.Ink2;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Tone Tone
    {
        get => _tone;
        set
        {
            _tone = value;
            ForeColor = value is Tone.Bad or Tone.Warn ? Theme.Tone(value).Fore : Theme.Ink2;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var edge = _tone switch { Tone.Bad => Theme.Red, Tone.Warn => Theme.Amber, Tone.Info => Theme.Cyan, Tone.Good => Theme.Pass, _ => Theme.Hex(0x2B3D5C) };
        using var brush = new SolidBrush(edge);
        e.Graphics.FillRectangle(brush, 0, 0, Math.Max(3, Padding.Left / 3), Height);
    }
}

/// <summary>The recent results of the session as coloured blocks, oldest left. Display only.</summary>
internal sealed class ResultStrip : Control
{
    private const int Slots = 60;
    private readonly List<ScanRowStatus> _results = [];

    public ResultStrip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Panel;
    }

    public void Add(ScanRowStatus status)
    {
        _results.Add(status);
        if (_results.Count > Slots)
        {
            _results.RemoveAt(0);
        }

        Invalidate();
    }

    public void Clear()
    {
        _results.Clear();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        var slots = Width < 700 ? 40 : Slots;
        var gap = Math.Max(2, Width / 400);
        var cell = (Width - (gap * (slots - 1))) / (float)slots;
        var shown = _results.Skip(Math.Max(0, _results.Count - slots)).ToList();
        for (var i = 0; i < slots; i++)
        {
            var index = i - (slots - shown.Count);
            var rect = new RectangleF(i * (cell + gap), 0, cell, Height - 1);
            if (index < 0)
            {
                using var empty = new SolidBrush(Theme.Hex(0x1A2438));
                g.FillRectangle(empty, rect);
                continue;
            }

            var status = shown[index];
            if (status == ScanRowStatus.Unconfirmed)
            {
                using var dashed = new Pen(Theme.Unconfirmed) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(dashed, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
            }
            else
            {
                using var fill = new SolidBrush(status == ScanRowStatus.Pass ? Theme.Hex(0x15803D) : Theme.Accent(status));
                g.FillRectangle(fill, rect);
            }
        }
    }
}

/// <summary>One session counter: label, total, and a note. Display only.</summary>
internal sealed class CounterCard : Control
{
    private readonly Color _accent;
    private readonly string _label;
    private readonly string _note;
    private int _value;

    public CounterCard(string label, Color accent, string note)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _label = label;
        _accent = accent;
        _note = note;
        BackColor = Theme.Panel;
        Margin = new Padding(0, 0, 10, 0);
        AccessibleName = label;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            if (_value != value)
            {
                _value = value;
                AccessibleDescription = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Invalidate();
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        var bar = Math.Max(3, Height / 20);
        using (var accent = new SolidBrush(_accent))
        {
            g.FillRectangle(accent, 0, 0, Width, bar);
        }

        using (var pen = new Pen(Theme.Line))
        {
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        var pad = Math.Max(8, Height / 9);
        // The label always fits: a smaller size on narrow cards (UNCONFIRMED stays readable).
        var small = Theme.Head(9f, FontStyle.Bold);
        foreach (var size in new[] { 9f, 8f, 7.5f, 7f })
        {
            small = Theme.Head(size, FontStyle.Bold);
            if (TextRenderer.MeasureText(g, _label, small).Width <= Width - (2 * Math.Max(8, Height / 9)))
            {
                break;
            }
        }

        var big = Theme.Head(Height > 80 ? 22f : 17f, FontStyle.Bold);
        var noteFont = Theme.Body(8.5f);
        var y = bar + (pad / 2);
        TextRenderer.DrawText(g, _label, small, new Point(pad, y), Theme.Ink3, TextFormatFlags.NoPrefix);
        y += small.Height;
        TextRenderer.DrawText(g, _value.ToString(System.Globalization.CultureInfo.InvariantCulture), big, new Point(pad - 2, y), Theme.Ink, TextFormatFlags.NoPrefix);
        y += big.Height;
        if (y + noteFont.Height <= Height - 2)
        {
            TextRenderer.DrawText(g, _note, noteFont, new Rectangle(pad, y, Width - (2 * pad), noteFont.Height), Theme.Ink3,
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
    }
}

/// <summary>The image preview area: a clearly marked placeholder. No image is captured, streamed or simulated.</summary>
internal sealed class PreviewPlaceholder : Control
{
    public PreviewPlaceholder()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Hex(0x0B1220);
        AccessibleName = "Image preview: unavailable, awaiting camera integration";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        using (var hatch = new HatchBrush(HatchStyle.WideDownwardDiagonal, Theme.Hex(0x0F1A2C), BackColor))
        {
            g.FillRectangle(hatch, ClientRectangle);
        }

        using (var pen = new Pen(Theme.Hex(0x33476B)) { DashStyle = DashStyle.Dash })
        {
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        var title = Theme.Head(12f, FontStyle.Bold);
        var sub = Theme.Head(9.5f, FontStyle.Bold);
        var lines = new (string Text, Font Font, Color Colour)[]
        {
            ("PREVIEW UNAVAILABLE", title, Theme.Hex(0xD4DCEA)),
            ("Awaiting camera integration", sub, Theme.Cyan),
        };
        var width = Math.Max(40, Width - 24);
        var heights = lines.Select(l => TextRenderer.MeasureText(g, l.Text, l.Font, new Size(width, 0), TextFormatFlags.WordBreak).Height).ToArray();
        var total = heights.Sum() + 8;
        var show = total <= Height - 8 ? lines.Length : 2;
        var y = Math.Max(4, (Height - heights.Take(show).Sum()) / 2);
        for (var i = 0; i < show; i++)
        {
            TextRenderer.DrawText(g, lines[i].Text, lines[i].Font, new Rectangle(12, y, width, heights[i]), lines[i].Colour,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            y += heights[i] + 4;
        }
    }
}

/// <summary>
/// A list of rows drawn in the theme. A row's <see cref="ListViewItem.Tag"/> may hold a <see cref="RowLook"/>:
/// its accent colour and, per column, a badge.
/// </summary>
internal sealed class DarkList : ListView
{
    private readonly int _lines;

    public DarkList(int lines = 1)
    {
        _lines = lines;
        View = View.Details;
        OwnerDraw = true;
        FullRowSelect = true;
        HideSelection = false;
        MultiSelect = false;
        ShowItemToolTips = true;
        HeaderStyle = ColumnHeaderStyle.Nonclickable;
        BorderStyle = BorderStyle.None;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        Font = Theme.Body(9.5f);
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        // Row height: a row image list is the only way a details ListView takes a taller row.
        SmallImageList = new ImageList { ImageSize = new Size(1, RowHeight()) };
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (SmallImageList is { } images)
        {
            images.ImageSize = new Size(1, RowHeight());
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SmallImageList?.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        using (var back = new SolidBrush(Theme.Hex(0x0F1A2C)))
        {
            e.Graphics.FillRectangle(back, e.Bounds);
        }

        using (var pen = new Pen(Theme.Line))
        {
            e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        }

        TextRenderer.DrawText(e.Graphics, e.Header?.Text?.ToUpperInvariant() ?? "", Theme.Head(8.5f, FontStyle.Bold),
            Rectangle.FromLTRB(e.Bounds.Left + 8, e.Bounds.Top, e.Bounds.Right - 4, e.Bounds.Bottom), Theme.Ink3,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void OnDrawItem(DrawListViewItemEventArgs e)
    {
        // Drawn per sub-item.
    }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null || e.SubItem is null)
        {
            return;
        }

        var g = e.Graphics;
        var look = e.Item.Tag as RowLook;
        var back = e.Item.Selected ? Theme.Hex(0x12304A) : (look?.Dimmed == true ? Theme.Hex(0x0B1320) : Theme.Panel);
        using (var fill = new SolidBrush(back))
        {
            g.FillRectangle(fill, e.Bounds);
        }

        using (var line = new Pen(Theme.Line2))
        {
            g.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        }

        var left = e.Bounds.Left + 8;
        if (e.ColumnIndex == 0 && look is not null)
        {
            using var accent = new SolidBrush(look.Accent);
            g.FillRectangle(accent, e.Bounds.Left, e.Bounds.Top, Math.Max(4, e.Bounds.Height / 10), e.Bounds.Height - 1);
            left += 6;
        }

        var text = e.SubItem.Text ?? "";
        var bounds = Rectangle.FromLTRB(left, e.Bounds.Top, e.Bounds.Right - 4, e.Bounds.Bottom);
        if (_lines > 1 && (e.ColumnIndex >= 2 || text.Contains('\n')))
        {
            if (look?.Badges is { } chips && chips.TryGetValue(e.ColumnIndex, out var colors) && text.Length > 0)
            {
                var rect = Rectangle.Inflate(bounds, -1, -3);
                if (!text.Contains('\n'))
                {
                    int height = Math.Min(rect.Height, Theme.Touch(this, 26));
                    rect = new Rectangle(rect.Left, rect.Top + (rect.Height - height) / 2, rect.Width, height);
                }
                using var fill = new SolidBrush(colors.Back);
                using var border = new Pen(colors.Border);
                g.FillRectangle(fill, rect);
                g.DrawRectangle(border, rect);
                DrawLines(g, Rectangle.Inflate(rect, -2, -1), text, colors.Fore, true);
            }
            else
            {
                DrawLines(g, bounds, text, look?.Colours?.GetValueOrDefault(e.ColumnIndex, Theme.Ink) ?? Theme.Ink, false);
            }
            return;
        }
        if (look?.Badges is { } badges && badges.TryGetValue(e.ColumnIndex, out var badge) && text.Length > 0)
        {
            var font = Theme.Head(8.5f, FontStyle.Bold);
            var size = TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            var chip = new Rectangle(bounds.Left, bounds.Top + ((bounds.Height - size.Height - 6) / 2), Math.Min(bounds.Width - 2, size.Width + 12), size.Height + 6);
            using (var fill = new SolidBrush(badge.Back))
            {
                g.FillRectangle(fill, chip);
            }

            using (var pen = new Pen(badge.Border))
            {
                g.DrawRectangle(pen, chip);
            }

            TextRenderer.DrawText(g, text, font, chip, badge.Fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            return;
        }

        var colour = look?.Colours is { } colours && colours.TryGetValue(e.ColumnIndex, out var c) ? c : look?.Dimmed == true ? Theme.Ink3 : Theme.Ink;
        var font2 = look?.Mono is { } mono && mono.Contains(e.ColumnIndex) ? Theme.Mono(9.5f) : Font;
        TextRenderer.DrawText(g, text, font2, bounds, colour,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (SmallImageList is { } images) images.ImageSize = new Size(1, RowHeight());
    }

    // Native ListView uses an image list to size rows (maximum 256 device pixels).
    private int RowHeight() => Math.Min(256, Theme.Touch(this, Math.Max(44, 18 * _lines + 6)));

    private static void DrawLines(Graphics g, Rectangle bounds, string text, Color color, bool bold)
    {
        var lines = text.Split('\n');
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter
            | TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter;
        var lineHeight = bounds.Height / lines.Length;
        var style = bold ? FontStyle.Bold : FontStyle.Regular;
        var height = Math.Min(lineHeight, (int)Math.Ceiling(18 * g.DpiY / 96 * Control.DefaultFont.SizeInPoints / 9));
        var y = bounds.Top + (bounds.Height - height * lines.Length) / 2;
        foreach (var line in lines)
        {
            var face = Theme.Head(9f, style);
            for (var size = 8.5f; size >= 6f; size -= .5f)
            {
                var measured = TextRenderer.MeasureText(g, line, face, Size.Empty, flags);
                if (measured.Width <= bounds.Width && measured.Height <= height) break;
                face = Theme.Head(size, style);
            }
            var ink = line is "SIMULATED" or "Simulation only" ? Theme.FakeYellow : color;
            TextRenderer.DrawText(g, line, face, new Rectangle(bounds.Left, y, bounds.Width, height), ink, flags);
            y += height;
        }
    }
}

/// <summary>How one row of a <see cref="DarkList"/> is drawn.</summary>
internal sealed record RowLook(Color Accent, bool Dimmed = false)
{
    public Dictionary<int, (Color Fore, Color Back, Color Border)>? Badges { get; init; }

    public Dictionary<int, Color>? Colours { get; init; }

    public HashSet<int>? Mono { get; init; }

    /// <summary>What the row is about (for its details); not drawn.</summary>
    public object? Payload { get; init; }
}

/// <summary>One item of the status rail: a dot, a caption and a value.</summary>
internal sealed class RailItem : Control
{
    private string _caption;
    private string _value = "";
    private Tone _tone;

    /// <summary>The caption, shorter on narrow windows.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Caption
    {
        get => _caption;
        set { _caption = value; Invalidate(); }
    }

    public RailItem(string caption)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _caption = caption;
        BackColor = Theme.Top;
        Margin = new Padding(0);
        Dock = DockStyle.Fill;
        AccessibleRole = AccessibleRole.StaticText;
        AccessibleName = caption;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ToolTip? Tip { get; set; }

    /// <summary>The full text last shown in the tooltip (also listed in the rail's overflow menu).</summary>
    public string Detail { get; private set; } = "";

    public void Show(string value, Tone tone, string? detail = null)
    {
        if (_value == value && _tone == tone && detail == null)
        {
            return;
        }

        Detail = detail ?? value;
        _value = value;
        _tone = tone;
        AccessibleDescription = value;
        Tip?.SetToolTip(this, detail ?? $"{_caption}: {value}");
        Invalidate();
    }

    public string Value => _value;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        using (var pen = new Pen(Theme.Line2))
        {
            g.DrawLine(pen, Width - 1, 6, Width - 1, Height - 6);
        }

        var caption = Theme.Head(8f, FontStyle.Bold);
        var value = Theme.Head(9.5f, FontStyle.Bold);
        var dot = Math.Max(8, caption.Height * 2 / 3);
        var x = Math.Max(8, dot);
        var top = (Height - caption.Height - value.Height) / 2;
        using (var brush = new SolidBrush(Theme.Dot(_tone)))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(brush, x - (dot / 2), (Height - dot) / 2, dot, dot);
        }

        var textLeft = x + dot;
        var width = Math.Max(10, Width - textLeft - 6);
        TextRenderer.DrawText(g, _caption, caption, new Rectangle(textLeft, top, width, caption.Height), Theme.Ink3,
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        var colour = _tone switch { Tone.Bad => Theme.Hex(0xFF9B9B), Tone.Warn => Theme.Hex(0xFBBF24), _ => Theme.Ink };
        TextRenderer.DrawText(g, _value, value, new Rectangle(textLeft, top + caption.Height, width, value.Height), colour,
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }
}
