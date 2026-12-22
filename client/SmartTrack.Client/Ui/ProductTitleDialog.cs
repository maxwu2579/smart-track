using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client.Ui;

/// <summary>A themed editor for adding, renaming or selecting a product detail title.</summary>
internal sealed class ProductTitleDialog : Form
{
    private readonly DarkCombo _selector = new() { Dock = DockStyle.Top };
    private readonly TextBox _input = new()
    {
        Dock = DockStyle.Top, BackColor = Theme.Well, ForeColor = Theme.Ink,
        Font = Theme.Body(10.5f), BorderStyle = BorderStyle.FixedSingle,
    };
    private readonly Label _error = new()
    {
        AutoSize = true, ForeColor = Theme.BadText, Font = Theme.Body(9.5f),
        Margin = new Padding(0, 4, 0, 4), UseMnemonic = false,
    };
    private readonly TableLayoutPanel _content = new()
    {
        Dock = DockStyle.Fill, AutoSize = false, ColumnCount = 1, RowCount = 0, BackColor = Theme.Panel,
        Padding = new Padding(18, 14, 18, 12),
    };
    private readonly IReadOnlyList<string> _titles;
    private readonly bool _choose;
    private readonly bool _edit;

    public ProductTitleDialog(string caption, IReadOnlyList<string> titles, bool choose, bool rename)
    {
        _titles = titles;
        _choose = choose;
        _edit = !choose || rename;
        Text = caption;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        // The height is fitted to the content once it is scaled (FitHeight); only the width is fixed here.
        ClientSize = new Size(610, 220);

        var content = _content;
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control control)
        {
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.Controls.Add(control, 0, content.RowCount++);
        }

        if (choose)
        {
            _selector.Items.AddRange(titles.Cast<object>().ToArray());
            _selector.SelectedIndex = 0;
            Add(_selector);
        }
        if (_edit)
        {
            var note = PageKit.Note("No spaces. Letters, digits, Chinese characters, _ . - (max 32).");
            note.Margin = new Padding(0, 6, 0, 6);
            Add(note);
            Add(_input);
        }
        Add(_error);
        var ok = new DarkButton("OK", ButtonKind.Primary) { AutoSize = true };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            if (_edit && ProductDetails.TitleError(_input.Text, _titles) is { } error)
            {
                _error.Text = error.StartsWith("Use 1", StringComparison.Ordinal)
                    ? "Invalid field name. Follow the format shown above."
                    : error;
                FitHeight();
                return;
            }
            DialogResult = DialogResult.OK;
        };
        Add(PageKit.Buttons(ok, cancel));
        content.Resize += (_, _) => PageKit.WrapLabels(content);
        Controls.Add(content);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitHeight();
    }

    /// <summary>Grows or shrinks the dialog to its rows, so the inputs and the buttons are never cut off.</summary>
    private void FitHeight()
    {
        PageKit.WrapLabels(_content);
        var preferred = _content.GetPreferredSize(new Size(ClientSize.Width, 0));
        ClientSize = new Size(ClientSize.Width, preferred.Height);
    }

    public string SelectedTitle => _choose ? (string)_selector.SelectedItem! : "";
    public string NewName => _input.Text.Normalize(System.Text.NormalizationForm.FormC);
}
