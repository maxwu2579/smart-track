using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SmartTrack.Client;

/// <summary>Independent preview with a single pending decode job and bitmap mailbox.</summary>
internal sealed class FolderPreviewPanel : UserControl
{
    private readonly PictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Visible = false };
    private readonly Label _emptyState = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Theme.Ink2,
        BackColor = Color.FromArgb(12, 22, 36),
        Font = Theme.Head(11f, FontStyle.Bold),
        Padding = new Padding(16),
        UseMnemonic = false,
    };
    private readonly Label _status = new()
    {
        Dock = DockStyle.Bottom,
        AutoSize = false,
        ForeColor = Theme.Ink2,
        Font = Theme.Body(9.5f),
        TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true,
        Padding = new Padding(4, 0, 4, 0),
        UseMnemonic = false,
    };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 100 };
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _decodeWake = new(0, 1);
    private readonly ImageNumberMatcher? _matcher;
    private readonly string _state;
    private readonly ILogger _logger;
    private FolderImageSource? _source;
    private readonly ImageArchive? _archive;
    private Bitmap? _pending;
    private DecodeJob? _job;
    private ImageMatchState? _scheduledState;
    private string _message = "";
    private string _sourceStatus = "";
    private long _revision;
    private bool _closed;
    private bool _clearRequested;
    private int _writing;
    private int _sequence;
    private sealed record DecodeJob(PreviewImage Image, long Revision, string Message);
    private ReadingToolSet? _tools;
    private (DateTime Tools, DateTime Settings) _toolsStamp;
    private readonly Dictionary<string, string> _toolValues = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string> _toolsFailed = new Dictionary<string, string>();
    private bool _toolsRead;

    public string Folder { get; }
    public string NumberField { get; }
    public bool UsesImageNumbers => _matcher is not null;
    public int NextTestNumber => Volatile.Read(ref _sequence) + 1;

    public FolderPreviewPanel(string folder, string state, ImagePreviewOptions? options = null, ILogger? logger = null,
        ImageArchive? archive = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _archive = archive;
        Folder = folder;
        _state = state;
        NumberField = options?.NumberField ?? "Img";
        if (options?.Match == "ImageNumber")
        {
            _matcher = new ImageNumberMatcher(NumberField, options.MatchTimeoutMilliseconds);
        }

        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(12, 22, 36);
        Controls.Add(_picture);
        Controls.Add(_emptyState);
        Controls.Add(_status);
        _status.Visible = false;
        ApplyStatusHeight();
        _message = $"Waiting for images in {folder}...";
        _status.Text = _message;
        _emptyState.Text = _message;
        _ = Task.Run(DecodeLoopAsync);
        _ = Task.Run(() => StartSource(folder, state));
        _refresh.Tick += (_, _) => RefreshImage();
        _refresh.Start();
        _picture.Cursor = Cursors.Hand;
        _picture.Click += (_, _) => ShowLarge();
        _picture.Paint += (_, e) => DrawTools(e.Graphics);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyStatusHeight();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyStatusHeight();
    }

    private void ApplyStatusHeight()
    {
        var textHeight = TextRenderer.MeasureText("Ag", _status.Font).Height;
        var wanted = Math.Max(PageKit.Px(this, 26), textHeight + PageKit.Px(this, 8));
        if (_status.Height != wanted)
        {
            _status.Height = wanted;
        }
    }

    // Full screen, on a copy: the preview may replace and dispose its image while the viewer is open.
    private void ShowLarge()
    {
        if (_picture.Image is not { } shown)
        {
            return;
        }

        using var copy = new Bitmap(shown);
        using var viewer = new Form
        {
            Text = _status.Text,
            WindowState = FormWindowState.Maximized,
            BackColor = Color.Black,
            KeyPreview = true,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
        };
        var picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = copy, Cursor = Cursors.Hand };
        var caption = new Label
        {
            Dock = DockStyle.Bottom, Text = _status.Text + "   ·   click or Esc to close", ForeColor = Color.Gainsboro,
            Font = Theme.Body(11f), TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false,
        };
        // As high as its text at the display's scaling (a fixed pixel height cuts it off at 200 %).
        caption.Height = TextRenderer.MeasureText("Ag", caption.Font).Height + 16;
        viewer.Controls.Add(picture);
        viewer.Controls.Add(caption);
        picture.Click += (_, _) => viewer.Close();
        viewer.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                viewer.Close();
            }
        };
        viewer.ShowDialog(FindForm());
        picture.Image = null;
    }

    private void StartSource(string folder, string state)
    {
        try
        {
            var problem = FolderImageSource.FolderProblem(folder, AppContext.BaseDirectory, state);
            if (problem is not null)
            {
                SetMessage(problem);
                return;
            }

            var source = new FolderImageSource(folder, AppContext.BaseDirectory, state, UsesImageNumbers);
            source.ImageReceived += ReceiveImage;
            source.StatusChanged += SetMessage;
            lock (_sync)
            {
                if (_closed)
                {
                    _ = source.DisposeAsync();
                    return;
                }

                _source = source;
                source.Start();
            }
        }
        catch
        {
            SetMessage("Image folder could not be monitored.");
        }
    }

    // Called only for a newly emitted scan in this window, not when selecting old rows.
    public void ShowResult(IReadOnlyList<CameraField> fields, string barcode, DateTimeOffset at)
    {
        ShowToolResult(fields);
        if (_matcher is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            _sourceStatus = "";
            _pending?.Dispose();
            _pending = null;
            ApplyMatch(_matcher.Result(fields, barcode, at));
            var old = _picture.Image;
            _picture.Image = null;
            old?.Dispose();
        }
    }

    /// <summary>
    /// The reading tools (Read: Reading tools) are drawn on the picture: green when the last result read them, red when its
    /// Check names them, grey when an optional tool found nothing. Read again when the tools or reader settings change.
    /// </summary>
    private void ShowToolResult(IReadOnlyList<CameraField> fields)
    {
        try
        {
            var toolsStore = new ReadingToolsStore(_state);
            var readerStore = new VisionReaderStore(_state);
            var stamp = (File.Exists(toolsStore.FilePath) ? File.GetLastWriteTimeUtc(toolsStore.FilePath) : DateTime.MinValue,
                File.Exists(readerStore.FilePath) ? File.GetLastWriteTimeUtc(readerStore.FilePath) : DateTime.MinValue);
            if (stamp != _toolsStamp)
            {
                _toolsStamp = stamp;
                var reader = readerStore.Load();
                _tools = reader.Enabled && reader.Read == VisionReadMode.Tools ? toolsStore.Load() : null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _tools = null;
        }

        _toolValues.Clear();
        foreach (var field in fields)
        {
            _toolValues[field.Name] = field.Value;
        }

        _toolsFailed = ReadingToolCheck.Failed(fields.FirstOrDefault(f => f.Name == "Check")?.Value);
        _toolsRead = true;
        _picture.Invalidate();
    }

    private void DrawTools(Graphics g)
    {
        if (_tools is not { } tools || !_toolsRead || _picture.Image is not { } image || image.Width == 0 || image.Height == 0)
        {
            return;
        }

        // Where PictureBoxSizeMode.Zoom put the picture, then the boxes scaled from the picture they were drawn on.
        var scale = Math.Min(_picture.ClientSize.Width / (float)image.Width, _picture.ClientSize.Height / (float)image.Height);
        var left = (_picture.ClientSize.Width - image.Width * scale) / 2;
        var top = (_picture.ClientSize.Height - image.Height * scale) / 2;
        float sx = image.Width / (float)tools.Width * scale, sy = image.Height / (float)tools.Height * scale;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        foreach (var tool in tools.Tools)
        {
            var box = Rectangle.Round(new RectangleF(left + tool.X * sx, top + tool.Y * sy, tool.Width * sx, tool.Height * sy));
            var failed = _toolsFailed.TryGetValue(tool.Name, out var problem);
            var value = _toolValues.TryGetValue(tool.Name, out var read) ? read : tool.Barcode && _toolValues.TryGetValue("Barcode", out var kept) ? kept : "";
            var trial = new ReadingToolTrial(tool.Name, value, !failed, failed ? problem! : value.Length == 0 ? "not read" : "", null, "", tool.Barcode);
            if (!failed && value.Length == 0)
            {
                using var pen = new Pen(Theme.Unconfirmed, PageKit.Px(this, 2)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
                g.DrawRectangle(pen, box);
                ReadingToolOverlay.DrawTab(g, box, tool.Name, Theme.Unconfirmed, Theme.Body(8.5f, FontStyle.Bold));
                continue;
            }

            ReadingToolOverlay.DrawBox(this, g, box, tool, trial, selected: false);
        }
    }

    private void ReceiveImage(PreviewImage image)
    {
        try
        {
            // A copy for the image archive (kept with its scan); the preview below is unchanged.
            _archive?.OfferImage(image.FileName, image.Bytes);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Image archive: a picture was not taken");
        }

        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            _sourceStatus = "";
            if (_matcher is not null)
            {
                ApplyMatch(_matcher.Image(image));
            }
            else
            {
                _revision++;
                QueueDecode(new DecodeJob(image, _revision,
                    $"Latest camera image {image.ReceivedAt:HH:mm:ss} \u00b7 not linked to a scan result"));
            }
        }
    }

    private void ApplyMatch(ImageMatchState state)
    {
        _message = state.Status;
        if (ReferenceEquals(state, _scheduledState))
        {
            return;
        }

        _scheduledState = state;
        if (state.Status.Contains("not received", StringComparison.Ordinal) || state.Status == "No image number in this result")
        {
            _logger.LogWarning("Image matching: {Reason}", state.Status);
        }
        _revision = state.Revision;
        if (state.Image is null)
        {
            _job = null;
            _pending?.Dispose();
            _pending = null;
            _clearRequested = true;
        }
        else
        {
            QueueDecode(new DecodeJob(state.Image, state.Revision, state.Status));
        }
    }

    private void QueueDecode(DecodeJob job)
    {
        _job = job;
        if (_decodeWake.CurrentCount == 0)
        {
            _decodeWake.Release();
        }
    }

    private async Task DecodeLoopAsync()
    {
        try
        {
            while (true)
            {
                await _decodeWake.WaitAsync(_stop.Token).ConfigureAwait(false);
                DecodeJob? job;
                lock (_sync)
                {
                    job = _job;
                    _job = null;
                }

                if (job is null)
                {
                    continue;
                }

                try
                {
                    using var stream = new MemoryStream(job.Image.Bytes, writable: false);
                    using var decoded = Image.FromStream(stream);
                    if (decoded.Width > 8000 || decoded.Height > 8000)
                    {
                        throw new InvalidDataException();
                    }

                    var copy = new Bitmap(decoded);
                    lock (_sync)
                    {
                        if (_closed || job.Revision != _revision)
                        {
                            copy.Dispose();
                            continue;
                        }

                        _pending?.Dispose();
                        _pending = copy;
                        _message = job.Message;
                    }

                    ShowPendingNow();
                }
                catch
                {
                    lock (_sync)
                    {
                        if (!_closed && job.Revision == _revision)
                        {
                            SetMessage("Image could not be decoded or exceeds 8000 pixels.");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Window shutdown; pending work is dropped.
        }
    }

    // A decoded image is shown at once instead of on the next refresh tick; the tick stays as the fallback.
    private void ShowPendingNow()
    {
        try
        {
            if (IsHandleCreated && !IsDisposed && !Disposing)
            {
                BeginInvoke(new MethodInvoker(RefreshImage));
            }
        }
        catch (InvalidOperationException)
        {
            // The handle went away (or the panel was disposed) while closing; nothing is left to show.
        }
    }

    private void RefreshImage()
    {
        if (IsDisposed)
        {
            return;
        }

        lock (_sync)
        {
            if (_matcher is not null)
            {
                ApplyMatch(_matcher.Poll());
            }

            if (_clearRequested)
            {
                var old = _picture.Image;
                _picture.Image = null;
                old?.Dispose();
                _clearRequested = false;
            }

            if (_pending is not null)
            {
                var old = _picture.Image;
                _picture.Image = _pending;
                _pending = null;
                old?.Dispose();
            }

            var statusText = _sourceStatus.Length == 0 ? _message : _message + " \u00b7 " + _sourceStatus;
            statusText = statusText.Replace("Waiting for a scan result", "Waiting for a scan");
            _status.Text = statusText;
            var hasImage = _picture.Image is not null;
            _picture.Visible = hasImage;
            _status.Visible = hasImage;
            _emptyState.Visible = !hasImage;
            if (!hasImage)
            {
                _emptyState.Text = statusText;
            }
        }
    }

    private void SetMessage(string text)
    {
        lock (_sync)
        {
            if (!_closed)
            {
                if (text != _sourceStatus)
                {
                    _logger.LogWarning("Image preview: {Reason}", text);
                }
                _sourceStatus = text;
            }
        }
    }

    public int ReserveTestNumber() => Interlocked.Increment(ref _sequence);

    public async Task<bool> WriteTestImageAsync(int? requestedNumber = null)
    {
        if (Interlocked.Exchange(ref _writing, 1) != 0)
        {
            return false;
        }

        try
        {
            var number = requestedNumber ?? ReserveTestNumber();
            return await Task.Run(() => WriteTestImage(number));
        }
        catch
        {
            SetMessage("Test image could not be written.");
            return false;
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
        }
    }

    private bool WriteTestImage(int number)
    {
        lock (_sync)
        {
            if (_closed)
            {
                return false;
            }
        }

        if (FolderImageSource.FolderProblem(Folder, AppContext.BaseDirectory, _state) is { } problem)
        {
            SetMessage(problem);
            return false;
        }

        var temporary = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var bitmap = new Bitmap(640, 480);
            using var graphics = Graphics.FromImage(bitmap);
            using var font = new Font("Segoe UI", 72, FontStyle.Bold, GraphicsUnit.Pixel);
            using var frame = new Pen(Color.Cyan, 8);
            graphics.Clear(Color.FromArgb(38, 58, 88));
            graphics.DrawRectangle(frame, 4, 4, 631, 471);
            graphics.DrawString($"TEST IMAGE #{number}\n{DateTime.Now:HH:mm:ss}", font, Brushes.Cyan, 28, 130);
            bitmap.Save(temporary, System.Drawing.Imaging.ImageFormat.Png);
            lock (_sync)
            {
                if (_closed)
                {
                    return false;
                }

                var destination = UsesImageNumbers
                    ? Path.Combine(Folder, $"nova_im_{number}.png")
                    : Path.ChangeExtension(temporary, ".png");
                File.Move(temporary, destination, overwrite: true);
                return true;
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_sync)
            {
                if (!_closed)
                {
                    _closed = true;
                    _job = null;
                    _pending?.Dispose();
                    _pending = null;
                    _matcher?.Dispose();
                    _stop.Cancel();
                }
            }

            _refresh.Stop();
            _refresh.Dispose();
            _picture.Image?.Dispose();
            _picture.Image = null;
            if (_source is not null)
            {
                _ = _source.DisposeAsync();
            }
        }

        base.Dispose(disposing);
    }
}
