using SmartTrack.Client.Ui;

namespace SmartTrack.Client;

/// <summary>
/// What the three operator areas share: building controls that scale with the
/// font, column widths that scale too, and work that stops quietly when the
/// window closes. Presentation only.
/// </summary>
public abstract class OperatorView : UserControl
{
    private readonly CancellationTokenSource _closing = new();
    private readonly List<ListView> _lists = [];
    private bool _disposed;

    /// <summary>Sizes in the views are written for the 96 dpi design font and scaled by the framework.</summary>
    protected void UseDesignScale()
    {
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
    }

    protected override void Dispose(bool disposing)
    {
        // Disposed twice in normal use: by the window that holds it, then by the container.
        if (disposing && !_disposed)
        {
            _disposed = true;
            OnClosing();
            _closing.Cancel();
            _closing.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Called once, before the closing token is cancelled. Unsubscribe here.</summary>
    protected virtual void OnClosing()
    {
    }

    /// <summary>Brings everything the area shows up to date with ClientCore.</summary>
    protected abstract void RenderNow();

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // An area on a tab that was not open has no window yet and misses the
        // changes raised meanwhile; it catches up when it is shown.
        if (Visible && !_disposed && !IsDisposed)
        {
            RenderNow();
        }
    }

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        base.ScaleControl(factor, specified);
        // Column widths are not bounds, so the framework leaves them alone.
        foreach (var list in _lists)
        {
            foreach (ColumnHeader column in list.Columns)
            {
                column.Width = (int)Math.Round(column.Width * factor.Width);
            }
        }
    }

    /// <summary>Runs one piece of work and swallows only the cancellation caused by closing.</summary>
    protected async Task GuardedAsync(Func<CancellationToken, Task> work)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await work(_closing.Token);
        }
        catch (OperationCanceledException) when (IsDisposed || Disposing || _disposed)
        {
        }
        catch (ObjectDisposedException) when (IsDisposed || Disposing || _disposed)
        {
        }
    }

    /// <summary>Runs a refresh on the UI thread, from whatever thread raised the change.</summary>
    protected void OnUi(Action render)
    {
        if (_disposed || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        BeginInvoke(() =>
        {
            if (!_disposed && !IsDisposed)
            {
                render();
            }
        });
    }

    // --- controls -------------------------------------------------------------

    // The R2.1 dark controls: touch height (44 px at 96 dpi) and the dark style; the same control types as before.
    protected static ComboBox NewCombo() => new DarkCombo { Dock = DockStyle.Fill, Font = Theme.Body(10.5f) };

    protected static TextBox NewBox(string text = "") => new() { Dock = DockStyle.Fill, Text = text, Font = Theme.Body(10.5f) };

    protected static Button NewButton(string text, int width = 0) =>
        new DarkButton(text, ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44 };

    /// <summary>Wrapping text: as wide as its cell allows, as tall as it needs.</summary>
    protected static Label NewText(string text, int maxWidth = 334, bool bold = false)
    {
        var label = new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(maxWidth, 0), Margin = new Padding(0, 2, 0, 6),
            ForeColor = Theme.Ink, Font = Theme.Body(10f, bold ? FontStyle.Bold : FontStyle.Regular), UseMnemonic = false,
        };
        return label;
    }

    /// <summary>Lets the column widths of a list built elsewhere scale with the font, like those of <see cref="NewList"/>.</summary>
    protected void ScaleColumnsOf(ListView list) => _lists.Add(list);

    protected ListView NewList(params (string Title, int Width)[] columns)
    {
        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
            MultiSelect = false,
            ShowItemToolTips = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
        };
        foreach (var (title, width) in columns)
        {
            list.Columns.Add(title, width);
        }

        PageKit.Darken(list);
        _lists.Add(list);
        return list;
    }

    /// <summary>
    /// A titled box of captioned rows, as tall as its content. A row with an
    /// empty caption spans both columns.
    /// </summary>
    protected static GroupBox Group(string title, int width, params (string Caption, Control Control)[] rows)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
            RowCount = rows.Length,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width - 112 - 18));
        for (var i = 0; i < rows.Length; i++)
        {
            var (caption, control) = rows[i];
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (control is TextBox or ComboBox or NumericUpDown)
            {
                control.Dock = DockStyle.Fill;
            }

            if (caption.Length == 0)
            {
                table.Controls.Add(control, 0, i);
                table.SetColumnSpan(control, 2);
            }
            else
            {
                table.Controls.Add(new Label { Text = caption, AutoSize = true, Margin = new Padding(3, 7, 3, 0) }, 0, i);
                table.Controls.Add(control, 1, i);
            }
        }

        return new GroupBox
        {
            Text = title, Width = width, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(width, 0), MaximumSize = new Size(width, 0), Padding = new Padding(6, 4, 6, 6),
            Controls = { table },
        };
    }

    /// <summary>Buttons side by side, wrapping when the row is too narrow.</summary>
    protected static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0),
        };
        row.Controls.AddRange(controls);
        return row;
    }

    protected sealed record Choice(Guid Id, string Text)
    {
        public override string ToString() => Text;
    }

    /// <summary>
    /// Makes a combo show these choices with this one selected, without raising
    /// a selection event that would be mistaken for the operator's.
    /// </summary>
    protected static void Fill(ComboBox combo, IEnumerable<Choice> choices, Guid? selected)
    {
        var wanted = choices.ToList();
        if (!combo.Items.Cast<Choice>().SequenceEqual(wanted))
        {
            combo.BeginUpdate();
            combo.Items.Clear();
            combo.Items.AddRange([.. wanted]);
            combo.EndUpdate();
        }

        var index = selected is { } id ? wanted.FindIndex(choice => choice.Id == id) : -1;
        if (combo.SelectedIndex != index)
        {
            combo.SelectedIndex = index;
        }
    }
}
