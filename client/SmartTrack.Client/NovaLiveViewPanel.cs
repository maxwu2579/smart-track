using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.Client.Ui;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SmartTrack.Client;

internal sealed class NovaLiveViewPanel : UserControl
{
    private readonly Func<Uri?> _address;
    private readonly string _userData;
    private readonly ILogger _logger;
    private readonly Label _url = new() { Dock = DockStyle.Top, ForeColor = Theme.Ink3, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _warning = new()
    {
        Dock = DockStyle.Top, ForeColor = Theme.Ink3, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false,
        Text = "Changes here affect the camera directly. Preview is not linked to scan results.",
    };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Text = "Not loaded", ForeColor = Theme.Ink, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Panel _frame = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    private readonly DarkButton _show = new("Show preview", ButtonKind.Primary, 9.5f) { AutoSize = true, Margin = new Padding(0, 0, 8, 6) };
    private readonly DarkButton _hide = new("Hide preview", ButtonKind.Neutral, 9.5f) { AutoSize = true, Margin = new Padding(0, 0, 8, 6) };
    private WebView2? _browser;
    private int _generation;
    private bool _disposed;
    private Uri? _shownOrigin;
    public void RefreshTarget()
    {
        if (_disposed) return;
        if (_browser is not null && _shownOrigin != _address()) HideView();
        RefreshAddress();
    }
    public NovaLiveViewPanel(Func<Uri?> address, string stateDirectory, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _address = address;
        _userData = Path.Combine(stateDirectory, "webview2");
        Height = 540;
        Anchor = AnchorStyles.Left | AnchorStyles.Right;
        BackColor = Theme.Panel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        buttons.Controls.Add(_show); buttons.Controls.Add(_hide);
        Controls.Add(_frame); Controls.Add(_status); Controls.Add(_warning); Controls.Add(buttons); Controls.Add(_url);
        ApplyMetrics();
        Resize += (_, _) => ApplyMetrics();
        _show.Click += async (_, _) => await ShowViewAsync();
        _hide.Click += (_, _) => HideView();
        RefreshAddress();
    }
    private void RefreshAddress()
    {
        var address = _address();
        _url.Text = address?.AbsoluteUri ?? "No valid Camera Host or HTTP/HTTPS live view URL is configured.";
        _show.Enabled = address is not null && _browser is null;
        if (address is null) _status.Text = "Live view requires a valid Camera Host or HTTP/HTTPS URL.";
    }
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (_address is null) return;
        if (!Visible) HideView(); else RefreshAddress();
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyMetrics();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyMetrics();
    }

    private void ApplyMetrics()
    {
        Height = PageKit.Px(this, 540);
        var line = Math.Max(PageKit.Px(this, 28), TextRenderer.MeasureText("Ag", Font).Height + PageKit.Px(this, 10));
        _url.Height = line;
        _warning.Height = Math.Max(line, TextRenderer.MeasureText(_warning.Text, _warning.Font,
            new Size(Math.Max(80, ClientSize.Width), int.MaxValue), TextFormatFlags.WordBreak).Height + 4);
        _status.Height = line;
    }
    private async Task ShowViewAsync()
    {
        if (_disposed || _browser is not null || !Visible) return;
        var origin = _address();
        if (origin is null) { RefreshAddress(); return; }
        var generation = ++_generation;
        _shownOrigin = origin;
        var browser = new WebView2 { Dock = DockStyle.Fill,
            CreationProperties = new CoreWebView2CreationProperties { IsInPrivateModeEnabled = true } };
        _browser = browser; _frame.Controls.Add(browser); _show.Enabled = false;
        _status.Text = $"Loading {origin.AbsoluteUri}";
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, _userData,
                new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-component-update"));
            if (_disposed || generation != _generation) return;
            await browser.EnsureCoreWebView2Async(environment);
            if (_disposed || generation != _generation) return;
            var core = browser.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += (_, args) =>
            {
                if (!NovaLiveViewAddress.Allows(origin, args.Uri))
                {
                    args.Cancel = true;
                    Report("Navigation outside the Camera host and port is blocked.");
                }
            };
            core.FrameNavigationStarting += (_, args) =>
            {
                if (!NovaLiveViewAddress.Allows(origin, args.Uri))
                {
                    args.Cancel = true;
                    Report("External frame blocked.");
                }
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                Report("New windows are disabled in the live view");
            };
            core.DownloadStarting += (_, args) =>
            {
                args.Cancel = true;
                Report("Downloads are disabled in the live view");
            };
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                if (!NovaLiveViewAddress.Allows(origin, args.Request.Uri))
                {
                    args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
                    Report("External resource blocked.");
                }
            };
            core.NavigationCompleted += (_, args) =>
            {
                if (generation == _generation && !_disposed && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    if (args.IsSuccess)
                    {
                        _status.Text = $"Showing {origin.AbsoluteUri}";
                    }
                    else
                    {
                        Report($"Live view unavailable: {args.WebErrorStatus}");
                    }
                }
            };
            core.Navigate(origin.AbsoluteUri);
        }
        catch
        {
            if (!_disposed && generation == _generation)
            {
                HideView();
                Report("WebView2 Runtime is not available on this PC");
            }
        }
    }
    private void Report(string reason)
    {
        if (_status.Text != reason)
        {
            _logger.LogWarning("Nova live view: {Reason}", reason);
        }
        _status.Text = reason;
    }
    private void HideView()
    {
        ++_generation;
        var browser = _browser; _browser = null;
        if (browser is not null) { _frame.Controls.Remove(browser); browser.Dispose(); }
        if (!_disposed) { _status.Text = "Not loaded"; RefreshAddress(); }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed) { _disposed = true; HideView(); }
        base.Dispose(disposing);
    }
}
