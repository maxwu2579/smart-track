using System.Drawing.Drawing2D;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client.Ui;

/// <summary>
/// Settings › Camera › Reading tools: a picture of the label with boxes drawn on it, as in SICK Nova. Add a code or text
/// tool and drag its box on the picture; drag a box to move it, a corner to resize it. Each tool is a Camera field of its
/// name; one is the barcode. Try runs the reader on the picture and colours each box by its result. Save asks for
/// confirmation with what changes; the caller checks the password before the dialog opens.
/// </summary>
internal sealed class ReadingToolsDialog : Form
{
    private readonly ReadingToolsStore _store;
    private readonly VisionReaderSettings _settings;
    private readonly string _previewFolder;
    private readonly Action<IReadOnlyList<string>> _saved;
    private readonly ReadingToolsCanvas _canvas = new() { Dock = DockStyle.Fill };
    private readonly Label _toolCount = Heading("");
    private readonly Label _trialDetails = Note("");
    private readonly Control _codeField;
    private readonly Control _textField;
    private readonly Control _customField;
    private readonly DarkList _list = new(3) { Dock = DockStyle.Fill };
    private readonly TextBox _name = Input();
    private readonly DarkCombo _kind = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f) };
    private readonly DarkCombo _codeType = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f) };
    private readonly DarkCombo _chars = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f) };
    private readonly TextBox _custom = Input();
    private readonly TextBox _pattern = Input(mono: true);
    private readonly CheckBox _dotPrint = Check("Join inkjet dots");
    private readonly CheckBox _required = Check("Required");
    private readonly CheckBox _barcode = Check("Use as barcode");
    private readonly DarkButton _remove = new("Remove area", ButtonKind.Warn) { AutoSize = true };
    private readonly DarkButton _try = new("Test image", ButtonKind.Neutral) { AutoSize = true };
    private readonly Label _status = new()
    {
        AutoSize = true, ForeColor = Theme.Ink2, Font = Theme.Body(10f), Margin = new Padding(0, 8, 0, 0), UseMnemonic = false,
    };
    private readonly Label _error = new()
    {
        Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = Theme.BadText, Font = Theme.Body(9.5f), Margin = new Padding(0, 10, 12, 0),
        UseMnemonic = false,
    };
    private readonly ReadingToolSet? _before;
    private readonly CancellationTokenSource _closing = new();
    private string? _picturePath;
    private bool _showing;

    public ReadingToolsDialog(ReadingToolsStore store, VisionReaderSettings settings, string previewFolder, Action<IReadOnlyList<string>> saved)
    {
        _store = store;
        _settings = settings;
        _previewFolder = previewFolder;
        _saved = saved;
        _before = store.Load();

        Text = "Reading tools";
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        ShowInTaskbar = false;
        MinimizeBox = false;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1240, 760);
        MinimumSize = new Size(960, 600);

        // Left: the picture with the boxes, and the picture buttons under it.
        var latest = new DarkButton("Use camera image", ButtonKind.Neutral) { AutoSize = true };
        var open = new DarkButton("Open image...", ButtonKind.Neutral) { AutoSize = true };
        var addCode = new DarkButton("+ Code area", ButtonKind.Primary) { AutoSize = true };
        var addText = new DarkButton("+ Text area", ButtonKind.Primary) { AutoSize = true };
        latest.Click += (_, _) => OpenLatest();
        open.Click += (_, _) => OpenPicture();
        addCode.Click += (_, _) => StartDrawing(ReadingToolKind.Code);
        addText.Click += (_, _) => StartDrawing(ReadingToolKind.Text);
        _try.Click += async (_, _) => await TryAsync();
        var pictureButtons = PageKit.Buttons(latest, open, addCode, addText, _try);
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Panel, Padding = new Padding(18, 12, 12, 8) };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(_canvas, 0, 0);
        left.Controls.Add(pictureButtons, 0, 1);
        _status.Dock = DockStyle.Top;
        _status.Padding = new Padding(18, 8, 18, 4);
        _status.ForeColor = Theme.InfoText;
        Resize += (_, _) => _status.MaximumSize = new Size(Math.Max(1, ClientSize.Width), 0);

        // Right: the tools and the selected tool's settings.
        _list.Columns.Add("Tool", 110);
        _list.Columns.Add("Reads", 130);
        _list.Columns.Add("Pattern", 110);
        _list.Columns.Add("Result", 160);
        _list.Resize += (_, _) => FitColumns();
        Theme.DarkScrollBars(_list);
        _kind.Items.AddRange(["Code", "Text"]);
        _codeType.Items.AddRange([.. VisionReaderSettings.CodeTypes.Select(t => (object)t.Name)]);
        _chars.Items.AddRange([.. ReadingTool.CharSets.Select(c => (object)c.Name)]);
        _name.MaxLength = 32;
        _pattern.MaxLength = VisionReaderSettings.MaxDnMaskLength;
        _custom.MaxLength = VisionReaderSettings.MaxOcrCustomLength;
        var form = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, BackColor = Theme.Panel };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control control)
        {
            form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            form.Controls.Add(control, 0, form.RowCount++);
        }

        Add(_trialDetails);
        _trialDetails.ForeColor = Theme.BadText;
        form.Resize += (_, _) => _trialDetails.MaximumSize = new Size(Math.Max(1, form.ClientSize.Width - 8), 0);
        Add(Heading("Tool settings"));
        Add(PageKit.Pair(PageKit.Field("Field name", _name), PageKit.Field("Type", _kind)));
        _codeField = PageKit.Field("Code type", _codeType);
        _textField = PageKit.Field("Allowed characters", _chars);
        _customField = PageKit.Field("Custom characters", _custom);
        Add(_codeField);
        Add(_textField);
        Add(_customField);
        Add(PageKit.Field("Pattern", _pattern));
        Add(Note("Blank = any"));
        Add(_dotPrint);
        Add(_required);
        Add(Note("Check fails if this area cannot be read."));
        Add(_barcode);
        Add(PageKit.Buttons(_remove));
        Add(Note("Pattern: # a digit, @ a letter, * any one character; e.g. #################### (20 digits) or THA#######. "
                 + "A text tool with a pattern keeps only the part of its box that fits it. The minimum grade, decoder and "
                 + "whether a failed check rejects the bottle are set on the Camera page."));
        var settingsPanel = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Panel };
        settingsPanel.Controls.Add(form);
        Theme.DarkScrollBars(settingsPanel);
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Panel, Padding = new Padding(12, 12, 18, 8) };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
        right.Controls.Add(_toolCount, 0, 0);
        right.Controls.Add(_list, 0, 1);
        right.Controls.Add(settingsPanel, 0, 2);

        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Panel };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        split.Controls.Add(left, 0, 0);
        split.Controls.Add(right, 1, 0);

        var save = new DarkButton("Save", ButtonKind.Primary) { AutoSize = true };
        var cancel = new DarkButton("Close", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += (_, _) => TrySave();
        var bar = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, BackColor = Theme.Top, Padding = new Padding(18, 8, 18, 8) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        save.Margin = new Padding(0, 0, 8, 0);
        cancel.Margin = new Padding(0);
        bar.Controls.Add(_error, 0, 0);
        bar.Controls.Add(save, 1, 0);
        bar.Controls.Add(cancel, 2, 0);
        Controls.Add(split);
        Controls.Add(_status);
        Controls.Add(bar);
        CancelButton = cancel;

        _canvas.SelectionChanged += (_, _) => ShowSelected();
        _canvas.ToolsChanged += (_, _) => { ShowList(); ShowSelected(); };
        _canvas.Drawn += (_, _) => _status.Text = "Drag to move. Use the corners to resize.";
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (!_showing && _list.SelectedIndices.Count == 1)
            {
                _canvas.Choose(_list.SelectedIndices[0]);
            }
        };
        _name.TextChanged += (_, _) => Edit(t => t with { Name = _name.Text.Trim() });
        _kind.SelectedIndexChanged += (_, _) => Edit(t => t with { Kind = _kind.SelectedIndex == 1 ? ReadingToolKind.Text : ReadingToolKind.Code });
        _codeType.SelectedIndexChanged += (_, _) => Edit(t => t with { CodeType = VisionReaderSettings.CodeTypes[Math.Max(0, _codeType.SelectedIndex)].Key });
        _chars.SelectedIndexChanged += (_, _) => Edit(t => t with { Chars = ReadingTool.CharSets[Math.Max(0, _chars.SelectedIndex)].Key });
        _custom.TextChanged += (_, _) => Edit(t => t with { Custom = _custom.Text.Trim() });
        _pattern.TextChanged += (_, _) => Edit(t => t with { Pattern = _pattern.Text.Trim() });
        _dotPrint.CheckedChanged += (_, _) => Edit(t => t with { DotPrint = _dotPrint.Checked });
        _required.CheckedChanged += (_, _) => Edit(t => t with { Required = _required.Checked });
        _barcode.CheckedChanged += (_, _) =>
        {
            if (!_showing && _barcode.Checked && _canvas.Selected is { } index)
            {
                _canvas.SetBarcode(index);
            }
            else if (!_showing && !_barcode.Checked)
            {
                _showing = true;
                _barcode.Checked = true; // one tool is always the barcode: choose another tool's box to move it
                _showing = false;
            }
        };
        _remove.Click += (_, _) => _canvas.RemoveSelected();

        if (_before is not null)
        {
            _canvas.Tools.AddRange(_before.Tools);
        }

        if (File.Exists(store.PicturePath) && ShowPicture(store.PicturePath, keepBoxes: true))
        {
            _status.Text = "The picture the tools were drawn on. Add a code or text area, or choose a tool to change it.";
        }
        else if (!OpenLatest())
        {
            _status.Text = "Open an image or use the latest camera image.";
        }

        ShowList();
        ShowSelected();
    }

    /// <summary>Closing with changes not saved asks first (Save keeps them, Close throws them away).</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || DialogResult == DialogResult.OK || !HasChanges())
        {
            return;
        }

        var answer = MessageBox.Show(this, "The reading tools were changed but not saved. Close without saving?",
            "Reading tools", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
        {
            e.Cancel = true;
            DialogResult = DialogResult.None;
        }
    }

    private bool HasChanges() =>
        Current() is { } set ? (_before is null ? set.Tools.Count > 0 : set.ChangesFrom(_before).Count > 0) : false;

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closing.Cancel();
        _canvas.Picture?.Dispose();
        _closing.Dispose();
        base.OnFormClosed(e);
    }

    private bool OpenLatest()
    {
        var newest = _previewFolder.Length == 0 || !Directory.Exists(_previewFolder) ? null
            : new DirectoryInfo(_previewFolder).EnumerateFiles()
                .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp")
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        if (newest is null)
        {
            _status.Text = "No camera picture yet in the image preview folder: open a picture instead.";
            return false;
        }

        return ShowPicture(newest.FullName, keepBoxes: true);
    }

    private void OpenPicture()
    {
        using var dialog = new OpenFileDialog { Title = "Picture of the label", Filter = "Pictures (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp", CheckFileExists = true };
        if (_previewFolder.Length > 0 && Directory.Exists(_previewFolder))
        {
            dialog.InitialDirectory = _previewFolder;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            ShowPicture(dialog.FileName, keepBoxes: true);
        }
    }

    /// <summary>Shows a picture; boxes drawn on a picture of another size are scaled to this one.</summary>
    private bool ShowPicture(string path, bool keepBoxes)
    {
        Bitmap picture;
        try
        {
            using var stream = new MemoryStream(File.ReadAllBytes(path));
            using var read = Image.FromStream(stream);
            picture = new Bitmap(read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException)
        {
            _status.Text = $"The picture cannot be opened: {exception.Message}";
            return false;
        }

        var (oldWidth, oldHeight) = _canvas.Picture is { } shown ? (shown.Width, shown.Height) : (_before?.Width ?? 0, _before?.Height ?? 0);
        if (keepBoxes && oldWidth > 0 && (oldWidth, oldHeight) != (picture.Width, picture.Height))
        {
            double sx = picture.Width / (double)oldWidth, sy = picture.Height / (double)oldHeight;
            for (var i = 0; i < _canvas.Tools.Count; i++)
            {
                var t = _canvas.Tools[i];
                _canvas.Tools[i] = t with { X = (int)(t.X * sx), Y = (int)(t.Y * sy), Width = (int)(t.Width * sx), Height = (int)(t.Height * sy) };
            }
        }

        _canvas.Picture?.Dispose();
        _canvas.Picture = picture;
        _canvas.Results.Clear();
        _canvas.Invalidate();
        _picturePath = path;
        _status.Text = $"{Path.GetFileName(path)} · {picture.Width} x {picture.Height}. Add a code or text area, or choose a tool to change it.";
        ShowList();
        return true;
    }

    private void StartDrawing(ReadingToolKind kind)
    {
        if (_canvas.Picture is null)
        {
            _status.Text = "Open an image or use the latest camera image.";
            return;
        }

        if (_canvas.Tools.Count >= ReadingToolSet.MaxTools)
        {
            _status.Text = $"{ReadingToolSet.MaxTools} tools at most: remove one first.";
            return;
        }

        _canvas.StartDrawing(kind, NewName(kind));
        _status.Text = kind == ReadingToolKind.Code
            ? "Drag a box around the barcode." : "Drag a box around the printed text.";
    }

    private string NewName(ReadingToolKind kind)
    {
        var stem = kind == ReadingToolKind.Code ? "Code" : "Text";
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? stem : $"{stem}{n}";
            if (!_canvas.Tools.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return name;
            }
        }
    }

    private void Edit(Func<ReadingTool, ReadingTool> change)
    {
        if (_showing || _canvas.Selected is not { } index)
        {
            return;
        }

        _canvas.Tools[index] = change(_canvas.Tools[index]);
        _canvas.Results.Clear();
        _canvas.Invalidate();
        ShowList();
        ShowEnabled();
    }

    internal static string Failure(ReadingTool tool, ReadingToolTrial trial) => trial.Problem switch
    {
        "format" => $"Format mismatch\nExpected: {tool.Pattern}\nRead: {(trial.Value.Length == 0 ? "nothing" : trial.Value)}",
        "not read" => tool.Kind == ReadingToolKind.Text ? "Text not read" : "Code not read",
        "bad characters" => "Characters not allowed",
        var problem when problem.StartsWith("grade ", StringComparison.Ordinal) => $"Grade {problem[6..]} below minimum",
        _ => trial.Problem,
    };

    private void ShowList()
    {
        _showing = true;
        _toolCount.Text = $"Reading tools ({_canvas.Tools.Count}/{ReadingToolSet.MaxTools})";
        var failures = new List<string>();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var tool in _canvas.Tools)
        {
            var result = "";
            if (_canvas.Results.TryGetValue(tool.Name, out var trial))
            {
                result = trial.Passed ? "✓ " + trial.Value : Failure(tool, trial);
                if (!trial.Passed) failures.Add($"{tool.Name} · {result}");
            }
            _list.Items.Add(new ListViewItem([tool.Barcode ? tool.Name + " ·\nPrimary barcode" : tool.Name, tool.WhatText, tool.Pattern, result]));
        }
        _trialDetails.Text = string.Join(Environment.NewLine, failures);
        _trialDetails.Visible = failures.Count > 0;

        if (_canvas.Selected is { } index && index < _list.Items.Count)
        {
            _list.Items[index].Selected = true;
        }

        _list.EndUpdate();
        _showing = false;
    }

    private void ShowSelected()
    {
        _showing = true;
        var tool = _canvas.Selected is { } index ? _canvas.Tools[index] : null;
        _name.Text = tool?.Name ?? "";
        _kind.SelectedIndex = tool?.Kind == ReadingToolKind.Text ? 1 : 0;
        _codeType.SelectedIndex = Math.Max(0, VisionReaderSettings.CodeTypes.ToList().FindIndex(t => t.Key == (tool?.CodeType ?? "any")));
        _chars.SelectedIndex = Math.Max(0, ReadingTool.CharSets.ToList().FindIndex(c => c.Key == (tool?.Chars ?? "any")));
        _custom.Text = tool?.Custom ?? "";
        _pattern.Text = tool?.Pattern ?? "";
        _dotPrint.Checked = tool?.DotPrint ?? false;
        _required.Checked = tool?.Required ?? true;
        _barcode.Checked = tool?.Barcode ?? false;
        if (_canvas.Selected is { } selected)
        {
            foreach (ListViewItem item in _list.Items)
            {
                item.Selected = item.Index == selected;
            }
        }

        _showing = false;
        ShowEnabled();
    }

    private void ShowEnabled()
    {
        var tool = _canvas.Selected is { } index ? _canvas.Tools[index] : null;
        foreach (Control control in new Control[] { _name, _kind, _pattern, _required, _barcode, _remove })
        {
            control.Enabled = tool is not null;
        }

        _codeField.Visible = tool?.Kind == ReadingToolKind.Code;
        _textField.Visible = _dotPrint.Visible = tool?.Kind == ReadingToolKind.Text;
        _customField.Visible = tool is { Kind: ReadingToolKind.Text, Chars: "custom" };
        if (tool is not null && _canvas.Picture is not null)
            _status.Text = "Drag to move. Use the corners to resize.";
        _codeType.Enabled = tool?.Kind == ReadingToolKind.Code;
        _chars.Enabled = _dotPrint.Enabled = tool?.Kind == ReadingToolKind.Text;
        _custom.Enabled = tool is { Kind: ReadingToolKind.Text, Chars: "custom" };
    }

    /// <summary>The columns share the list's width (26% / 20% / 18% / the rest), so no sideways scroll bar.</summary>
    private void FitColumns()
    {
        var width = _list.ClientSize.Width - 2;
        if (width < 100 || _list.Columns.Count < 4)
        {
            return;
        }

        _list.Columns[0].Width = width * 26 / 100;
        _list.Columns[1].Width = width * 20 / 100;
        _list.Columns[2].Width = width * 18 / 100;
        _list.Columns[3].Width = width - _list.Columns[0].Width - _list.Columns[1].Width - _list.Columns[2].Width;
    }

    private ReadingToolSet? Current() =>
        _canvas.Picture is { } picture ? new ReadingToolSet(picture.Width, picture.Height, [.. _canvas.Tools]) : null;

    private async Task TryAsync()
    {
        _error.Text = "";
        if (Current() is not { } set || _picturePath is null)
        {
            _status.Text = "Open an image or use the latest camera image.";
            return;
        }

        if (set.Problem() is { } problem)
        {
            _error.Text = problem;
            return;
        }

        if (VisionReaderHost.InstalledProgram() is not { } program)
        {
            _error.Text = "The reader program is not installed with this Smart Track, so the tools cannot be tried here.";
            return;
        }

        _try.Enabled = false;
        _status.Text = "Reading the picture with these tools (a few seconds: the reader loads its engines)...";
        try
        {
            var trial = await ReadingToolsTrial.RunAsync(program, _picturePath, set, _settings, _closing.Token);
            if (IsDisposed)
            {
                return;
            }

            _canvas.Results.Clear();
            if (!trial.Ok)
            {
                _error.Text = trial.Error;
                _status.Text = "Not tried.";
            }
            else
            {
                foreach (var tool in trial.Tools)
                {
                    _canvas.Results[tool.Name] = tool;
                }

                var summary = trial.Check == "OK" ? "PASS" : trial.Check;
                _status.Text = $"Image test only. {summary} · {trial.Milliseconds:0} ms";
            }

            _canvas.Invalidate();
            ShowList();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!IsDisposed)
            {
                _try.Enabled = true;
            }
        }
    }

    private void TrySave()
    {
        _error.Text = "";
        if (Current() is not { } set)
        {
            _error.Text = "Open an image or use the latest camera image.";
            return;
        }

        if (set.Problem() is { } problem)
        {
            _error.Text = problem;
            return;
        }

        var changes = set.ChangesFrom(_before);
        if (changes.Count == 0)
        {
            _error.Text = "Nothing changed.";
            return;
        }

        var shown = string.Join("\n", changes.Take(12).Select(c => "• " + c)) + (changes.Count > 12 ? $"\n• and {changes.Count - 12} more" : "");
        if (MessageBox.Show(this, $"Save these reading tools?\n\n{shown}\n\nThe reader restarts with them when Read is Reading tools; "
                + "the tools in force until now are kept in the history.", "Save reading tools", MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question) != DialogResult.OK)
        {
            return;
        }

        string? picture = null;
        if (_canvas.Picture is { } bitmap)
        {
            picture = Path.Combine(Path.GetTempPath(), $"smarttrack-tools-{Guid.NewGuid():N}.png");
            bitmap.Save(picture, System.Drawing.Imaging.ImageFormat.Png);
        }

        try
        {
            if (_store.Save(set, picture, DateTimeOffset.UtcNow) is { } failed)
            {
                _error.Text = failed;
                return;
            }
        }
        finally
        {
            if (picture is not null)
            {
                try
                {
                    File.Delete(picture);
                }
                catch (IOException)
                {
                }
            }
        }

        _saved(changes);
        DialogResult = DialogResult.OK;
        Close();
    }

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

    private static TextBox Input(bool mono = false) => new()
    {
        BackColor = Theme.Well, ForeColor = Theme.Ink, BorderStyle = BorderStyle.FixedSingle,
        Font = mono ? Theme.Mono(10.5f) : Theme.Body(10.5f), Anchor = AnchorStyles.Left | AnchorStyles.Right,
    };

    private static CheckBox Check(string text) => new()
    {
        AutoSize = true, MinimumSize = new Size(0, 44), Text = text, ForeColor = Theme.Ink, Font = Theme.Body(10f), Margin = new Padding(0, 4, 0, 2), UseMnemonic = false,
    };
}

