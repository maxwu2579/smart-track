using System.Globalization;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client.Ui;

/// <summary>
/// Edits one Product (Profiles page: double-click, Enter or EDIT): the value of each title, the Product barcode and the
/// limits, with the Product's change history beside them. It saves nothing itself: on Save it lists what changes, asks
/// for confirmation (and a password where one is set), and hands the values back; the page saves them as before.
/// </summary>
internal sealed class EditProductDialog : Form
{
    private readonly string[] _labels;
    private readonly string[] _baseline;
    private readonly TextBox[] _boxes;
    private readonly TextBox _score;
    private readonly TextBox _count;
    private readonly string _baseScore;
    private readonly string _baseCount;
    private readonly bool _limitsEditable;
    private readonly Func<bool> _authorize;
    private readonly Func<CancellationToken, Task<(IReadOnlyList<ProductChange>? Changes, string Message)>> _loadChanges;
    private readonly DarkList _changes = new() { Dock = DockStyle.Fill };
    private readonly Label _changesNote = Note("Reading the change history...");
    private readonly Label _error = new()
    {
        AutoSize = true, ForeColor = Theme.BadText, Font = Theme.Body(9.5f), Margin = new Padding(0, 10, 12, 0), UseMnemonic = false,
    };
    private readonly CancellationTokenSource _closing = new();

    public EditProductDialog(
        string code, string name, IReadOnlyList<string> titles, IReadOnlyList<string> values,
        string minimumScore, string expectedCount, string limitsNote, bool limitsEditable,
        Func<bool> authorize,
        Func<CancellationToken, Task<(IReadOnlyList<ProductChange>? Changes, string Message)>> loadChanges)
    {
        _labels = [.. titles, ProductDetails.BarcodeLabel];
        _baseline = [.. values];
        _baseScore = minimumScore;
        _baseCount = expectedCount;
        _limitsEditable = limitsEditable;
        _authorize = authorize;
        _loadChanges = loadChanges;

        Text = $"Edit product: {code}";
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        ShowInTaskbar = false;
        MinimizeBox = false;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1040, 640);
        MinimumSize = new Size(760, 480);

