using System.ComponentModel;

namespace SmartTrack.Client.Ui;

/// <summary>
/// Building blocks of the R2.1 operator pages (Profiles, Batches, Fixed Fields, History, Camera Settings,
/// System &amp; PLC): a page title, titled sections that grow with their content, scrolling columns, captioned
/// inputs and button rows. Layout only: what the pages show and do stays in the pages and in ClientCore.
/// </summary>
internal static class PageKit
{
    /// <summary>Sizes passed here are 96-dpi pixels; they are converted with the control's own scaling.</summary>
    public static int Px(Control control, int logical) => (int)Math.Round(logical * Theme.Scale(control));

    /// <summary>
    /// A hidden page is not laid out by its parent and keeps the size it was made with (150 px wide): a page built while
    /// hidden (DeferredPage, MACHINE) came out narrow and very tall, and was laid out again when first shown, a column
    /// trimming its scroll area in a dozen passes (MACHINE LINK: two seconds). The host's hidden pages, and the view in
    /// each, follow the host's size.
    /// </summary>
    public static void FitHiddenPages(Control host)
    {
        host.Layout += (_, _) =>
        {
            foreach (Control page in host.Controls)
            {
                if (page.Visible || page.Dock != DockStyle.Fill)
                {
                    continue;
                }

                if (page.Bounds != host.DisplayRectangle)
                {
                    page.Bounds = host.DisplayRectangle;
                }

                FitView(page);
            }
        };
    }

    /// <summary>A hidden page's filling view, sized to the page (its parent does not lay it out while hidden).</summary>
    public static void FitView(Control page)
    {
        foreach (Control view in page.Controls)
        {
            if (view.Dock == DockStyle.Fill && view.Bounds != page.DisplayRectangle)
            {
                view.Bounds = page.DisplayRectangle;
            }
        }
    }

    /// <summary>
    /// Shows or hides a whole page with one layout. Shown plainly, each nested panel that turns visible makes its column
    /// measure every row again (about 15 times on the MACHINE page, 6 to 8 ms each); suspended, the column is laid out once.
    /// </summary>
    public static void SetVisible(Control page, bool visible)
    {
        if (page.Visible == visible)
        {
            return;
        }

        var containers = new List<Control>();
        void Collect(Control control)
        {
            if (control.Controls.Count == 0)
            {
                return;
            }

            containers.Add(control);
            foreach (Control child in control.Controls)
            {
                Collect(child);
            }
        }

        Collect(page);
        foreach (var container in containers)
        {
            container.SuspendLayout();
        }

        try
        {
            page.Visible = visible;
        }
        finally
        {
            // The deepest first: each lays itself out while its parent still waits, then the parent once.
            for (var i = containers.Count - 1; i >= 0; i--)
            {
                containers[i].ResumeLayout(visible);
            }
        }
    }

