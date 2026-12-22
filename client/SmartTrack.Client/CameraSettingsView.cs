using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Machine;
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

    // The USB camera reader on this PC (vision): started with Smart Track when switched on.
    private readonly VisionReaderHost? _reader;
    private readonly MachineAccess? _access;
    private readonly AuditReporter? _audit;
    private readonly string _previewFolder;
    private readonly ILogger<CameraSettingsView>? _logger;
    private readonly CheckBox _readerOn = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10.5f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 2),
        Text = "Start the camera reader with Smart Track", UseMnemonic = false,
    };
    private readonly TextBox _readerCamera = Box();
    private readonly ComboBox _readerSource = NewCombo();
    private readonly TextBox _readerCognex = Box();
    private readonly ComboBox _readerRead = NewCombo();
    private readonly TextBox _readerQrKey = Box();
    private readonly ComboBox _readerCodeType = NewCombo();
    private readonly TextBox _readerDnMask = Box();
    private readonly ComboBox _readerDecoder = NewCombo();
    private readonly TextBox _readerTimeout = Box();
    private readonly ComboBox _readerOcrChars = NewCombo();
    private readonly TextBox _readerOcrCustom = Box();
    private readonly TextBox _readerExpectCodes = Box();
    private readonly ComboBox _readerMinGrade = NewCombo();
    private readonly TextBox _readerCodeFormat = Box();
    private readonly TextBox _readerOcrFormat = Box();
    private readonly TextBox _readerTextFields = Box();
    private readonly ComboBox _readerOnFail = NewCombo();
    private readonly CheckBox _readerDotPrint = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10f), Margin = new Padding(0, 4, 0, 2),
        Text = "Dot printed text (ink jet): join the dots before reading", UseMnemonic = false,
    };
    private readonly CheckBox _readerDnText = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10f), Margin = new Padding(0, 4, 0, 2),
        Text = "No DN in the codes: look in the printed text (+0.2 to 0.4 s)",
        UseMnemonic = false,
    };
    private readonly TextBox _readerLayout = Box();
    private readonly TextBox _readerLatency = Box();
    private readonly Button _readerBrowse = Command("Choose layout file", 200);
    private readonly Button _readerSave = Command("Save and restart reader", 200);
    private readonly Button _readerTools = Command("Edit reading tools...", 200);
    private readonly List<(Control Row, Func<int, bool, bool> Shown)> _readerRows = [];
    private readonly Label _readerStatus = Line("", bold: true);
    private readonly Label _readerResult = Line("");
    private bool _rendering;
    private bool _edited;
    private bool _testing;
    private CancellationTokenSource? _testCancellation;

    public CameraSettingsView(CameraFeed feed, ProductionConsole console, IOptions<CameraOptions>? cameraOptions = null,
        IOptions<ClientOptions>? clientOptions = null, Microsoft.Extensions.Logging.ILogger<CameraSettingsView>? logger = null,
        CameraConnectionTester? connectionTester = null, VisionReaderHost? reader = null, MachineAccess? access = null,
        AuditReporter? audit = null)
    {
        _feed = feed;
        _reader = reader;
        _access = access;
        _audit = audit;
        _previewFolder = cameraOptions?.Value.ImagePreview.Folder ?? "";
        _logger = logger;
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
        if (_reader is not null)
        {
            var saved = _reader.Store.Load();
            _readerOn.Checked = saved.Enabled;
            _readerCamera.Text = saved.Camera.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _readerSource.Items.AddRange(["USB camera (this PC)", "Cognex camera (network)"]);
            _readerSource.SelectedIndex = saved.Source == VisionCameraSource.Cognex ? 1 : 0;
            _readerCognex.Text = saved.CognexAddress;
            _readerCognex.MaxLength = 15;
            _readerRead.Items.AddRange(["Text row (OCR)", "Code (QR, Data Matrix, barcode)", "Text row + codes", "Reading tools (boxes on a picture)"]);
            _readerRead.SelectedIndex = (int)saved.Read;
            _readerQrKey.Text = saved.QrKey;
            _readerQrKey.MaxLength = VisionReaderSettings.MaxQrKeyLength;
            _readerCodeType.Items.AddRange([.. VisionReaderSettings.CodeTypes.Select(t => (object)t.Name)]);
            _readerCodeType.SelectedIndex = Math.Max(0, VisionReaderSettings.CodeTypes.ToList().FindIndex(t => t.Key == saved.CodeType));
            _readerDnMask.Text = saved.DnMask;
            _readerDnMask.MaxLength = VisionReaderSettings.MaxDnMaskLength;
            _readerDnMask.Font = Theme.Mono(10.5f);
            _readerDnText.Checked = saved.DnText;
            _readerDecoder.Items.AddRange([.. VisionReaderSettings.Decoders.Select(d => (object)d.Name)]);
            _readerDecoder.SelectedIndex = Math.Max(0, VisionReaderSettings.Decoders.ToList().FindIndex(d => d.Key == saved.Decoder));
            _readerTimeout.Text = saved.TimeoutMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _readerOcrChars.Items.AddRange([.. VisionReaderSettings.OcrCharSets.Select(c => (object)c.Name)]);
            _readerOcrChars.SelectedIndex = Math.Max(0, VisionReaderSettings.OcrCharSets.ToList().FindIndex(c => c.Key == saved.OcrChars));
            _readerOcrCustom.Text = saved.OcrCustom;
            _readerOcrCustom.MaxLength = VisionReaderSettings.MaxOcrCustomLength;
            _readerDotPrint.Checked = saved.DotPrint;
            _readerExpectCodes.Text = saved.ExpectCodes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _readerMinGrade.Items.AddRange(["Off", "1 or better", "2 or better", "3 or better", "4 only"]);
            _readerMinGrade.SelectedIndex = Math.Clamp(saved.MinGrade, 0, 4);
            _readerCodeFormat.Text = saved.CodeFormat;
            _readerOcrFormat.Text = saved.OcrFormat;
            _readerTextFields.Text = saved.TextFields;
            foreach (var box in new[] { _readerCodeFormat, _readerOcrFormat, _readerTextFields })
            {
                box.Font = Theme.Mono(10.5f);
            }

            _readerCodeFormat.MaxLength = _readerOcrFormat.MaxLength = VisionReaderSettings.MaxDnMaskLength;
            _readerTextFields.MaxLength = 300;
            _readerOnFail.Items.AddRange(["Record only (field Check)", "Reject the bottle"]);
            _readerOnFail.SelectedIndex = saved.RejectOnCheckFail ? 1 : 0;
            _readerOcrChars.SelectedIndexChanged += (_, _) => ShowReaderChoices();
            _readerDnMask.TextChanged += (_, _) => ShowReaderChoices();
            _readerSource.SelectedIndexChanged += (_, _) => ShowReaderChoices();
            _readerRead.SelectedIndexChanged += (_, _) => ShowReaderChoices();
            ShowReaderChoices();
            _readerLayout.Text = saved.LayoutFile;
            _readerLatency.Text = saved.LatencyMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _readerStatus.Text = _reader.Status.Text;
            _reader.StatusChanged += Reader_StatusChanged;
            _readerBrowse.Click += (_, _) => ChooseLayout();
            _readerSave.Click += async (_, _) => await SaveReaderAsync();
            _readerTools.Click += async (_, _) => await EditReadingToolsAsync();
        }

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
        if (_reader is not null)
        {
            _reader.StatusChanged -= Reader_StatusChanged;
        }
    }

    /// <summary>Only the boxes that apply: the camera number for a USB camera, the IP address for a Cognex camera,
    /// the layout file when digits are read, the QR code part when the QR code is the barcode.</summary>
    /// <summary>Only what the chosen camera and Read use is shown (Read: 0 text row, 1 code, 2 text row + codes, 3 reading tools).</summary>
    private void ShowReaderChoices()
    {
        var cognex = _readerSource.SelectedIndex == 1;
        var read = Math.Max(0, _readerRead.SelectedIndex);
        SuspendLayout();
        foreach (var (row, shown) in _readerRows)
        {
            row.Visible = shown(read, cognex);
        }

        _readerDnText.Enabled = _readerDnMask.Text.Trim().Length > 0;
        ResumeLayout(true);
    }

    private void Reader_StatusChanged(object? sender, VisionReaderStatus status) => OnUi(() => _readerStatus.Text = status.Text);

    private void ChooseLayout()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Label layout file (made with the reader's teach command)",
            Filter = "Label layout (*.json)|*.json", CheckFileExists = true,
        };
        if (_readerLayout.Text.Trim() is { Length: > 0 } current && Path.GetDirectoryName(current) is { Length: > 0 } folder && Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _readerLayout.Text = dialog.FileName;
        }
    }

    private async Task SaveReaderAsync()
    {
        if (_reader is null)
        {
            return;
        }

        // Each setting by name; what the chosen Read does not use (hidden on the page) is saved as its default, so a
        // value left from another Read never blocks saving.
        var read = _readerRead.SelectedIndex switch { 1 => VisionReadMode.Qr, 2 => VisionReadMode.Both, 3 => VisionReadMode.Tools, _ => VisionReadMode.Ocr };
        var code = read == VisionReadMode.Qr;
        var dn = read is VisionReadMode.Qr or VisionReadMode.Both;
        var codes = read != VisionReadMode.Ocr;
        var textRow = read is VisionReadMode.Ocr or VisionReadMode.Both;
        var cognex = _readerSource.SelectedIndex == 1;
        var style = System.Globalization.NumberStyles.None;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        static string Number(TextBox box, bool used) => !used || box.Text.Trim().Length == 0 ? "0" : box.Text.Trim();
        if (!int.TryParse(Number(_readerCamera, !cognex), style, culture, out var camera)
            || !int.TryParse(Number(_readerLatency, true), style, culture, out var latency)
            || !int.TryParse(Number(_readerTimeout, codes), style, culture, out var timeout)
            || !int.TryParse(Number(_readerExpectCodes, dn), style, culture, out var expectCodes))
        {
            _readerResult.Text = "Camera number, camera delay, timeout and expected codes are whole numbers.";
            return;
        }

        var ocrChars = textRow ? VisionReaderSettings.OcrCharSets[Math.Max(0, _readerOcrChars.SelectedIndex)].Key : "digits";
        var settings = new VisionReaderSettings(
            Enabled: _readerOn.Checked,
            Camera: camera,
            LayoutFile: _readerLayout.Text.Trim(),
            LatencyMilliseconds: latency,
            Source: _readerSource.SelectedIndex == 1 ? VisionCameraSource.Cognex : VisionCameraSource.Usb,
            CognexAddress: _readerCognex.Text.Trim(),
            Read: read,
            QrKey: code ? _readerQrKey.Text.Trim() : "",
            CodeType: code ? VisionReaderSettings.CodeTypes[Math.Max(0, _readerCodeType.SelectedIndex)].Key : "qr",
            DnMask: dn ? _readerDnMask.Text.Trim() : "",
            DnText: dn && _readerDnMask.Text.Trim().Length > 0 && _readerDnText.Checked,
            Decoder: codes ? VisionReaderSettings.Decoders[Math.Max(0, _readerDecoder.SelectedIndex)].Key : "balanced",
            TimeoutMilliseconds: codes ? timeout : 0,
            ExpectCodes: dn ? expectCodes : 0,
            CodeFormat: code ? _readerCodeFormat.Text.Trim() : "",
            MinGrade: codes ? Math.Max(0, _readerMinGrade.SelectedIndex) : 0,
            RejectOnCheckFail: _readerOnFail.SelectedIndex == 1,
            OcrChars: ocrChars,
            OcrCustom: ocrChars == "custom" ? _readerOcrCustom.Text.Trim() : "",
            DotPrint: textRow && _readerDotPrint.Checked,
            OcrFormat: textRow ? _readerOcrFormat.Text.Trim() : "",
            TextFields: read == VisionReadMode.Tools ? "" : _readerTextFields.Text.Trim());
        if (_reader.Store.Save(settings) is { } problem)
        {
            _readerResult.Text = "Not saved: " + problem;
            return;
        }

        _readerSave.Enabled = false;
        try
        {
            _readerResult.Text = settings.Enabled ? "Saved. Starting the reader..." : "Saved. The reader is stopped.";
            await _reader.ApplyAsync();
            _readerResult.Text = settings.Enabled ? "Saved." : "Saved. The reader is stopped.";
        }
        finally
        {
            _readerSave.Enabled = true;
        }
    }

    /// <summary>
    /// Reading tools: the highest level (SYSADMIN, as on the HMI) may change them. Saved tools restart the reader when it
    /// reads with them; each save is logged and kept in the history.
    /// </summary>
    private async Task EditReadingToolsAsync()
    {
        if (_reader is null)
        {
            return;
        }

        if (_access is not null && !MachineAccessPrompt.RequireSettings(this, _access, "Changing the reading tools", _console, _audit))
        {
            return;
        }

        var store = new ReadingToolsStore(Path.GetDirectoryName(_reader.Store.FilePath)!);
        IReadOnlyList<string> changes = [];
        using (var dialog = new ReadingToolsDialog(store, _reader.Store.Load(), _previewFolder, saved => changes = saved))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }
        }

        if (_console.Factory is { } factory)
        {
            _audit?.ReportSettingsChanged(factory.Id, "camera", ["ReadingTools"]);
        }

        _logger?.LogInformation("Reading tools saved: {Changes}", string.Join(" ", changes));
        var settings = _reader.Store.Load();
        if (settings.Enabled && settings.Read == VisionReadMode.Tools)
        {
            _readerResult.Text = "Reading tools saved. Restarting the reader...";
            await _reader.ApplyAsync();
            _readerResult.Text = "Reading tools saved. The reader uses them now.";
        }
        else
        {
            _readerResult.Text = "Reading tools saved. They are used when Read is Reading tools (Save and restart reader).";
        }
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
        if (_reader is not null)
        {
            var reader = left.Add(new Section("Camera reader (this PC)"));
            T Row<T>(T control, Func<int, bool, bool> shown) where T : Control
            {
                reader.Add(control);
                _readerRows.Add((control, shown));
                return control;
            }

            static bool Always(int read, bool cognex) => true;
            static bool TextRow(int read, bool cognex) => read is 0 or 2;
            static bool Codes(int read, bool cognex) => read is 1 or 2 or 3;

            reader.Add(PageKit.Note("A USB or Cognex camera instead of the SICK camera: the camera takes the pictures, this PC reads "
                                    + "them. Set the Camera IP address above to 127.0.0.1."));
            reader.Add(_readerOn);

            // The camera.
            reader.Add(PageKit.Pair(PageKit.Field("Camera", _readerSource), PageKit.Field("Camera delay (ms)", _readerLatency)));
            Row(PageKit.Field("Cognex IP address", _readerCognex), (_, cognex) => cognex);
            Row(PageKit.Field("USB camera index (0 = the first camera)", _readerCamera), (_, cognex) => !cognex);
            Row(PageKit.Note("A USB camera takes one picture per bottle, so it needs the bottle counter (Settings › Machine link). "
                             + "Camera delay: how long after the bottle signal the picture is taken."), (_, cognex) => !cognex);
            Row(PageKit.Note("A Cognex camera triggers itself (sensor on its trigger input) unless the bottle counter is set; then "
                             + "Smart Track triggers it, after the camera delay."), (_, cognex) => cognex);

            // What is read.
            reader.Add(PageKit.Caption("What is read"));
            reader.Add(PageKit.Field("Read", _readerRead));
            Row(PageKit.Note("Text row: one printed line, at the place taught in the layout file. Code: one code is the barcode; "
                             + "every other code is recorded too. Reading tools: boxes drawn on a picture, each a code or a text."), Always);
            Row(PageKit.Pair(PageKit.Field("Barcode is the", _readerCodeType), PageKit.Field("Code parameter (blank = whole code)", _readerQrKey)),
                (read, _) => read == 1);
            Row(PageKit.Note("Code parameter: for a code holding a web address, a key such as t keeps only what follows t=."),
                (read, _) => read == 1);
            Row(PageKit.Field("Label layout file (made with the reader's teach command)", _readerLayout), TextRow);
            Row(PageKit.Buttons(_readerBrowse), TextRow);
            Row(PageKit.Buttons(_readerTools), (read, _) => read == 3);
            Row(PageKit.Note("Each box is a code or a text, recorded as a field of its name, with its own pattern; one is the "
                             + "barcode. The label must be in the same place in every picture. Changing them needs SYSADMIN."),
                (read, _) => read == 3);

            // Label DN (code reading only).
            Row(PageKit.Caption("Label DN"), (read, _) => read is 1 or 2);
            Row(PageKit.Field("Label DN pattern (blank = no DN)", _readerDnMask), (read, _) => read is 1 or 2);
            Row(_readerDnText, (read, _) => read is 1 or 2);
            Row(PageKit.Note("Only when the DN is printed on the label: its form, e.g. S###########. The DN found is recorded as "
                             + "LabelDN; it changes no result."), (read, _) => read is 1 or 2);

            // How codes are read.
            Row(PageKit.Caption("Codes"), Codes);
            Row(PageKit.Pair(PageKit.Field("Decoder", _readerDecoder), PageKit.Field("Timeout (ms, 0 = none)", _readerTimeout)), Codes);
            Row(PageKit.Note("Balanced suits most labels. Fast: one try. Aggressive: also tries harder on faint or damaged codes "
                             + "(slower when a code is missing). Each code is recorded with a print grade 0-4 (4 best)."), Codes);

            // How text is read.
            Row(PageKit.Caption("Text (OCR)"), (read, _) => read != 3);
            Row(PageKit.Field("Text row characters", _readerOcrChars), TextRow);
            Row(PageKit.Field("Custom characters", _readerOcrCustom), (read, _) => TextRow(read, false) && _readerOcrChars.SelectedIndex == 3);
            Row(_readerDotPrint, TextRow);
            Row(PageKit.Field("Text found anywhere in the picture (NAME=PATTERN; ...)", _readerTextFields), (read, _) => read != 3);
            Row(PageKit.Note("For example Batch=#######: a 7-digit number anywhere is recorded as Batch. Adds 0.2 to 0.4 s a "
                             + "bottle. Blank = none."), (read, _) => read != 3);

            // Checks.
            reader.Add(PageKit.Caption("Checks"));
            Row(PageKit.Field("Expected codes (0 = no check)", _readerExpectCodes), (read, _) => read is 1 or 2);
            Row(PageKit.Field("Minimum code grade", _readerMinGrade), Codes);
            Row(PageKit.Field("Barcode pattern (blank = any)", _readerCodeFormat), (read, _) => read == 1);
            Row(PageKit.Field("Text row pattern (blank = any)", _readerOcrFormat), TextRow);
            reader.Add(PageKit.Field("When a check fails", _readerOnFail));
            reader.Add(PageKit.Note("Patterns: # a digit, @ a letter, * any one character. The field Check says OK, or FAIL and why. "
                                    + "Reject the bottle: a failed check is a no-read (rejected); what was read is kept in Barcode."));
            reader.Add(PageKit.Buttons(_readerSave));
            reader.Add(_readerStatus);
            reader.Add(PageKit.HideWhenEmpty(_readerResult));
        }

        left.Finish();

        var right = new PageColumn();
        var live = right.Add(new Section("LIVE VIEW (SICK NOVA)"));
        live.Add(_liveView);
        var source = new Section("In use");
        foreach (var line in new[] { _source, _activeMode, _activeEndpoint, _approval, _saved, _precedence })
        {
            source.Add(line);
        }

        _hint.Font = Theme.Body(9f);
        _hint.ForeColor = Theme.Ink3;
        source.Add(_hint);
        var preview = new Section("Image preview");
        preview.Add(PageKit.Note("Pictures from the camera's FTP folder, matched by image number (Img)."));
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
            new Label { AutoSize = true, Text = "" }));
        BackColor = Theme.Bg;
    }

    private static Label Line(string text, bool bold = false) => NewText(text, 600, bold);

    private static TextBox Box() => NewBox();

    private static Button Command(string text, int width) => NewButton(text, width);
}
