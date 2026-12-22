using System.Diagnostics;
using System.Runtime.InteropServices;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client.Ui;

/// <summary>One labelled value of the scan details.</summary>
internal sealed record DetailLine(string Label, string Value, bool Mono = false);

/// <summary>A titled group of values (Result, Camera, Product, Traceability, Record).</summary>
internal sealed record DetailGroup(string Title, IReadOnlyList<DetailLine> Lines);

/// <summary>What the Scan details window shows. <paramref name="EventId"/> null: nothing was submitted, so no picture.</summary>
internal sealed record ScanDetails(
    ScanRowStatus Status,
    string StatusText,
    string Barcode,
    DateTimeOffset CapturedAt,
    Guid? EventId,
    IReadOnlyList<DetailGroup> Groups);

/// <summary>
/// The details of one scan (Live results and History): the result in a coloured banner, the values in groups on the
/// left, and the camera picture on the right from the image archive, or why there is none. Changes nothing.
/// </summary>
internal sealed class ScanDetailsDialog : Form
{
    private readonly PictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Theme.Well };
    private readonly Label _imageMessage = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Ink2, BackColor = Theme.Well,
        Font = Theme.Body(11f), Padding = new Padding(24),
    };
    private readonly Label _imagePath = new() { Dock = DockStyle.Fill, AutoSize = true, UseMnemonic = false, ForeColor = Theme.Ink3, Font = Theme.Body(8.5f), TextAlign = ContentAlignment.MiddleLeft };
    private readonly DarkButton _openImage = new("Open image") { AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
    private readonly DarkButton _openFolder = new("Open folder") { AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
    private readonly ScanDetails _details;
    private readonly ImageArchive? _archive;
    private string? _imageFile;

    public ScanDetailsDialog(ScanDetails details, ImageArchive? archive)
    {
        _details = details;
        _archive = archive;
        Text = "Scan details";
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = true;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1180, 720);
        MinimumSize = new Size(760, 480);

        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(12, 8, 12, 8) };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        split.Controls.Add(BuildValues(), 0, 0);
        split.Controls.Add(BuildImage(), 1, 0);

        var copy = new DarkButton("Copy details") { AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
        copy.Click += (_, _) => CopyText();
        var close = new DarkButton("Close", ButtonKind.Primary) { AutoSize = true, MinimumSize = new Size(140, 0), Margin = new Padding(8, 0, 0, 0), DialogResult = DialogResult.OK };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(12, 6, 12, 10),
            BackColor = Theme.Bg,
        };
        buttons.Controls.Add(close);
        buttons.Controls.Add(copy);

        Controls.Add(split);
        Controls.Add(buttons);
        Controls.Add(BuildBanner());
        AcceptButton = close;
        CancelButton = close;
        Load += (_, _) => FitScreen();
        Shown += (_, _) => LoadImage();
    }

    /// <summary>Never larger than the screen (a 1280x720 touch PC at a high scale): then it opens maximized.</summary>
    private void FitScreen()
    {
        var area = Screen.FromControl(Owner ?? this).WorkingArea;
        if (Width > area.Width * 0.95 || Height > area.Height * 0.95)
        {
            WindowState = FormWindowState.Maximized;
        }
    }

    private Control BuildBanner()
    {
        var (fore, back, border) = Theme.Badge(_details.Status);
        var banner = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, RowCount = 1,
            BackColor = back, Padding = new Padding(18, 8, 18, 8),
        };
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        banner.Paint += (_, e) =>
        {
            using var pen = new Pen(border, 2);
            e.Graphics.DrawLine(pen, 0, banner.Height - 1, banner.Width, banner.Height - 1);
            using var accent = new SolidBrush(Theme.Accent(_details.Status));
            e.Graphics.FillRectangle(accent, 0, 0, 6, banner.Height);
        };
        banner.Controls.Add(new Label
        {
            Text = _details.StatusText, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = fore, Font = Theme.Head(24f, FontStyle.Bold),
            Margin = new Padding(0, 0, 28, 0),
        }, 0, 0);
        banner.Controls.Add(new Label
        {
            Text = _details.Barcode.Length == 0 ? "(no barcode)" : _details.Barcode, AutoSize = false, Dock = DockStyle.Fill,
            AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Ink, Font = Theme.Mono(20f),
        }, 1, 0);
        var local = _details.CapturedAt.ToLocalTime();
        banner.Controls.Add(new Label
        {
            Text = $"{local:yyyy-MM-dd}\n{local:HH:mm:ss.fff}", AutoSize = true, Anchor = AnchorStyles.Right, TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Theme.Ink2, Font = Theme.Body(11f),
        }, 2, 0);
        return banner;
    }

    private Control BuildValues()
    {
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Bg, Margin = new Padding(0, 0, 10, 0) };
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, BackColor = Theme.Bg,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var group in _details.Groups)
        {
            var lines = group.Lines.Where(line => line.Value.Length > 0).ToList();
            if (lines.Count == 0)
            {
                continue;
            }

            var title = new Label
            {
                Text = group.Title, AutoSize = true, ForeColor = Theme.Cyan, Font = Theme.Head(10f, FontStyle.Bold),
                Margin = new Padding(0, table.RowCount == 0 ? 2 : 14, 0, 4),
            };
            table.RowCount++;
            table.Controls.Add(title, 0, table.RowCount - 1);
            table.SetColumnSpan(title, 2);
            foreach (var line in lines)
            {
                table.RowCount++;
                table.Controls.Add(new Label
                {
                    Text = line.Label, AutoSize = true, ForeColor = Theme.Ink3, Font = Theme.Body(9.5f), Margin = new Padding(0, 3, 8, 3),
                }, 0, table.RowCount - 1);
                var value = new TextBox
                {
                    Text = line.Value, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Theme.Bg, ForeColor = Theme.Ink,
                    Font = line.Mono ? Theme.Mono(10f) : Theme.Body(10f), Dock = DockStyle.Fill, TabStop = false, Multiline = true,
                    WordWrap = true, Margin = new Padding(0, 3, 0, 3),
                };
                value.Height = LineHeight(value, line.Value);
                value.Resize += (_, _) => value.Height = LineHeight(value, line.Value);
                table.Controls.Add(value, 1, table.RowCount - 1);
            }
        }

        scroll.Controls.Add(table);
        return scroll;
    }

    private static int LineHeight(TextBox box, string text)
    {
        var width = Math.Max(80, box.Width);
        var size = TextRenderer.MeasureText(text, box.Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
        return Math.Max(box.Font.Height, size.Height) + 2;
    }

    private Control BuildImage()
    {
        var frame = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Panel, Padding = new Padding(10) };
        frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        frame.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        frame.Controls.Add(new Label
        {
            Text = "Image", AutoSize = true, ForeColor = Theme.Cyan, Font = Theme.Head(10f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6),
        }, 0, 0);
        var holder = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Well, Margin = new Padding(0) };
        holder.Controls.Add(_picture);
        holder.Controls.Add(_imageMessage);
        frame.Controls.Add(holder, 0, 1);

        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, AutoSize = true, BackColor = Theme.Panel, Margin = new Padding(0, 8, 0, 0) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.Controls.Add(_imagePath, 0, 0);
        bar.Resize += (_, _) => _imagePath.MaximumSize = new Size(Math.Max(40, bar.ClientSize.Width
            - _openImage.Width - _openFolder.Width - _openImage.Margin.Horizontal - _openFolder.Margin.Horizontal - 10), 0);
        bar.Controls.Add(_openImage, 1, 0);
        bar.Controls.Add(_openFolder, 2, 0);
        _openImage.Click += (_, _) => Open(_imageFile);
        _openFolder.Click += (_, _) => OpenFolder();
        frame.Controls.Add(bar, 0, 2);
        ShowMessage("Looking for the picture...");
        return frame;
    }

    private void LoadImage()
    {
        if (_archive is null)
        {
            ShowMessage("No picture: the image archive is not available in this window.");
            return;
        }

        if (_details.EventId is not { } eventId)
        {
            ShowMessage("No picture: nothing was submitted for this row.");
            return;
        }

        var lookup = _archive.Find(eventId, _details.CapturedAt, _details.StatusText);
        if (lookup.Path is not { } path)
        {
            ShowMessage(lookup.Message);
            return;
        }

        try
        {
            // Read into memory: the file is never held open (cleanup can remove it while this window is open).
            using var stream = new MemoryStream(File.ReadAllBytes(path));
            using var image = Image.FromStream(stream);
            _picture.Image = new Bitmap(image);
            _imageFile = path;
            _imagePath.Text = path;
            _picture.Visible = true;
            _imageMessage.Visible = false;
            _openImage.Enabled = true;
            _openFolder.Enabled = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or OutOfMemoryException or ExternalException)
        {
            ShowMessage("The picture was recorded but cannot be opened: " + exception.Message);
            _imagePath.Text = path;
            _imageFile = path;
            _openFolder.Enabled = true;
        }
    }

    private void ShowMessage(string message)
    {
        _imageMessage.Text = message;
        _imageMessage.Visible = true;
        _picture.Visible = false;
        _openImage.Enabled = false;
        _openFolder.Enabled = _archive is not null;
        _imagePath.Text = _archive is null ? "" : "Archive: " + _archive.Settings.Folder;
    }

    private void OpenFolder()
    {
        if (_imageFile is not null && File.Exists(_imageFile))
        {
            // Explorer opens the folder with the picture selected.
            Start("explorer.exe", $"/select,\"{_imageFile}\"");
            return;
        }

        if (_archive is not null)
        {
            Open(_archive.Settings.Folder);
        }
    }

    private void Open(string? path)
    {
        if (path is null)
        {
            return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            _imagePath.Text = "Not found: " + path;
            return;
        }

        Start(path, null);
    }

    private void Start(string file, string? arguments)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(file) { Arguments = arguments ?? "", UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _imagePath.Text = "Cannot open: " + exception.Message;
        }
    }

    private void CopyText()
    {
        var lines = new List<string> { $"{_details.StatusText}  {_details.Barcode}  {_details.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}" };
        foreach (var group in _details.Groups)
        {
            lines.Add("");
            lines.Add(group.Title);
            lines.AddRange(group.Lines.Where(line => line.Value.Length > 0).Select(line => $"  {line.Label}: {line.Value}"));
        }

        if (_imageFile is not null)
        {
            lines.Add("");
            lines.Add("Image: " + _imageFile);
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
        }
        catch (ExternalException)
        {
            // The clipboard is busy: nothing copied.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _picture.Image?.Dispose();
        }

        base.Dispose(disposing);
    }
}