    /// <summary>A caption above its input (R2.1 "field").</summary>
    public static TableLayoutPanel Field(string caption, Control input, string? hint = null)
    {
        var field = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 8),
            Anchor = AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.Transparent,
        };
        field.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        field.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        field.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        field.Controls.Add(Caption(caption), 0, 0);
        input.AccessibleName ??= caption;
        input.Dock = DockStyle.None;
        input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        input.Margin = new Padding(0);
        field.Controls.Add(input is TextBox box ? new InputFrame(box) : input, 0, 1);
        if (hint is not null)
        {
            field.RowCount++;
            field.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            field.Controls.Add(Note(hint), 0, 2);
            field.Resize += (_, _) => WrapLabels(field);
        }
        return field;
    }

    /// <summary>Two controls side by side, sharing the width.</summary>
    public static TableLayoutPanel Pair(Control left, Control right)
    {
        var pair = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1, Margin = new Padding(0),
            Anchor = AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.Transparent,
        };
        pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        // Bottom-align paired fields so input boxes stay level even when one caption wraps.
        left.Anchor = right.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        left.Margin = new Padding(0, 0, 10, left.Margin.Bottom);
        right.Margin = new Padding(0, 0, 0, right.Margin.Bottom);
        pair.Controls.Add(left, 0, 0);
        pair.Controls.Add(right, 1, 0);
        return pair;
    }

    /// <summary>Buttons side by side, wrapping onto a new line when the row is too narrow (never cut).</summary>
    public static FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 2, 0, 6),
            BackColor = Color.Transparent,
        };
        foreach (var button in buttons)
        {
            button.Margin = new Padding(0, 0, 8, 6);
            row.Controls.Add(button);
        }

        return row;
    }

    public static Label Caption(string text) => new()
    {
        AutoSize = true, Text = text, Font = Theme.Head(8.5f, FontStyle.Bold), ForeColor = Theme.Ink3,
        Margin = new Padding(0, 0, 0, 4),
    };

    /// <summary>Explanatory text: smaller and dimmer than values.</summary>
    public static Label Note(string text) => new()
    {
        AutoSize = true, Text = text, Font = Theme.Body(9f), ForeColor = Theme.Ink3, Margin = new Padding(0, 2, 0, 6),
    };

    /// <summary>A label that takes no room while it has nothing to say (feedback, read-only notices).</summary>
    public static T HideWhenEmpty<T>(T label) where T : Label
    {
        label.Visible = label.Text.Length > 0;
        label.TextChanged += (_, _) => label.Visible = label.Text.Length > 0;
        return label;
    }

    /// <summary>
    /// The button that shows or hides a page's detail sections (hidden at first). Layout only: the sections keep
    /// being updated while hidden, so they are current when shown.
    /// </summary>
    public static DarkButton Details(params Control[] sections)
    {
        var button = new DarkButton("", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44, AccessibleName = "Details" };
        // Kept here: Control.Visible reads false while the page itself is hidden.
        var shown = false;
        void Show(bool show)
        {
            shown = show;
            button.Text = show ? "DETAILS ▴  Hide" : "DETAILS ▾  Show";
            foreach (var section in sections)
            {
                section.Visible = show;
            }
        }

        Show(false);
        button.Click += (_, _) => Show(!shown);
        return button;
    }

    /// <summary>
    /// Styles a list built by the page: dark rows, a dark header, dark scroll bars. The rows keep the colours the page
    /// gives them; the written values are always there too.
    /// </summary>
    public static void Darken(ListView list)
    {
        list.BackColor = Theme.Well;
        list.ForeColor = Theme.Ink;
        list.BorderStyle = BorderStyle.None;
        list.GridLines = false;
        list.Font = Theme.Body(9.5f);
        list.OwnerDraw = true;
        list.DrawColumnHeader += (_, e) =>
        {
            using (var back = new SolidBrush(Theme.Panel2))
            {
                e.Graphics.FillRectangle(back, e.Bounds);
            }

            using (var pen = new Pen(Theme.Line))
            {
                e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            }

            var text = Rectangle.FromLTRB(e.Bounds.Left + 6, e.Bounds.Top, e.Bounds.Right - 4, e.Bounds.Bottom);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", Theme.Head(8.5f, FontStyle.Bold), text, Theme.Ink2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        };
        list.DrawItem += (_, _) => { };
        list.DrawSubItem += (_, e) =>
        {
            if (e.Item is not { } item || e.SubItem is not { } cell)
            {
                return;
            }

            var selected = item.Selected;
            var back = selected ? Theme.Hex(0x16324A) : item.BackColor.ToArgb() == SystemColors.Window.ToArgb() ? list.BackColor : item.BackColor;
            using (var fill = new SolidBrush(back))
            {
                e.Graphics.FillRectangle(fill, e.Bounds);
            }

            if (selected && e.ColumnIndex == 0)
            {
                using var accent = new SolidBrush(Theme.Cyan);
                e.Graphics.FillRectangle(accent, e.Bounds.Left, e.Bounds.Top, 3, e.Bounds.Height);
            }

            var fore = item.ForeColor.ToArgb() == SystemColors.WindowText.ToArgb() ? Theme.Ink : item.ForeColor;
            var text = Rectangle.FromLTRB(e.Bounds.Left + 6, e.Bounds.Top, e.Bounds.Right - 4, e.Bounds.Bottom);
            if (list.Tag is ColumnPages)
            {
                if (text.Width <= 0) return;
                if (!item.UseItemStyleForSubItems && !cell.ForeColor.IsEmpty) fore = cell.ForeColor;
                var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
                int height = TextRenderer.MeasureText(e.Graphics, cell.Text, list.Font, text.Size, flags).Height;
                text.Y += Math.Max(0, (text.Height - height) / 2);
                text.Height = Math.Min(text.Height, height);
                TextRenderer.DrawText(e.Graphics, cell.Text, list.Font, text, fore, flags);
            }
            else
            {
                TextRenderer.DrawText(e.Graphics, cell.Text, list.Font, text, fore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            using var line = new Pen(Theme.Line2);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        };
        // Row height matches DarkList.RowHeight() for consistent touch usability across all lists.
        static int RowHeight(ListView target) => Math.Min(256, Theme.Touch(target, 44));
        var rowHeightImages = new ImageList { ImageSize = new Size(1, RowHeight(list)) };
        list.SmallImageList = rowHeightImages;
        list.FontChanged += (_, _) =>
        {
            if (!list.IsDisposed)
            {
                rowHeightImages.ImageSize = new Size(1, RowHeight(list));
            }
        };
        list.HandleCreated += (_, _) =>
        {
            if (!list.IsDisposed)
            {
                rowHeightImages.ImageSize = new Size(1, RowHeight(list));
            }
        };
        list.Disposed += (_, _) => rowHeightImages.Dispose();
        list.MouseUp += (_, _) => list.Invalidate();
        list.ItemSelectionChanged += (_, _) => list.Invalidate();
        // The last column fills the rest of the row, so the header has no unpainted (white) end.
        list.Resize += (_, _) => FillLastColumn(list);
        list.HandleCreated += (_, _) => FillLastColumn(list);
        Theme.DarkScrollBars(list);
    }

    public static void FillLastColumn(ListView list)
    {
        if (list.Tag is ColumnPages pages)
        {
            pages.Fit();
            return;
        }
        if (list.Columns.Count > 0 && list.IsHandleCreated)
        {
            list.Columns[^1].Width = -2;   // LVSCW_AUTOSIZE_USEHEADER: the last column takes the remaining width
        }
    }

    /// <summary>
    /// Sets the wrap width of the plain labels placed directly in a container to the width it gives them, so long
    /// texts wrap instead of being cut (and a note label fills the line).
    /// </summary>
    public static void WrapLabels(Control container)
    {
        var width = container.ClientSize.Width - container.Padding.Horizontal
            - (container is ScrollableControl { VerticalScroll.Visible: true } ? SystemInformation.VerticalScrollBarWidth : 0);
        if (width <= 20)
        {
            return;
        }

        foreach (Control control in container.Controls)
        {
            if (control is Label { AutoSize: true } label)
            {
                var w = Math.Max(20, width - label.Margin.Horizontal);
                if (label.MaximumSize.Width != w)
                {
                    label.MaximumSize = new Size(w, 0);
                }

                if (label is NoteLabel && label.MinimumSize.Width != w)
                {
                    label.MinimumSize = new Size(w, 0);
                }
            }
        }
    }
}

/// <summary>The page title, its purpose and an optional control on the right (for example Refresh).</summary>
internal sealed class PageHeader : Panel
{
    private readonly Label _title;
    private readonly Label _subtitle;
    private readonly Control? _right;
    private bool _arranging;

    public PageHeader(string title, Label subtitle, Control? right = null)
    {
        Dock = DockStyle.Top;
        BackColor = Theme.Bg;
        Padding = new Padding(16, 12, 16, 8);
        _title = new Label { AutoSize = true, Text = title, Font = Theme.Head(16f, FontStyle.Bold), ForeColor = Theme.Ink, Margin = new Padding(0), UseMnemonic = false };
        _subtitle = subtitle;
        subtitle.AutoSize = false;
        subtitle.UseMnemonic = false;
        subtitle.ForeColor = Theme.Ink3;
        subtitle.Font = Theme.Body(9.5f);
        subtitle.TextChanged += (_, _) => PerformLayout();
        _right = right;
        Controls.Add(_title);
        Controls.Add(subtitle);
        if (right is not null)
        {
            Controls.Add(right);
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        // Also raised while the constructor sets the padding, before the title exists.
        if (_arranging || Width <= 0 || _title is null || _subtitle is null)
        {
            return;
        }

        _arranging = true;
        try
        {
            if (_right is { AutoSize: true })
            {
                // Sized here: a plain panel does not size an auto-size child after the form scaled it.
                _right.Size = _right.GetPreferredSize(Size.Empty);
            }

            var right = _right is null ? 0 : _right.Width + PageKit.Px(this, 12);
            var width = Math.Max(60, ClientSize.Width - Padding.Horizontal - right);
            _title.Location = new Point(Padding.Left, Padding.Top);
            var top = _title.Bottom + PageKit.Px(this, 2);
            var height = _subtitle.Text.Length == 0 ? 0
                : TextRenderer.MeasureText(_subtitle.Text, _subtitle.Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            _subtitle.SetBounds(Padding.Left, top, width, height);
            var bottom = _subtitle.Bottom + Padding.Bottom;
            if (_right is not null)
            {
                bottom = Math.Max(bottom, Padding.Top + _right.Height + Padding.Bottom);
                _right.Location = new Point(ClientSize.Width - Padding.Right - _right.Width, Padding.Top);
            }

            if (Height != bottom)
            {
                Height = bottom;
            }
        }
        finally
        {
            _arranging = false;
        }
    }
}

/// <summary>
/// A titled section (R2.1 panel) that is as tall as its content: for the stacked forms and status blocks of a page.
/// Labels placed directly in it wrap at its width.
/// </summary>
internal sealed class Section : TableLayoutPanel
{
    private readonly Label _title;

    public Section(string title)
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 1;
        RowCount = 0;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        Padding = new Padding(14, 10, 14, 10);
        Margin = new Padding(0, 0, 0, 10);
        Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        DoubleBuffered = true;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _title = new Label
        {
            AutoSize = true, Text = title, Font = Theme.Head(9.5f, FontStyle.Bold), ForeColor = Theme.Ink2,
            Margin = new Padding(0, 0, 0, 8), UseMnemonic = false,
        };
        Add(_title);
        Resize += (_, _) => PageKit.WrapLabels(this);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Title { get => _title.Text; set => _title.Text = value; }

    public T Add<T>(T control) where T : Control
    {
        RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (control is Label label)
        {
            label.UseMnemonic = false;
            label.Anchor = AnchorStyles.Left;
            if (label.ForeColor == DefaultForeColor || label.ForeColor == SystemColors.ControlText)
            {
                label.ForeColor = Theme.Ink;
            }
        }
        else if (control is FlowLayoutPanel { WrapContents: true } flow)
        {
            flow.AutoSize = false;
            flow.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            void FitFlow()
            {
                if (flow.Width <= 0) return;
                var h = flow.GetPreferredSize(new Size(flow.Width, 0)).Height;
                if (flow.Height != h) flow.Height = h;
            }
            flow.SizeChanged += (_, _) => FitFlow();
            flow.ControlAdded += (_, _) => FitFlow();
            flow.Layout += (_, _) => FitFlow();
        }
        else if (control is not FlowLayoutPanel and not ButtonBase)
        {
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        }

        Controls.Add(control, 0, RowCount);
        RowCount++;
        return control;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.Line);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}

/// <summary>
/// Messages under a page title (state, read-only notice, feedback), one below the other, wrapping at the page width.
/// Its height is measured from the visible messages on every layout (never a stale auto-size height).
/// </summary>
internal sealed class MessageStack : Panel
{
    private bool _arranging;

    public MessageStack()
    {
        Dock = DockStyle.Top;
        BackColor = Theme.Bg;
        Padding = new Padding(16, 0, 16, 4);
        Margin = new Padding(0);
        Height = 0;
    }

    public T Add<T>(T control) where T : Control
    {
        if (control is Label label)
        {
            label.UseMnemonic = false;
            label.AutoSize = false;
            label.Margin = new Padding(0, 2, 0, 4);
            label.TextChanged += (_, _) => PerformLayout();
        }

        control.VisibleChanged += (_, _) => PerformLayout();
        Controls.Add(control);
        PerformLayout();
        return control;
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_arranging || Width <= 0)
        {
            return;
        }

        _arranging = true;
        try
        {
            var width = Math.Max(40, ClientSize.Width - Padding.Horizontal);
            var y = Padding.Top;
            foreach (Control control in Controls)
            {
                // Visible as set by the page (the parent may be hidden while this runs).
                if (!control.Visible && control.Parent?.Visible == true)
                {
                    continue;
                }

                if (control is Label { Text.Length: 0 })
                {
                    continue;
                }

                y += control.Margin.Top;
                // The label's own measure (as it draws itself), wrapped at the width.
                var height = control.GetPreferredSize(new Size(width, 0)).Height;
                var w = control is Label ? width : Math.Min(width, control.GetPreferredSize(new Size(width, 0)).Width);
                control.SetBounds(Padding.Left, y, w, height);
                y += height + control.Margin.Bottom;
            }

            var total = y == Padding.Top ? 0 : y + Padding.Bottom;
            if (Height != total)
            {
                Height = total;
            }
        }
        finally
        {
            _arranging = false;
        }
    }
}

/// <summary>
/// A block at the top (as tall as it needs at the width) and a block below it that takes the rest, never less than
/// a minimum height (96-dpi pixels): below that the whole area scrolls. Laid out on every layout pass, so a page
/// shown for the first time is complete.
/// </summary>
internal sealed class TopAndFill : Panel
{
    private readonly Control _top;
    private readonly Control _fill;
    private readonly int _minimum;
    private bool _arranging;

    public TopAndFill(Control top, Control fill, int minimumLogical)
    {
        _top = top;
        _fill = fill;
        _minimum = minimumLogical;
        // Sized here, from where its content ends: its own preferred size measured wrapping rows at a narrower width
        // and came out about twice as high, pushing the fill below the window.
        top.AutoSize = false;
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = Theme.Bg;
        Theme.DarkScrollBars(this);
        Controls.Add(fill);
        Controls.Add(top);
        top.SizeChanged += (_, _) => PerformLayout();
        // A message shown, hidden or rewrapped in the top changes where it ends. Measured after the top has arranged
        // its controls (the Layout event comes before that); its own layouts while arranged here are ignored.
        top.Layout += (_, _) =>
        {
            if (!_arranging && IsHandleCreated)
            {
                BeginInvoke(new Action(PerformLayout));
            }
        };
        // A hidden page has no visible controls to measure: measured again when it is shown.
        VisibleChanged += (_, _) => PerformLayout();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_arranging || _top is null || _fill is null || ClientSize.Width <= 0)
        {
            return;
        }

        _arranging = true;
        try
        {
            var minimum = PageKit.Px(this, _minimum);
            var width = ClientSize.Width;
            var top = TopHeight(width);
            var needed = top + minimum;
            if (needed > ClientSize.Height)
            {
                width -= SystemInformation.VerticalScrollBarWidth;
                top = TopHeight(width);
                needed = top + minimum;
            }

            var y = AutoScrollPosition.Y;
            _top.SetBounds(0, y, width, top);
            _fill.SetBounds(0, y + top, width, Math.Max(minimum, ClientSize.Height - top));
            var scroll = needed > ClientSize.Height ? new Size(0, needed) : Size.Empty;
            if (AutoScrollMinSize != scroll)
            {
                AutoScrollMinSize = scroll;
            }
        }
        finally
        {
            _arranging = false;
        }
    }

    // The top laid out at this width (in the space it has now, at least), then as high as its lowest visible control.
    private int TopHeight(int width)
    {
        _top.Width = width;
        _top.Height = Math.Max(_top.Height, ClientSize.Height);
        _top.PerformLayout();
        var bottom = 0;
        foreach (Control control in _top.Controls)
        {
            if (control.Visible)
            {
                bottom = Math.Max(bottom, control.Bottom + control.Margin.Bottom);
            }
        }

        return bottom + _top.Padding.Bottom;
    }
}

/// <summary>A column of sections, scrolling when they are taller than the space (with a dark scroll bar).</summary>
internal sealed class PageColumn : TableLayoutPanel
{
    private bool _finished;
    private bool _suspended;
    private bool _resetting;

    public PageColumn(bool scroll = true)
    {
        Dock = DockStyle.Fill;
        ColumnCount = 1;
        RowCount = 0;
        BackColor = Theme.Bg;
        Margin = new Padding(0);
        Padding = new Padding(0, 0, scroll ? 4 : 0, 0);
        AutoScroll = scroll;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        if (scroll)
        {
            Theme.DarkScrollBars(this);
        }

        Resize += (_, _) => PageKit.WrapLabels(this);
        // No layout while the page fills the column: every control added to a section inside it used to lay out the
        // whole column again (nested auto-sized tables), which took up to 2 s per page. One layout at Finish().
        SuspendLayout();
        _suspended = true;
    }

    public T Add<T>(T control) where T : Control
    {
        RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (control is not ButtonBase and not FlowLayoutPanel)
        {
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        }

        if (control is Label label)
        {
            label.UseMnemonic = false;
        }

        Controls.Add(control, 0, RowCount);
        RowCount++;
        return control;
    }

    /// <summary>
    /// Empties the column to fill it again (Add, then Finish), scrolled back to the top. The controls are taken out, not
    /// disposed: they belong to the caller.
    /// </summary>
    public void Clear()
    {
        if (!_suspended)
        {
            SuspendLayout();
            _suspended = true;
        }

        Controls.Clear();
        RowStyles.Clear();
        RowCount = 0;
        _finished = false;
        AutoScrollPosition = Point.Empty;
    }

    /// <summary>
    /// Ends the column: the space left over goes to an empty auto-sized row (so it still scrolls). A column not yet in
    /// the window is laid out when it gets there (OnHandleCreated), at its real width: laid out here, at the default
    /// width of a new control, every label wrapped into a tall narrow column, which cost time and left the scroll area
    /// thousands of pixels too tall.
    /// </summary>
    public void Finish()
    {
        if (!_finished)
        {
            _finished = true;
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowCount++;
        }

        if (IsHandleCreated)
        {
            Resume();
        }
    }

    /// <summary>
    /// A table never gives back scroll space: its last row takes whatever the scroll area has left. Once a layout at a
    /// narrow width (the first one, or a narrower window) had made the sections tall, the area stayed that tall and the
    /// page scrolled on into empty space (Diagnostics: 15,000 px for 1,400 px of sections). When the area is clearly
    /// taller than both the sections and the window, it is reset and the column laid out again at its present width.
    /// </summary>
    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_resetting || _suspended || !AutoScroll || !IsHandleCreated)
        {
            return;
        }

        // Where the sections end: every row but the empty last one (the scroll position can be off while this happens).
        var heights = GetRowHeights();
        var sections = 0;
        for (var row = 0; row < heights.Length - (_finished ? 1 : 0); row++)
        {
            sections += heights[row];
        }

        var wanted = Math.Max(sections + Padding.Vertical, ClientSize.Height);
        var tooTall = DisplayRectangle.Height > wanted + PageKit.Px(this, 24);
        // Laid out before its vertical scroll bar appeared, the sections stay that much too wide: a horizontal bar.
        // DisplayRectangle excludes the table padding. One extra pixel after scaling can still
        // give WinForms a horizontal scroll bar even when the reported content width fits.
        var tooWide = HorizontalScroll.Visible || DisplayRectangle.Width + Padding.Horizontal > ClientSize.Width;
        if (!tooTall && !tooWide)
        {
            return;
        }

        // Not inside this layout: there turning the scrolling off and on again changes nothing.
        _resetting = true;
        BeginInvoke(new Action(() => ResetScrollArea(tooTall)));
    }

    private void ResetScrollArea(bool height)
    {
        try
        {
            if (IsDisposed)
            {
                return;
            }

            var scrolled = -AutoScrollPosition.Y;
            if (height)
            {
                AutoScroll = false;
                AutoScroll = true;
                PerformLayout();
            }

            // Laid out without its vertical scroll bar, the sections came out that much too wide and a horizontal bar
            // appeared; a changed minimum scroll size makes the column fit them to the width beside the bar.
            for (var round = 0; round < 4 && (HorizontalScroll.Visible || DisplayRectangle.Width + Padding.Horizontal > ClientSize.Width); round++)
            {
                AutoScrollMinSize = new Size(0, AutoScrollMinSize.Height == 1 ? 2 : 1);
                PerformLayout();
            }

            AutoScrollPosition = new Point(0, Math.Min(scrolled, Math.Max(0, DisplayRectangle.Height - ClientSize.Height)));
        }
        finally
        {
            _resetting = false;
        }
    }


    // Laid out once it is in the window, just after its window is made (before it is painted): by then the page has
    // docked it at its real width.
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_suspended)
        {
            BeginInvoke(new Action(Resume));
        }
    }

    private void Resume()
    {
        if (_suspended)
        {
            _suspended = false;
            ResumeLayout(true);
        }
    }
}

