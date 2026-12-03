using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace SmartTrack.Client.Ui;

/// <summary>
/// The start screen: shown from the first moment of the start until the main window is up. It runs on its own UI
/// thread, so it keeps moving while the main thread reads the settings and builds the main window.
/// </summary>
internal sealed class Splash
{
    private readonly ManualResetEventSlim _created = new();
    private readonly Thread _thread;
    private SplashForm? _form;

    private Splash()
    {
        _thread = new Thread(() =>
        {
            using var form = new SplashForm();
            _form = form;
            form.HandleCreated += (_, _) => _created.Set();
            try
            {
                Application.Run(form);
            }
            finally
            {
                _created.Set();
            }
        })
        {
            IsBackground = true, // Never keeps the process alive.
            Name = "Start screen",
        };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public static Splash Show()
    {
        var splash = new Splash();
        splash._thread.Start();
        splash._created.Wait(TimeSpan.FromSeconds(2));
        return splash;
    }

    /// <summary>The main window is up: the bar completes and the start screen fades out (after its short intro).</summary>
    public void Finish() => Post(form => form.Finish());

    /// <summary>
    /// Gone at once, for example before a start error is shown, so the message is never under the start screen.
    /// Waits until it has closed.
    /// </summary>
    public void Dismiss()
    {
        Post(form => form.Close());
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Post(Action<SplashForm> action)
    {
        var form = _form;
        if (form is null)
        {
            return;
        }

        try
        {
            form.BeginInvoke(() => action(form));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Already closed.
        }
    }
}

internal sealed class SplashForm : Form
{
    private const double FadeInMs = 400;
    private const double IntroMs = 1800;   // The screen never closes earlier, so the start always looks the same.
    private const double CompleteMs = 300; // The bar fills up after the main window is ready.
    private const double FadeOutMs = 350;
    private const double GiveUpMs = 90_000; // Never left on the screen if the main window never comes.

    // Where the empty progress bar is drawn in Assets\splash.jpg (1600 x 900), as parts of the picture.
    private static readonly RectangleF BarInPicture = new(580f / 1600, 740f / 900, 466f / 1600, 18f / 900);
    private static readonly Color BarFrom = Color.FromArgb(0, 178, 230);
    private static readonly Color BarTo = Color.FromArgb(0, 245, 255);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 15 };
    private readonly Bitmap? _picture = Brand.LoadSplash();
    private readonly string _version = Brand.Version;
    private readonly Font _title;
    private readonly Font _small;
    private Bitmap? _scaled; // The picture at the window's size, scaled once.
    private double? _finishAt;
    private float _progress;
    private float _progressAtFinish = -1;

    public SplashForm()
    {
        var k = DeviceDpi / 96f;
        _title = new Font(Theme.HeadFamily, 18f, FontStyle.Bold);
        _small = new Font(Theme.HeadFamily, 8.5f);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        if (_picture is null)
        {
            ClientSize = new Size((int)(560 * k), (int)(340 * k));
        }
        else
        {
            // 960 x 540 at 100 %, never wider than 70 % of the screen.
            var area = Screen.PrimaryScreen?.WorkingArea.Width ?? int.MaxValue;
            var w = (int)Math.Min(960 * k, area * 0.7);
            ClientSize = new Size(w, w * _picture.Height / _picture.Width);
        }

        BackColor = Theme.Bg;
        Opacity = 0;
        Text = "Smart Track V2";
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        _tick.Tick += (_, _) => Step();
    }

    // The main window takes the focus when it opens; the start screen never does.
    protected override bool ShowWithoutActivation => true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var round = 2; // DWMWCP_ROUND: rounded corners on Windows 11; ignored elsewhere.
        _ = DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _tick.Start();
    }

    public void Finish() => _finishAt ??= Math.Max(_clock.Elapsed.TotalMilliseconds, IntroMs);