        // Left: the values (scrolls when there are many titles).
        var form = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, BackColor = Theme.Panel,
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control control)
        {
            form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            form.Controls.Add(control, 0, form.RowCount++);
        }

        Add(Heading("Product"));
        var who = new Label
        {
            AutoSize = true, Text = $"{code} · {name}", Font = Theme.Body(11f, FontStyle.Bold), ForeColor = Theme.Ink,
            Margin = new Padding(0, 0, 0, 4), UseMnemonic = false,
        };
        Add(who);
        Add(Note("The code and name cannot be changed here."));
        Add(Heading("Product details"));
        if (titles.Count == 0)
        {
            Add(Note("No fields yet. Use Add field on the Products page. Changes affect all products."));
        }

        _boxes = new TextBox[_labels.Length];
        for (var i = 0; i < _labels.Length; i++)
        {
            var barcode = i == _labels.Length - 1;
            _boxes[i] = Input(_baseline[i], mono: barcode);
            Add(PageKit.Field(_labels[i], _boxes[i]));
        }

        var barcodeBox = _boxes[^1];
        barcodeBox.Leave += (_, _) => barcodeBox.Text = ProductDetails.NormalizeScannedCode(barcodeBox.Text);
        Add(Note("Product barcode: click in the box and scan it."));

        Add(Heading("Inspection limits"));
        Add(Note(limitsNote));
        _score = Input(minimumScore);
        _count = Input(expectedCount);
        _score.Enabled = _count.Enabled = limitsEditable;
        Add(PageKit.Pair(PageKit.Field("Min. score", _score), PageKit.Field("Expected count", _count)));

        var left = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Panel, Padding = new Padding(18, 12, 18, 8) };
        left.Controls.Add(form);
        Theme.DarkScrollBars(left);

        // Right: the change history of this Product, newest first.
        _changes.Columns.Add("When", 150);
        _changes.Columns.Add("Change", 400);
        _changes.Resize += (_, _) => FitChangeColumns();
        Theme.DarkScrollBars(_changes);
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Panel, Padding = new Padding(12, 12, 18, 8) };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.Controls.Add(Heading("Change history"), 0, 0);
        right.Controls.Add(_changesNote, 0, 1);
        right.Controls.Add(_changes, 0, 2);

        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Panel };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));
        split.Controls.Add(left, 0, 0);
        split.Controls.Add(right, 1, 0);

        var save = new DarkButton("Save", ButtonKind.Primary) { AutoSize = true };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += (_, _) => TrySave();
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, BackColor = Theme.Top, Padding = new Padding(18, 8, 18, 8),
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _error.Dock = DockStyle.Fill;
        _error.AutoSize = false;
        _error.AutoEllipsis = true;
        save.Margin = new Padding(0, 0, 8, 0);
        cancel.Margin = new Padding(0);
        bar.Controls.Add(_error, 0, 0);
        bar.Controls.Add(save, 1, 0);
        bar.Controls.Add(cancel, 2, 0);

        Controls.Add(split);
        Controls.Add(bar);
        CancelButton = cancel;
        FormClosed += (_, _) => _closing.Cancel();
    }

    public string[] Values => _boxes.Select(box => box.Text.Trim()).ToArray();

    public string MinimumScore => _score.Text.Trim();

    public string ExpectedCount => _count.Text.Trim();

    public bool DetailsChanged => !Values.SequenceEqual(_baseline, StringComparer.Ordinal);

    public bool LimitsChanged => _limitsEditable && (MinimumScore != _baseScore.Trim() || ExpectedCount != _baseCount.Trim());

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;
        if (Width > area.Width || Height > area.Height)
        {
            WindowState = FormWindowState.Maximized;
        }
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        FitChangeColumns();
        try
        {
            var (changes, message) = await _loadChanges(_closing.Token);
            if (IsDisposed)
            {
                return;
            }

            _changes.BeginUpdate();
            _changes.Items.Clear();
            foreach (var change in changes ?? [])
            {
                _changes.Items.Add(new ListViewItem(
                [
                    change.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    change.What,
                ])
                { Tag = new RowLook(Theme.Ink3) });
            }

            _changes.EndUpdate();
            _changesNote.Text = changes is null ? message
                : changes.Count == 0 ? "No change recorded yet."
                : $"{changes.Count} change{(changes.Count == 1 ? "" : "s")}, newest first (local time). Who made a change is not recorded.";
            _changesNote.ForeColor = changes is null ? Theme.BadText : Theme.Ink2;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void TrySave()
    {
        _error.Text = "";
        var barcode = ProductDetails.NormalizeScannedCode(_boxes[^1].Text);
        _boxes[^1].Text = barcode;
        if (barcode.Length > 0 && !ProductProfilesView.IsValidBarcode(barcode))
        {
            _error.Text = "Product barcode: 4 to 64 visible characters, no spaces.";
            return;
        }

        var lines = new List<string>();
        var values = Values;
        for (var i = 0; i < _labels.Length; i++)
        {
            if (!string.Equals(values[i], _baseline[i], StringComparison.Ordinal))
            {
                lines.Add($"{_labels[i]}: {Quoted(_baseline[i])} → {Quoted(values[i])}");
            }
        }

        if (LimitsChanged)
        {
            if (MinimumScore != _baseScore.Trim())
            {
                lines.Add($"Minimum score: {Quoted(_baseScore.Trim())} → {Quoted(MinimumScore)}");
            }

            if (ExpectedCount != _baseCount.Trim())
            {
                lines.Add($"Expected count: {Quoted(_baseCount.Trim())} → {Quoted(ExpectedCount)}");
            }

            lines.Add("(The limits are saved as a new version.)");
        }

        if (lines.Count == 0)
        {
            _error.Text = "Nothing was changed.";
            return;
        }

        if (MessageBox.Show(this, "Save these changes?\n\n" + string.Join("\n", lines)
                + "\n\nThey are kept in the change history of this Product.", "Save product",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            return;
        }

        if (!_authorize())
        {
            _error.Text = "Not saved: the password was not given.";
            return;
        }

        DialogResult = DialogResult.OK;
    }

    private void FitChangeColumns()
    {
        var width = _changes.ClientSize.Width - 2;
        if (width < 100)
        {
            return;
        }

        var when = Math.Min(PageKit.Px(_changes, 150), width / 3);
        _changes.Columns[0].Width = when;
        _changes.Columns[1].Width = Math.Max(60, width - when);
    }

    private static string Quoted(string value) => value.Length == 0 ? "(empty)" : $"\"{value}\"";

    private static Label Heading(string text) => new()
    {
        AutoSize = true, Text = text, ForeColor = Theme.Cyan, Font = Theme.Head(10f, FontStyle.Bold), Margin = new Padding(0, 10, 0, 6),
        UseMnemonic = false,
    };

    private static Label Note(string text)
    {
        var note = PageKit.Note(text);
        note.UseMnemonic = false;
        return note;
    }

    private static TextBox Input(string text, bool mono = false) => new()
    {
        Text = text, BackColor = Theme.Well, ForeColor = Theme.Ink, BorderStyle = BorderStyle.FixedSingle,
        Font = mono ? Theme.Mono(10.5f) : Theme.Body(10.5f), Anchor = AnchorStyles.Left | AnchorStyles.Right,
    };
}