/// <summary>
/// The two columns of a page: the lists on the left take what the forms on the right leave. The right column is
/// about 400 px wide (96 dpi), never more than 45 % of the page.
/// </summary>
internal sealed class PageSplit : TableLayoutPanel
{
    private readonly int _right;
    private bool _rightHidden;

    public PageSplit(Control left, Control right, int rightLogical = 400, bool even = false)
    {
        _right = even ? 0 : rightLogical;
        Dock = DockStyle.Fill;
        ColumnCount = 2;
        RowCount = 1;
        BackColor = Theme.Bg;
        Padding = new Padding(16, 4, 12, 12);
        Margin = new Padding(0);
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, even ? 50 : 100));
        ColumnStyles.Add(even ? new ColumnStyle(SizeType.Percent, 50) : new ColumnStyle(SizeType.Absolute, rightLogical));
        RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Dock = right.Dock = DockStyle.Fill;
        left.Margin = new Padding(0, 0, 12, 0);
        right.Margin = new Padding(0);
        Controls.Add(left, 0, 0);
        Controls.Add(right, 1, 0);
    }

    /// <summary>Hides the right column: the left one takes the whole width.</summary>
    public void ShowRight(bool shown)
    {
        if (_rightHidden == !shown || ColumnStyles.Count != 2 || Controls.Count != 2)
        {
            return;
        }

        _rightHidden = !shown;
        var (left, right) = (GetControlFromPosition(0, 0), GetControlFromPosition(1, 0));
        if (right is not null)
        {
            right.Visible = shown;
        }

        if (left is not null)
        {
            left.Margin = new Padding(0, 0, shown ? 12 : 0, 0);
        }

        if (!shown)
        {
            ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 0);
        }
        else if (_right == 0)
        {
            ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 50);
        }

        OnResize(EventArgs.Empty);
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        if (_right > 0 && ColumnStyles.Count == 2)
        {
            var width = _rightHidden ? 0 : Math.Min(PageKit.Px(this, _right), (int)((ClientSize.Width - Padding.Horizontal) * 0.45f));
            if ((int)ColumnStyles[1].Width != width)
            {
                ColumnStyles[1].Width = _rightHidden ? 0 : Math.Max(1, width);
            }
        }
    }
}

