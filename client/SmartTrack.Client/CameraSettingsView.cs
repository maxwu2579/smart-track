using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// Settings › Camera: the SICK TCP Camera's address and port (the production window offers no FakeCamera choice; a
/// configuration still on the FakeCamera is shown as simulation mode), what is in use now and what is saved.
/// Presentation only: saving and applying are <see cref="CameraFeed.SaveAndApply"/>, which refuses
/// while production runs, starts or stops. Test connection sends a ping and, when startup approval
/// is present, briefly opens a TCP connection. Nothing here can give the real-device approval.
/// </summary>
public sealed class CameraSettingsView : OperatorView
{

    private Func<bool> _hasPermission = () => false;
    internal void RefreshPermission() => RenderNow();
    internal void BindPermission(Func<bool> hasPermission) { _hasPermission = hasPermission; RenderNow(); }

    private readonly CameraFeed _feed;
    private readonly CameraConnectionTester? _connectionTester;
    private readonly NovaLiveViewPanel _liveView;
    private readonly Label _previewInfo = new() { AutoSize = true };
    private readonly ProductionConsole _console;

    private readonly Label _activeMode = Line("");
    private readonly Label _activeEndpoint = Line("");
    private readonly Label _approval = Line("");
    private readonly Label _status = Line("", bold: true);
    private readonly Label _precedence = Line("");
    private readonly Label _saved = Line("");
    private readonly NoteLabel _simulation = new() { Margin = new Padding(0, 0, 0, 8) };
    private readonly Label _source = Line("SICK TCP (real Camera result stream) — fixed for this installation", bold: true);
    private readonly TextBox _host = Box();
    private readonly TextBox _port = Box();
    private readonly Label _hint = Line(
        "Examples, not defaults: SICK Camera 192.168.3.100 port 8500; local simulated Camera 127.0.0.1 port 23500."
        + " Check the Camera actually installed.");
    private readonly Button _save = Command("Save and apply", 200);
    private readonly Button _discard = Command("Discard changes", 200);
    private readonly Button _test = Command("Test connection", 200);
    private readonly Label _lock = Line("", bold: true);
    private readonly Label _result = Line("", bold: true);
    private bool _rendering;
    private bool _edited;
    private bool _testing;
    private CancellationTokenSource? _testCancellation;

    public CameraSettingsView(CameraFeed feed, ProductionConsole console, IOptions<CameraOptions>? cameraOptions = null,
        IOptions<ClientOptions>? clientOptions = null, Microsoft.Extensions.Logging.ILogger<CameraSettingsView>? logger = null,
        CameraConnectionTester? connectionTester = null)
    {
        _feed = feed;
        _connectionTester = connectionTester;
        _console = console;
        var liveState = clientOptions?.Value.StateDirectory;
        _liveView = new NovaLiveViewPanel(
            () => NovaLiveViewAddress.Resolve(cameraOptions?.Value.LiveView.Url, _feed.Active.Host),
            string.IsNullOrEmpty(liveState) ? ProfileSaveGuard.DefaultDirectory : liveState, logger);


        SuspendLayout();
        BuildLayout();
        var folder = cameraOptions?.Value.ImagePreview.Folder ?? "";
        var state = clientOptions?.Value.StateDirectory;
        // Under DETAILS > Image preview, not across the bottom of the page.
        var previewInfo = _previewInfo;
        previewInfo.Text = "Image preview folder (active configuration; blank = off): " + (folder.Length == 0 ? "Off" : folder);
        if (folder.Length > 0)
            _ = Task.Run(() =>
            {
                var detail = SmartTrack.ClientCore.Scanning.FolderImageSource.FolderProblem(folder, AppContext.BaseDirectory,
                    string.IsNullOrEmpty(state) ? ProfileSaveGuard.DefaultDirectory : state) ?? "Ready";
                OnUi(() => previewInfo.Text += "\n" + detail);
            });
        UseDesignScale();
        ResumeLayout(false);

        _host.TextChanged += (_, _) => Edited();
        _port.TextChanged += (_, _) => Edited();
        _save.Click += (_, _) => SaveAndApply();
        _discard.Click += (_, _) =>
        {
            _edited = false;
            _result.Text = "";
            RenderNow();
        };
        _test.Click += async (_, _) => await TestConnectionAsync();
        _feed.StatusChanged += Feed_StatusChanged;
        _console.Changed += Console_Changed;
        RenderNow();
    }

    protected override void OnClosing()
    {
        _testCancellation?.Cancel();
        _liveView.Dispose();
        _feed.StatusChanged -= Feed_StatusChanged;
        _console.Changed -= Console_Changed;
    }

    private void Feed_StatusChanged(object? sender, CameraFeedStatus status) => OnUi(RenderNow);

    private void Console_Changed(object? sender, EventArgs e) => OnUi(RenderNow);