/// <summary>The picture with the tools' boxes: draws, moves and resizes them with the mouse or a finger.</summary>
internal sealed class ReadingToolsCanvas : Control
{
    private const int HandleReach = 22;
    private (ReadingToolKind Kind, string Name)? _drawing;
    private Point? _start;
    private Rectangle _startBox;
    private int _corner = -1; // -1 move, 0..3 the corner being dragged
    private Rectangle? _rubber;

    public ReadingToolsCanvas()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        BackColor = Theme.Well;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Bitmap? Picture { get; set; }

    public List<ReadingTool> Tools { get; } = [];

    public Dictionary<string, ReadingToolTrial> Results { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int? Selected { get; private set; }

    public event EventHandler? SelectionChanged;

    public event EventHandler? ToolsChanged;

    public event EventHandler? Drawn;

    public void StartDrawing(ReadingToolKind kind, string name)
    {
        _drawing = (kind, name);
        Cursor = Cursors.Cross;
    }

    public void Choose(int index)
    {
        Selected = index;
        Invalidate();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetBarcode(int index)
    {
        for (var i = 0; i < Tools.Count; i++)
        {
            Tools[i] = Tools[i] with { Barcode = i == index };
        }

        Results.Clear();
        Invalidate();
        ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveSelected()
    {
        if (Selected is not { } index)
        {
            return;
        }

        var wasBarcode = Tools[index].Barcode;
        Tools.RemoveAt(index);
        if (wasBarcode && Tools.Count > 0)
        {
            Tools[0] = Tools[0] with { Barcode = true };
        }

        Selected = Tools.Count == 0 ? null : Math.Min(index, Tools.Count - 1);
        Results.Clear();
        Invalidate();
        ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Where the picture is drawn (fitted, centred) and its scale.</summary>
    private (RectangleF Area, float Scale) Fit()
    {
        if (Picture is null || Width < 2 || Height < 2)
        {
            return (RectangleF.Empty, 1f);
        }

        var scale = Math.Min(Width / (float)Picture.Width, Height / (float)Picture.Height);
        var w = Picture.Width * scale;
        var h = Picture.Height * scale;
        return (new RectangleF((Width - w) / 2, (Height - h) / 2, w, h), scale);
    }

    private Rectangle ToScreen(ReadingTool tool)
    {
        var (area, scale) = Fit();
        return Rectangle.Round(new RectangleF(area.X + tool.X * scale, area.Y + tool.Y * scale, tool.Width * scale, tool.Height * scale));
    }

    private Point ToPicture(Point p)
    {
        var (area, scale) = Fit();
        return new Point(
            Math.Clamp((int)((p.X - area.X) / scale), 0, Picture!.Width),
            Math.Clamp((int)((p.Y - area.Y) / scale), 0, Picture.Height));
    }

    private static Point[] Corners(Rectangle r) => [new(r.Left, r.Top), new(r.Right, r.Top), new(r.Right, r.Bottom), new(r.Left, r.Bottom)];

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (Picture is null || e.Button != MouseButtons.Left)
        {
            return;
        }

        Focus();
        _start = e.Location;
        if (_drawing is not null)
        {
            _rubber = new Rectangle(e.Location, Size.Empty);
            return;
        }

        var reach = PageKit.Px(this, HandleReach);
        if (Selected is { } current)
        {
            var box = ToScreen(Tools[current]);
            var corners = Corners(box);
            // Preserve a move target in the centre even when the four touch targets overlap.
            var centre = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
            foreach (var c in Enumerable.Range(0, 4).OrderBy(i => Math.Abs(corners[i].X - e.X) + Math.Abs(corners[i].Y - e.Y)))
            {
                if (Math.Abs(corners[c].X - e.X) <= reach && Math.Abs(corners[c].Y - e.Y) <= reach
                    && (Math.Abs(e.X - centre.X) > box.Width / 5 || Math.Abs(e.Y - centre.Y) > box.Height / 5))
                {
                    _corner = c;
                    _startBox = Box(Tools[current]);
                    return;
                }
            }
        }

        // The smallest box under the pointer (a box inside another one can still be chosen).
        var hit = Enumerable.Range(0, Tools.Count).Where(i => ToScreen(Tools[i]).Contains(e.Location))
            .OrderBy(i => Tools[i].Width * Tools[i].Height).Cast<int?>().FirstOrDefault();
        _corner = -1;
        if (hit is { } index)
        {
            _startBox = Box(Tools[index]);
            Choose(index);
        }
        else
        {
            _start = null;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_start is not { } start || Picture is null)
        {
            UpdateCursor(e.Location);
            return;
        }

        if (_drawing is not null)
        {
            _rubber = Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y));
            Invalidate();
            return;
        }

        if (Selected is not { } index)
        {
            return;
        }

        var scale = Fit().Scale;
        var dx = (int)((e.X - start.X) / scale);
        var dy = (int)((e.Y - start.Y) / scale);
        var b = _startBox;
        Rectangle moved;
        if (_corner < 0)
        {
            moved = new Rectangle(Math.Clamp(b.X + dx, 0, Picture.Width - b.Width), Math.Clamp(b.Y + dy, 0, Picture.Height - b.Height), b.Width, b.Height);
        }
        else
        {
            int left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom;
            if (_corner is 0 or 3) left = Math.Clamp(left + dx, 0, right - ReadingToolSet.MinBox);
            if (_corner is 1 or 2) right = Math.Clamp(right + dx, left + ReadingToolSet.MinBox, Picture.Width);
            if (_corner is 0 or 1) top = Math.Clamp(top + dy, 0, bottom - ReadingToolSet.MinBox);
            if (_corner is 2 or 3) bottom = Math.Clamp(bottom + dy, top + ReadingToolSet.MinBox, Picture.Height);
            moved = Rectangle.FromLTRB(left, top, right, bottom);
        }

        Tools[index] = Tools[index] with { X = moved.X, Y = moved.Y, Width = moved.Width, Height = moved.Height };
        Results.Remove(Tools[index].Name);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_start is null)
        {
            return;
        }

        if (_drawing is { } drawing && _rubber is { } rubber && Picture is not null)
        {
            var a = ToPicture(rubber.Location);
            var b = ToPicture(new Point(rubber.Right, rubber.Bottom));
            if (b.X - a.X >= ReadingToolSet.MinBox && b.Y - a.Y >= ReadingToolSet.MinBox)
            {
                Tools.Add(new ReadingTool(drawing.Name, drawing.Kind, a.X, a.Y, b.X - a.X, b.Y - a.Y, Barcode: Tools.Count == 0));
                _drawing = null;
                Cursor = Cursors.Default;
                Selected = Tools.Count - 1;
                Drawn?.Invoke(this, EventArgs.Empty);
            }

            _rubber = null;
            _start = null;
            Invalidate();
            ToolsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _start = null;
        ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateCursor(Point p)
    {
        if (_drawing is not null || Picture is null)
        {
            return;
        }

        var reach = PageKit.Px(this, HandleReach);
        if (Selected is { } index && Corners(ToScreen(Tools[index])).Any(c => Math.Abs(c.X - p.X) <= reach && Math.Abs(c.Y - p.Y) <= reach))
        {
            Cursor = Cursors.SizeNWSE;
        }
        else
        {
            Cursor = Tools.Any(t => ToScreen(t).Contains(p)) ? Cursors.SizeAll : Cursors.Default;
        }
    }

    private static Rectangle Box(ReadingTool tool) => new(tool.X, tool.Y, tool.Width, tool.Height);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Well);
        if (Picture is null)
        {
            TextRenderer.DrawText(g, "No picture", Theme.Body(11f), ClientRectangle, Theme.Ink3,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var (area, _) = Fit();
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(Picture, area);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (var i = 0; i < Tools.Count; i++)
        {
            ReadingToolOverlay.DrawBox(this, g, ToScreen(Tools[i]), Tools[i], Results.TryGetValue(Tools[i].Name, out var r) ? r : null, i == Selected);
        }

        if (Selected is { } index)
        {
            var size = PageKit.Px(this, 8);
            using var handle = new SolidBrush(Theme.Ink);
            foreach (var c in Corners(ToScreen(Tools[index])))
            {
                g.FillRectangle(handle, c.X - size / 2, c.Y - size / 2, size, size);
            }
        }

        if (_rubber is { } rubber)
        {
            using var pen = new Pen(Theme.Cyan, PageKit.Px(this, 2)) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(pen, rubber);
        }
    }
}

/// <summary>How a tool's box is drawn, in the editor and on the Console's picture.</summary>
internal static class ReadingToolOverlay
{
    /// <summary>Cyan before a result; green when it passed, red when it did not; the name (and value) on a tab above.</summary>
    public static void DrawBox(Control owner, Graphics g, Rectangle box, ReadingTool tool, ReadingToolTrial? result, bool selected)
    {
        var color = result is null ? Theme.Cyan : result.Passed ? Theme.Pass : Theme.Red;
        using (var pen = new Pen(color, PageKit.Px(owner, selected ? 3 : 2)))
        {
            g.DrawRectangle(pen, box);
        }

        var outcome = result is null ? "" : result.Passed ? result.Value
            : ReadingToolsDialog.Failure(tool, result).Split('\n')[0];
        var label = (tool.Barcode ? "★ " : "") + tool.Name + (outcome.Length == 0 ? "" : ": " + outcome);
        DrawTab(g, box, label, color, Theme.Body(9f, FontStyle.Bold));
    }

    public static void DrawTab(Graphics g, Rectangle box, string label, Color color, Font font)
    {
        var size = TextRenderer.MeasureText(g, label, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        var tab = new Rectangle(box.Left, box.Top - size.Height - 4, size.Width + 8, size.Height + 4);
        if (tab.Top < 0)
        {
            tab.Y = box.Top;
        }

        using (var back = new SolidBrush(Color.FromArgb(220, color)))
        {
            g.FillRectangle(back, tab);
        }

        TextRenderer.DrawText(g, label, font, tab, Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}