/// <summary>
/// A text box at touch height (44 px at 96 dpi), in the dark style. The text box itself is borderless; the frame
/// draws the border (cyan while it has the focus).
/// </summary>
internal sealed class InputFrame : Panel
{
    private readonly TextBox _box;
    private bool _arranging;

    public InputFrame(TextBox box)
    {
        _box = box;
        BackColor = Theme.Well;
        Margin = new Padding(0);
        Anchor = AnchorStyles.Left | AnchorStyles.Right;
        DoubleBuffered = true;
        ResizeRedraw = true;
        box.BorderStyle = BorderStyle.None;
        box.BackColor = Theme.Well;
        box.ForeColor = Theme.Ink;
        box.Dock = DockStyle.None;
        box.Margin = new Padding(0);
        Controls.Add(box);
        box.GotFocus += (_, _) => Invalidate();
        box.LostFocus += (_, _) => Invalidate();
        box.EnabledChanged += (_, _) =>
        {
            BackColor = box.BackColor = box.Enabled ? Theme.Well : Theme.Hex(0x0B1322);
            Invalidate();
        };
        Cursor = Cursors.IBeam;
        Click += (_, _) => box.Focus();
        Height = 44;
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_arranging)
        {
            return;
        }

        _arranging = true;
        try
        {
            var height = Math.Max(Theme.Touch(this, 44), _box.PreferredHeight + PageKit.Px(this, 12));
            if (Height != height)
            {
                Height = height;
            }

            var inset = PageKit.Px(this, 10);
            _box.SetBounds(inset, (Height - _box.Height) / 2, Math.Max(10, Width - (2 * inset)), _box.Height);
        }
        finally
        {
            _arranging = false;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(_box.Focused ? Theme.Cyan : Theme.Line);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}

/// <summary>Captions and values in two columns (R2.1 "kv"); the values wrap.</summary>
internal sealed class KeyValues : TableLayoutPanel
{
    private readonly List<Label> _values = [];