    private void Edited()
    {
        if (!_rendering)
        {
            _edited = true;
            _result.Text = "";
        }
    }

    protected override void RenderNow()
    {
        _liveView?.RefreshTarget();
        _rendering = true;
        try
        {
            var active = _feed.Active;
            var configuration = _feed.Configuration;
            var keys = configuration.Keys;

            _activeMode.Text = "Source: " + (active.UsesRealCamera ? "SICK TCP (real Camera)" : "simulation (Fake Camera)")
                + (keys.Mode ? "   [set by the startup configuration]" : "");
            _activeEndpoint.Text = active.UsesRealCamera
                ? $"Endpoint: {active.Host}:{active.Port}"
                  + (keys.Host || keys.Port ? "   [set by the startup configuration]" : "")
                : "Endpoint: none (the Fake Camera connects to nothing)";
            _approval.Text = active.RealDeviceConnectionApproved
                ? "Real-device connection approval: GIVEN by the startup configuration of this client"
                  + " (Camera:RealDeviceConnectionApproved)."
                : "Real-device connection approval: NOT GIVEN in this client startup configuration. SICK TCP stays BLOCKED."
                  + " Approval is set only at startup and cannot be given in this window.";
            _approval.ForeColor = active.RealDeviceConnectionApproved ? Theme.Ink : Theme.BadText;

            // One status line. Still on the FakeCamera: said as such, never as a real Camera in use.
            (_simulation.Text, _simulation.Tone) =
                !active.UsesRealCamera
                    ? ("Simulation (Fake Camera) — no camera is connected."
                       + (keys.Mode ? " The mode is set by the startup configuration." : " Save a SICK TCP address below to use the real camera."), Tone.Warn)
                : !active.RealDeviceConnectionApproved
                    ? ($"SICK TCP {active.Host}:{active.Port} — blocked: startup approval is not present.", Tone.Bad)
                : ($"SICK TCP {active.Host}:{active.Port} — connects when production starts.", Tone.Info);

            var status = _feed.Status;
            _status.Text = "Connection: " + status.Text;
            _status.ForeColor = status.State switch
            {
                CameraFeedState.Connected => Theme.GoodText,
                CameraFeedState.Connecting => Theme.WarnText,
                CameraFeedState.Disconnected or CameraFeedState.Error or CameraFeedState.Blocked => Theme.BadText,
                _ => Theme.Ink,
            };
            _precedence.Text = keys.Any
                ? "Values set explicitly by the startup configuration (settings file or environment variable) take"
                  + " precedence over the saved values and are marked above."
                : "All values in use come from the saved settings below, or the defaults when nothing is saved.";

            var saved = configuration.Saved;
            _saved.ForeColor = saved.State == SavedCameraSettingsState.Unreadable ? Theme.BadText : Theme.Ink;
            _saved.Text = saved.State switch
            {
                SavedCameraSettingsState.Loaded when saved.Settings is { } s =>
                    $"Saved: {(s.SelectsRealCamera ? "SICK TCP" : "Fake Camera (simulation)")}, address {(s.Host.Length == 0 ? "(none)" : s.Host)},"
                    + $" port {(s.Port is { } p ? p.ToString(System.Globalization.CultureInfo.InvariantCulture) : "(none)")}."
                    + " Used again when the client restarts.",
                SavedCameraSettingsState.Unreadable => saved.Problem ?? "The saved Camera settings cannot be read.",
                _ => "No local settings saved. See the effective values above.",
            };

            if (!_edited)
            {
                var basis = saved.Settings;
                _host.Text = basis?.Host ?? active.Host;
                _port.Text = basis?.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                             ?? (active.Port > 0 ? active.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
            }

            var editable = _hasPermission() && _feed.CanApply && configuration.CanSave;
            foreach (var control in new Control[] { _host, _port, _save, _discard })
            {
                control.Enabled = editable;
            }
            _test.Enabled = editable && !_testing && _connectionTester is not null;

            _lock.Text = editable
                ? "Applies at once. Saving does not connect; the camera connects when production starts."
                : _testing
                    ? "Camera connection test is running. Settings are temporarily locked."
                    : "Read-only while production is running. Stop production to change it.";
            _lock.ForeColor = editable ? Theme.Ink : Theme.InfoText;
        }
        finally
        {
            _rendering = false;
        }
    }

    private void SaveAndApply()
    {
        if (!_hasPermission()) return;
        // The production window saves SICK TCP only; the FakeCamera stays available to tests and the test entry.
        var result = _feed.SaveAndApply(CameraOptions.SickTcpMode, _host.Text.Trim(), _port.Text.Trim());
        _result.ForeColor = result.Ok ? Theme.GoodText : Theme.BadText;
        _result.Text = result.Problems.Count == 0
            ? result.Message
            : result.Message + Environment.NewLine + string.Join(Environment.NewLine, result.Problems.Select(p => "- " + p));
        if (result.Ok)
        {
            _edited = false;
        }

        RenderNow();
    }

    private async Task TestConnectionAsync()
    {
        if (!_hasPermission() || _connectionTester is null || _testing)
        {
            return;
        }

        var problems = CameraConnectionSettings.Validate(
            CameraOptions.SickTcpMode, _host.Text.Trim(), _port.Text.Trim(), out var settings);
        if (problems.Count > 0 || settings is null)
        {
            _result.ForeColor = Theme.BadText;
            _result.Text = string.Join(Environment.NewLine, problems.Select(problem => "- " + problem));
            return;
        }

        if (!_feed.CanApply)
        {
            _result.ForeColor = Theme.WarnText;
            _result.Text = "Connection test unavailable while production or another Camera operation is active.";
            RenderNow();
            return;
        }

        if (!_feed.TryBeginConnectionTest(out var lease) || lease is null)
        {
            _result.ForeColor = Theme.WarnText;
            _result.Text = "Connection test unavailable while production or another Camera operation is active.";
            RenderNow();
            return;
        }

        using (lease)
        using (var cancellation = new CancellationTokenSource())
        {
            _testing = true;
            _testCancellation = cancellation;
            try
            {
                _result.ForeColor = Theme.InfoText;
                _result.Text = "Testing connection…";
                RenderNow();

                var active = _feed.Active;
                var result = await _connectionTester.TestAsync(
                    settings, active.RealDeviceConnectionApproved, active.ConnectTimeoutSeconds, cancellation.Token);
                if (!IsDisposed)
                {
                    _result.ForeColor = result.TcpPortOpen == true ? Theme.GoodText : Theme.WarnText;
                    _result.Text = $"{result.PingText}; {result.TcpText}. No application data was sent.";
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (!IsDisposed)
                {
                    _result.ForeColor = Theme.WarnText;
                    _result.Text = "Connection test cancelled.";
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    _result.ForeColor = Theme.BadText;
                    _result.Text = $"Connection test failed ({ex.GetType().Name}).";
                }
            }
            finally
            {
                _testCancellation = null;
                _testing = false;
            }
        }

        if (!IsDisposed)
        {
            RenderNow();
        }
    }

    // --- layout ---------------------------------------------------------------

    private void BuildLayout()
    {
        // Camera: what is in use now (with the approval and the simulation notice) and the change form stay in view;
        // where the values come from, what is saved and the image preview state are details, shown on request.
        // Left: one status line, the live connection and the form. Right: everything else under DETAILS (source, approval,
        // saved values, precedence, examples, image preview).
        var left = new PageColumn();
        var camera = left.Add(new Section("Camera result link (SICK TCP)"));
        camera.Add(_simulation);
        camera.Add(_status);
        camera.Add(PageKit.Pair(PageKit.Field("Camera IP address", _host), PageKit.Field("Camera TCP port", _port)));
        _port.MaxLength = 5;
        _host.MaxLength = 64;
        camera.Add(PageKit.Buttons(_test));
        ((DarkButton)_save).Kind = ButtonKind.Primary;
        camera.Add(PageKit.Buttons(_save, _discard));
        camera.Add(PageKit.HideWhenEmpty(_result));
        camera.Add(_lock);
        left.Finish();

        var right = new PageColumn();
        var live = right.Add(new Section("LIVE VIEW (SICK NOVA)"));
        live.Add(_liveView);
        var source = new Section("In use, approval and saved values");
        foreach (var line in new[] { _source, _activeMode, _activeEndpoint, _approval, _saved, _precedence })
        {
            source.Add(line);
        }

        _hint.Font = Theme.Body(9f);
        _hint.ForeColor = Theme.Ink3;
        source.Add(_hint);
        var preview = new Section("Image preview");
        preview.Add(PageKit.Note("Optional local-folder preview. Images are matched to scan results by image number (Img). After the camera image receiver tool is installed, C:\\SmartTrackImages is enabled automatically when Smart Track starts. Only the matched image is displayed; processed image files are deleted."));
        _previewInfo.Font = Theme.Body(9f);
        _previewInfo.ForeColor = Theme.Ink2;
        preview.Add(_previewInfo);
        right.Add(PageKit.Buttons(PageKit.Details(source, preview)));
        right.Add(source);
        right.Add(preview);
        right.Finish();

        Controls.Add(new PageSplit(left, right, even: true));
        Controls.Add(new PageHeader(
            "Camera",
            new Label { AutoSize = true, Text = "Editable while production is stopped." }));
        BackColor = Theme.Bg;
    }

    private static Label Line(string text, bool bold = false) => NewText(text, 600, bold);

    private static TextBox Box() => NewBox();

    private static Button Command(string text, int width) => NewButton(text, width);
}