    private void Step()
    {
        var t = _clock.Elapsed.TotalMilliseconds;
        if (_finishAt is null && t > GiveUpMs)
        {
            Finish();
        }

        double opacity;
        if (_finishAt is { } finish && t >= finish)
        {
            // Complete the bar, then fade out and close.
            if (_progressAtFinish < 0)
            {
                _progressAtFinish = _progress;
            }

            _progress = _progressAtFinish + ((1 - _progressAtFinish) * (float)Ease((t - finish) / CompleteMs));
            var outT = (t - finish - CompleteMs) / FadeOutMs;
            opacity = 1 - Math.Clamp(outT, 0, 1);
            if (outT >= 1)
            {
                _tick.Stop();
                Close();
                return;
            }
        }
        else
        {
            // Moves at once and slows down; never reaches the end before the main window is ready.
            _progress = (float)(0.9 * (1 - Math.Exp(-t / 1300)));
            opacity = Ease(t / FadeInMs);
        }

        Opacity = opacity;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var t = _clock.Elapsed.TotalMilliseconds;
        var k = DeviceDpi / 96f;
        var w = ClientSize.Width;
        var h = ClientSize.Height;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        RectangleF bar;
        if (_picture is not null)
        {
            if (_scaled is null || _scaled.Size != ClientSize)
            {
                _scaled?.Dispose();
                _scaled = new Bitmap(w, h);
                using var sg = Graphics.FromImage(_scaled);
                Brand.DrawFitted(sg, _picture, new RectangleF(0, 0, w, h));
            }

            g.DrawImageUnscaled(_scaled, 0, 0);
            bar = new RectangleF(BarInPicture.X * w, BarInPicture.Y * h, BarInPicture.Width * w, BarInPicture.Height * h);
            if (_version.Length > 0)
            {
                using var brush = new SolidBrush(Color.FromArgb(150, Theme.Ink2));
                g.DrawString("v" + _version, _small, brush, 14 * k, h - (26 * k));
            }
        }
        else
        {
            // No picture built in: the name, the version and a plain bar.
            using (var back = new LinearGradientBrush(ClientRectangle, Theme.Panel, Theme.Bg, LinearGradientMode.Vertical))
            {
                g.FillRectangle(back, ClientRectangle);
            }

            var titleY = (h / 2f) - (40 * k);
            DrawCentered(g, Brand.Product, _title, Theme.Ink, titleY, 34 * k);
            DrawCentered(g, _version, _small, Theme.Ink3, titleY + (36 * k), 20 * k);
            bar = new RectangleF(48 * k, h - (30 * k), w - (96 * k), 4 * k);
            using var track = new SolidBrush(Theme.Line);
            g.FillRectangle(track, bar);
        }

        DrawBar(g, bar, t);
    }

    /// <summary>The cyan fill with a soft glow and a light that runs along it.</summary>
    private void DrawBar(Graphics g, RectangleF bar, double t)
    {
        var width = bar.Width * _progress;
        if (width < bar.Height)
        {
            return;
        }

        g.SmoothingMode = SmoothingMode.AntiAlias;
        var fill = new RectangleF(bar.X, bar.Y, width, bar.Height);
        for (var i = 2; i >= 1; i--)
        {
            using var glowPath = Pill(RectangleF.Inflate(fill, i * bar.Height * 0.18f, i * bar.Height * 0.18f));
            using var glow = new SolidBrush(Color.FromArgb(28, BarTo));
            g.FillPath(glow, glowPath);
        }

        using var path = Pill(fill);
        using (var brush = new LinearGradientBrush(new RectangleF(bar.X - 1, bar.Y, bar.Width + 2, bar.Height), BarFrom, BarTo, LinearGradientMode.Horizontal))
        {
            g.FillPath(brush, path);
        }

        // A white light passing along the fill every 1.6 s.
        var band = bar.Height * 4;
        var x = fill.X - band + (float)((t % 1600) / 1600 * (fill.Width + (2 * band)));
        var state = g.Save();
        g.SetClip(path);
        using (var light = new LinearGradientBrush(new RectangleF(x, fill.Y, band, fill.Height),
            Color.FromArgb(0, Color.White), Color.FromArgb(0, Color.White), LinearGradientMode.Horizontal))
        {
            light.InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0, Color.White), Color.FromArgb(110, Color.White), Color.FromArgb(0, Color.White)],
                Positions = [0f, 0.5f, 1f],
            };
            g.FillRectangle(light, x, fill.Y, band, fill.Height);
        }

        g.Restore(state);
    }

    private static GraphicsPath Pill(RectangleF r)
    {
        var d = Math.Min(r.Height, r.Width);
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 90, 180);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
        path.CloseFigure();
        return path;
    }

    private void DrawCentered(Graphics g, string text, Font font, Color color, float y, float height)
    {
        using var brush = new SolidBrush(color);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(text, font, brush, new RectangleF(0, y, ClientSize.Width, height), format);
    }

    private static double Ease(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return 1 - Math.Pow(1 - x, 3);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Dispose();
            _picture?.Dispose();
            _scaled?.Dispose();
            _title.Dispose();
            _small.Dispose();
        }

        base.Dispose(disposing);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