    public KeyValues()
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 2;
        RowCount = 0;
        Margin = new Padding(0, 0, 0, 6);
        Anchor = AnchorStyles.Left | AnchorStyles.Right;
        BackColor = Color.Transparent;
        ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Resize += (_, _) => Fit();
    }

    /// <summary>Adds a row; the value label is the page's own (it keeps updating it).</summary>
    public Label Add(string caption, Label value)
    {
        RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var key = new Label
        {
            AutoSize = true, Text = caption, Font = Theme.Body(9f, FontStyle.Bold), ForeColor = Theme.Ink3, Margin = new Padding(0, 3, 8, 6),
            UseMnemonic = false,
        };
        value.AutoSize = true;
        value.UseMnemonic = false;
        value.Margin = new Padding(0, 2, 0, 6);
        if (value.Font.Equals(DefaultFont))
        {
            value.Font = Theme.Body(10f);
        }
        if (value.ForeColor == DefaultForeColor || value.ForeColor == SystemColors.ControlText)
        {
            value.ForeColor = Theme.Ink;
        }

        Controls.Add(key, 0, RowCount);
        Controls.Add(value, 1, RowCount);
        RowCount++;
        _values.Add(value);
        Fit();
        return value;
    }

    private void Fit()
    {
        if (ClientSize.Width <= 0)
        {
            return;
        }

        var widest = Controls.OfType<Label>().Where(l => !_values.Contains(l))
            .Select(l => TextRenderer.MeasureText(l.Text, l.Font).Width + l.Margin.Horizontal).DefaultIfEmpty(0).Max();
        var keyWidth = Math.Min(widest + 4, (int)(ClientSize.Width * 0.45f));
        if ((int)ColumnStyles[0].Width != keyWidth)
        {
            ColumnStyles[0].Width = keyWidth;
            foreach (var key in Controls.OfType<Label>().Where(l => !_values.Contains(l)))
            {
                key.MaximumSize = new Size(Math.Max(20, keyWidth - key.Margin.Horizontal), 0);
            }
        }

        var width = Math.Max(40, ClientSize.Width - keyWidth - 4);
        foreach (var value in _values)
        {
            if (value.MaximumSize.Width != width)
            {
                value.MaximumSize = new Size(width, 0);
            }
        }
    }
}
