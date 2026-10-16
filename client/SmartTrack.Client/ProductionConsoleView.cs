using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// The operator's Production Console in Fake mode: active context, the manual
/// Batch lock, Start and Stop, synthetic scans, live results, session counters
/// and Reject warnings.
///
/// Presentation only. What may be selected, locked, started or scanned is asked
/// of <see cref="ProductionConsole"/>; a scan goes through its one scan flow.
/// Nothing here decides a result, compares a measurement or starts a dispatch.
/// </summary>
public sealed class ProductionConsoleView : OperatorView
{
    private const int MaxResultRows = 200;

    private static readonly Color PassColor = Color.FromArgb(198, 239, 206);
    private static readonly Color RedColor = Color.FromArgb(255, 199, 206);
    private static readonly Color NoReadColor = Color.FromArgb(255, 204, 128);
    private static readonly Color FaultColor = Color.FromArgb(217, 217, 217);
    private static readonly Color UnconfirmedColor = Color.FromArgb(255, 242, 170);

    private readonly FakeScanApiClient _api;
    private readonly ProductionConsole _console;
    private readonly FakeCamera _camera;
    private readonly FakePlc _plc;
    private readonly RejectWarningsList _warnings;
    private readonly BackendLink _link;
    private readonly CameraFeed _feed;
    private readonly bool _enabled;
    private bool _rendering;

    // Rows of real-Camera scans still being processed, by event ID. UI thread only.
    private readonly Dictionary<Guid, ListViewItem> _cameraRows = [];
    private readonly Label _cameraLabel = NewText("Camera: FakeCamera (synthetic input).", bold: true);

    // Phase 2: the Reject device, from the validated configuration (fixed while the client runs).
    private readonly PlcStatusView _plcStatus;
    private readonly Label _plcModeLabel = NewText("", bold: true);
    private readonly Label _plcSignalLabel = NewText("");
    private GroupBox? _fakePlcGroup;

    private readonly Label _factoryLabel = NewText("Factory: none selected");
    private readonly ComboBox _productBox = NewCombo();
    private readonly ComboBox _batchBox = NewCombo();
    private readonly Label _limitsLabel = NewText("Limits: select a Product.");
    private readonly Button _refreshLimitsButton = NewButton("Refresh limits", 110);
    private readonly Label _lockLabel = NewText("Batch selection: UNLOCKED", bold: true);
    private readonly Button _lockButton = NewButton("Lock Batch", 110);
    private readonly Button _unlockButton = NewButton("Unlock Batch", 110);
    private readonly Label _sessionLabel = NewText("Production: NOT STARTED", bold: true);
    private readonly Button _startButton = NewButton("Start Production", 130);
    private readonly Button _stopButton = NewButton("Stop Production", 130);
    private readonly Label _blockerLabel = NewText("");
    private readonly Label _contextFeedback = NewText("");

    private readonly TextBox _barcodeBox = NewBox("SYN-0001");
    private readonly TextBox _scoreBox = NewBox("90");
    private readonly TextBox _countBox = NewBox("12");
    private readonly Button _scanButton = NewButton("Emit Scan", 110);
    // Phase 1.1G-M1: a synthetic Camera line, parsed as a real one would be.
    private readonly TextBox _lineBox = NewBox("OCR=SYN-LINE-0001;Score=90;Count=12;SAP=00114503;Model=100 Plus");
    private readonly Button _lineButton = NewButton("Emit Camera line", 130);
    private readonly Button _disconnectButton = NewButton("Input Fault: disconnect", 160);
    private readonly Button _malformedButton = NewButton("Input Fault: malformed", 160);
    private readonly Label _feedbackLabel = NewText("Emit Scan is available while production is running.");
    private readonly ComboBox _plcBox = NewCombo();
    private readonly NumericUpDown _plcDelayBox = new() { Minimum = 0, Maximum = 10000, Increment = 250 };

    private readonly Label _historyLabel = NewText("History: UNKNOWN", 900, bold: true);
    private readonly Label _historyNoticeLabel = NewText("", 900);
    private readonly Label _faultLabel = NewText("Last communication/input fault: none", 900);
    private readonly Label _limitsNoticeLabel = NewText("", 900, bold: true);
    private readonly Label _countersLabel = NewText("Session: not started.", 1200, bold: true);
    private readonly ListView _resultsList;
    private readonly Label _warningsLabel = NewText("Warnings not loaded.", 1200, bold: true);
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly Button _refreshButton = NewButton("Refresh", 90);
    private readonly Button _loadMoreButton = NewButton("Load More", 90);
    private readonly ListView _warningsList;

    public ProductionConsoleView(
        FakeScanApiClient api,
        ProductionConsole console,
        FakeCamera camera,
        FakePlc plc,
        RejectWarningsList warnings,
        BackendLink link,
        IOptions<ClientOptions> options,
        CameraFeed feed,
        IOptions<PlcOptions> plcOptions,
        IMxComponentSessionFactory mxComponent)
    {
        _api = api;
        _console = console;
        _camera = camera;
        _plc = plc;
        _warnings = warnings;
        _link = link;
        _feed = feed;
        _plcStatus = PlcStatusView.Describe(plcOptions.Value, mxComponent);
        _enabled = options.Value.FakeScanEnabled;
        _resultsList = NewList(
            ("Captured (UTC)", 100), ("Barcode", 130), ("Score", 55), ("Count", 50), ("Status", 100),
            ("RED reasons", 150), ("Reject Request / dispatch", 330), ("Product / Batch", 170), ("Detail", 420),
            ("Camera / fixed fields / traceability", 560));
        _warningsList = NewList(
            ("Created (UTC)", 150), ("Barcode", 130), ("RED reasons", 170), ("State", 115), ("Warning", 140),
            ("Source event ID", 260));

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _plcBox.Items.AddRange(["Success", "Failure", "Timeout (outcome unknown)"]);
        _plcBox.SelectedIndex = 0;
        _plcBox.SelectedIndexChanged += (_, _) => _plc.Behaviour = (FakePlcBehaviour)_plcBox.SelectedIndex;
        _plcDelayBox.ValueChanged += (_, _) => _plc.Delay = TimeSpan.FromMilliseconds((double)_plcDelayBox.Value);
        _productBox.SelectedIndexChanged += async (_, _) => await ProductChosenAsync();
        _batchBox.SelectedIndexChanged += (_, _) => BatchChosen();
        _refreshLimitsButton.Click += async (_, _) => await RefreshLimitsAsync();
        _lockButton.Click += (_, _) => Say(_console.LockBatch());
        _unlockButton.Click += (_, _) => Unlock();
        _startButton.Click += async (_, _) => await StartProductionAsync();
        _stopButton.Click += async (_, _) => await StopProductionAsync();
        _scanButton.Click += async (_, _) => await EmitScanAsync();
        _lineButton.Click += async (_, _) => await EmitCameraLineAsync();
        _disconnectButton.Click += (_, _) => EmitFault(InputFaultKind.Disconnected);
        _malformedButton.Click += (_, _) => EmitFault(InputFaultKind.MalformedMessage);
        _refreshButton.Click += async (_, _) => await RefreshStatusAsync();
        _loadMoreButton.Click += async (_, _) => await ReadWarningsAsync(_warnings.LoadMoreAsync);
        _console.Changed += Console_Changed;
        _link.Changed += Link_Changed;
        // One subscription each, for the life of this view (removed in OnClosing).
        _feed.StatusChanged += Feed_StatusChanged;
        _feed.ScanEmitted += Feed_ScanEmitted;
        _feed.ScanProcessed += Feed_ScanProcessed;
        _feed.FaultReceived += Feed_FaultReceived;
        ShowCameraStatus(_feed.Status);
        ShowPlcStatus();
        Render();
    }

    private void ShowPlcStatus()
    {
        _plcModeLabel.Text = _plcStatus.ModeText;
        _plcModeLabel.ForeColor = _plcStatus.RealPlc && !_plcStatus.RealPlcAvailable ? Color.DarkRed : SystemColors.ControlText;
        _plcSignalLabel.Text = _plcStatus.SignalText;
        if (_fakePlcGroup is not null)
        {
            // The FakePLC outcome and delay apply to the FakePLC only: not shown when MX Component is selected.
            _fakePlcGroup.Visible = _plcStatus.FakeControlsVisible;
        }
    }

    /// <summary>Reads the History setting and the warnings. Reading only: nothing is dispatched.</summary>
    public async Task StartAsync()
    {
        if (_enabled)
        {
            await RefreshStatusAsync();
        }
    }

    protected override void OnClosing()
    {
        _console.Changed -= Console_Changed;
        _link.Changed -= Link_Changed;
        _feed.StatusChanged -= Feed_StatusChanged;
        _feed.ScanEmitted -= Feed_ScanEmitted;
        _feed.ScanProcessed -= Feed_ScanProcessed;
        _feed.FaultReceived -= Feed_FaultReceived;
        // The connection itself is closed by the host disposing the CameraFeed at exit.
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (_split.Height > _split.Panel1MinSize + _split.Panel2MinSize + _split.SplitterWidth)
        {
            _split.SplitterDistance = Math.Max(_split.Panel1MinSize, (int)(_split.Height * 0.58));
        }
    }

    private void Console_Changed(object? sender, EventArgs e) => OnUi(Render);

    protected override void RenderNow() => Render();

    private void Link_Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        if (_link.LastFault is { } fault)
        {
            _faultLabel.Text = $"Last communication/input fault: {fault.At.UtcDateTime:HH:mm:ss}Z {fault.Message}";
        }
    });

    // --- active context -------------------------------------------------------

    private void Render()
    {
        _rendering = true;
        try
        {
            var factory = _console.Factory;
            _factoryLabel.Text = factory is null
                ? "Factory: none selected (choose it above)"
                : $"Factory: {factory.Code} - {factory.Name}";
            Fill(_productBox, _console.Products.Select(p => new Choice(p.Id, $"{p.Code} - {p.Name}")), _console.Product?.Id);
            Fill(_batchBox, _console.Batches.Select(b => new Choice(b.Id, b.Code)), _console.Batch?.Id);
            _productBox.Enabled = _enabled && _console.CanChangeProduct && factory is not null;
            _batchBox.Enabled = _enabled && _console.CanChangeBatch && factory is not null;

            var profile = _console.Profile;
            _limitsLabel.Text = _console.ProfileState switch
            {
                ProfileState.None => "Limits: select a Product.",
                ProfileState.Loading => "Limits: reading from the backend...",
                ProfileState.Loaded when profile is not null =>
                    $"Limits (backend, profile version {profile.VersionNumber}): Minimum Camera Score"
                    + $" {profile.MinCameraScore.ToString(CultureInfo.InvariantCulture)}, Expected Camera Count"
                    + $" {profile.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)}",
                ProfileState.NotConfigured => "Limits: NONE - this Product has no Barcode Profile. Production cannot start.",
                _ => $"Limits: NOT CONFIRMED. {_console.ProfileMessage}",
            };
            _limitsLabel.ForeColor = _console.ProfileState is ProfileState.NotConfigured or ProfileState.Unknown
                ? Color.DarkRed
                : SystemColors.ControlText;

            _refreshLimitsButton.Enabled = _enabled && _console.Product is not null;

            var locked = _console.IsBatchLocked;
            _lockLabel.Text = locked
                ? $"Batch selection: LOCKED ({_console.Batch?.Code}) - in this window only"
                : "Batch selection: UNLOCKED";
            _lockLabel.ForeColor = locked ? Color.DarkBlue : SystemColors.ControlText;
            _lockButton.Enabled = _enabled && _console.CanLockBatch;
            _unlockButton.Enabled = _enabled && _console.CanUnlockBatch;

            var running = _console.IsRunning;
            _sessionLabel.Text = running
                ? $"Production: RUNNING (session {_console.Session})"
                : _console.IsStarting ? "Production: STARTING..." : "Production: NOT STARTED";
            _sessionLabel.ForeColor = running ? Color.DarkGreen : SystemColors.ControlText;
            var blocker = _console.StartBlocker;
            _startButton.Enabled = _enabled && blocker is null;
            _stopButton.Enabled = _enabled && running;
            // With the real Camera configured, synthetic input is off: no fabricated scan mixes into real production.
            var fakeInput = _enabled && !_feed.UsesRealCamera;
            _scanButton.Enabled = fakeInput && _console.CanEmit;
            _lineButton.Enabled = fakeInput && _console.CanEmit;
            _disconnectButton.Enabled = fakeInput;
            _malformedButton.Enabled = fakeInput;
            if (_feed.UsesRealCamera)
            {
                _feedbackLabel.Text = "FakeCamera is off: the real Camera is configured (Camera:Mode=SickTcp).";
            }
            else if (!running && !_console.IsStarting)
            {
                _feedbackLabel.Text = "Emit Scan is available while production is running.";
            }

            var counters = _console.Counters;
            _countersLabel.Text = _console.Session == 0
                ? "Session: not started."
                : $"Session {_console.Session} ({(running ? "RUNNING" : "stopped")}): PASS {counters.Pass} | RED {counters.Red}"
                  + $" | NO_READ {counters.NoRead} | FAULT {counters.Fault} | UNCONFIRMED {counters.Unconfirmed}";
            _limitsNoticeLabel.Text = _console.LimitsNotice ?? "";
            _limitsNoticeLabel.ForeColor = Color.DarkRed;
            _blockerLabel.Text = running ? "Stop Production ends scanning in this window only. No equipment is stopped."
                : _console.IsStarting ? "Verifying the context with the backend..."
                : blocker is null ? "Ready: Start Production is available."
                : $"Start is unavailable: {blocker}";
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>Shows the outcome of an operator action until the next one.</summary>
    private void Say(ConsoleResult result)
    {
        _contextFeedback.ForeColor = result.Ok ? SystemColors.ControlText : Color.DarkRed;
        _contextFeedback.Text = result.Message;
        Render();
    }

    private async Task ProductChosenAsync()
    {
        if (_rendering)
        {
            return;
        }

        var id = (_productBox.SelectedItem as Choice)?.Id;
        await GuardedAsync(async token =>
        {
            var result = await _console.SelectProductAsync(id, token);
            if (!IsDisposed)
            {
                Say(result.Ok ? ConsoleResult.Done("Product selected.") : result);
                Render();
            }
        });
    }

    private async Task RefreshLimitsAsync()
    {
        // Asks the backend again; the way out of "limits could not be read".
        _refreshLimitsButton.Enabled = false;
        await GuardedAsync(async token =>
        {
            var result = await _console.RefreshProfileAsync(token);
            if (!IsDisposed)
            {
                Say(result.Ok ? ConsoleResult.Done("Limits read from the backend.") : result);
            }
        });
    }

    private void BatchChosen()
    {
        if (_rendering)
        {
            return;
        }

        var result = _console.SelectBatch((_batchBox.SelectedItem as Choice)?.Id);
        Say(result.Ok ? ConsoleResult.Done("Batch selected. Lock Batch before starting.") : result);
        Render();
    }

    private void Unlock()
    {
        if (!_console.CanUnlockBatch)
        {
            Say(_console.UnlockBatch(confirmed: false));
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"Unlock the Batch selection ({_console.Batch?.Code})?{Environment.NewLine}{Environment.NewLine}"
            + "After unlocking, another Batch can be selected. Scans already made stay under their Batch.",
            "Unlock Batch", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        Say(_console.UnlockBatch(confirmed: answer == DialogResult.Yes));
    }

    private async Task StartProductionAsync()
    {
        // Disabled at once: a second click cannot begin a second start.
        _startButton.Enabled = false;
        await GuardedAsync(async token =>
        {
            var result = await _console.StartAsync(token);
            if (!IsDisposed)
            {
                Say(result);
                Render();
            }

            // The real Camera connects only for a running session (no effect in Fake mode).
            if (result.Ok && _console.IsRunning)
            {
                await _feed.StartAsync();
            }
        });
    }

    private async Task StopProductionAsync()
    {
        // Production stops first, so a frame still in transit is not submitted; then the connection closes.
        var result = _console.Stop();
        Say(result);
        if (result.Ok)
        {
            _stopButton.Enabled = false;
            await GuardedAsync(_ => _feed.StopAsync());
        }
    }

    // --- real Camera (Phase 2) -------------------------------------------------
    // Raised on a background thread, in order; shown on the UI thread, in the same order.

    private void Feed_StatusChanged(object? sender, CameraFeedStatus status) => OnUi(() => ShowCameraStatus(status));

    private void Feed_ScanEmitted(object? sender, ConsoleScan scan) => OnUi(() =>
    {
        var item = AddResult(ScanRow.Submitting(scan.Observation), $"{scan.Product.Code} / {scan.Batch.Code}");
        _cameraRows[scan.Observation.SourceEventId] = item;
    });

    private void Feed_ScanProcessed(object? sender, ConsoleScanResult result) => OnUi(() =>
    {
        var id = result.Scan.Observation.SourceEventId;
        var item = _cameraRows.Remove(id, out var row)
            ? row
            : AddResult(ScanRow.Submitting(result.Scan.Observation), "");
        ShowProcessed(item, result);
        // The warnings change only with a RED or an unclear result; not re-read after every scan.
        if (result.Outcome.Status is ScanStatus.Red or ScanStatus.Unconfirmed)
        {
            _ = RefreshStatusAsync();
        }
    });

    private void Feed_FaultReceived(object? sender, InputFault fault) => OnUi(() =>
    {
        AddResult(ScanRow.From(fault), "");
        _faultLabel.Text = $"Last communication/input fault: {fault.OccurredAt.UtcDateTime:HH:mm:ss}Z {fault.Message}";
    });

    private void ShowCameraStatus(CameraFeedStatus status)
    {
        _cameraLabel.Text = status.Text;
        _cameraLabel.ForeColor = status.State switch
        {
            CameraFeedState.Connected => Color.DarkGreen,
            CameraFeedState.Connecting => Color.DarkGoldenrod,
            CameraFeedState.Disconnected or CameraFeedState.Error => Color.DarkRed,
            _ => SystemColors.ControlText,
        };
    }

    // --- FakeCamera -----------------------------------------------------------

    private async Task EmitScanAsync()
    {
        // What is typed here stands in for what a camera would measure. It is
        // only checked for being a number; whether it is good is the backend's decision.
        if (!decimal.TryParse(_scoreBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var score))
        {
            _feedbackLabel.Text = "Not emitted: Camera Score must be a number (for example 90 or 49.5).";
            return;
        }

        if (!int.TryParse(_countBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var count))
        {
            _feedbackLabel.Text = "Not emitted: Camera Count must be a whole number.";
            return;
        }

        // The Product and the Batch are those of the Console at this moment, or there is no scan.
        var scan = _console.Emit(_barcodeBox.Text, score, count);
        if (scan is null)
        {
            _feedbackLabel.Text = "Not emitted: production is not started.";
            return;
        }

        await ProcessScanAsync(scan);
    }

    private async Task EmitCameraLineAsync()
    {
        // The line is parsed in ClientCore; it is not kept anywhere (owner decision D13).
        var emission = _console.EmitFrame(_lineBox.Text);
        if (emission is null)
        {
            _feedbackLabel.Text = "Not emitted: production is not started.";
            return;
        }

        if (emission.Fault is { } fault)
        {
            // The core (OCR, Score, Count) could not be read: an input fault, never submitted.
            AddResult(ScanRow.From(fault), "");
            _faultLabel.Text = $"Last communication/input fault: {fault.Message}";
            _feedbackLabel.Text = "Camera line refused as an input fault. Nothing was submitted.";
            return;
        }

        await ProcessScanAsync(emission.Scan!);
    }

    private async Task ProcessScanAsync(ConsoleScan scan)
    {
        var context = $"{scan.Product.Code} / {scan.Batch.Code}";
        var item = AddResult(ScanRow.Submitting(scan.Observation), context);
        var issues = scan.Observation.CameraFieldIssues.Count;
        _feedbackLabel.Text = issues == 0
            ? "Scan emitted; waiting for the backend."
            : $"Scan emitted with {issues} Camera field issue(s) (INCOMPLETE TRACEABILITY); waiting for the backend.";

        await GuardedAsync(async token =>
        {
            var result = await _console.ProcessAsync(scan, token);
            if (IsDisposed)
            {
                return;
            }

            ShowProcessed(item, result);
        });
        await RefreshStatusAsync();
    }

    /// <summary>The outcome of a scan in its row; the same for FakeCamera and real Camera scans.</summary>
    private void ShowProcessed(ListViewItem item, ConsoleScanResult result)
    {
        var scan = result.Scan;
        var context = $"{scan.Product.Code} / {scan.Batch.Code}";
        var issues = scan.Observation.CameraFieldIssues.Count;
        var row = ScanRow.From(result.Outcome);
        var notes = new List<string> { row.Detail };
        if (result.FromEarlierSession)
        {
            notes.Insert(0, $"FROM EARLIER SESSION {scan.Session}: submitted before Stop; not counted in the current session.");
        }

        if (result.LimitsNotice is not null)
        {
            notes.Add(result.LimitsNotice);
        }

        row = row with { Detail = string.Join(" ", notes.Where(note => note.Length > 0)) };
        Show(item, row, result.FromEarlierSession ? $"{context} (session {scan.Session})" : context);
        if (_console.IsRunning)
        {
            // The traceability warning stays visible here too: the results column may be scrolled away.
            var warning = (issues > 0 ? $" INCOMPLETE TRACEABILITY: {issues} Camera field issue(s)." : "")
                + (row.Traceability.Contains(ScanRow.NotRecordedWhileHistoryOff, StringComparison.Ordinal)
                    ? " Extra Camera fields NOT durably recorded (History OFF)."
                    : "");
            _feedbackLabel.Text = $"Last scan: {row.StatusText}.{warning}";
        }

        if (row.Status is ScanRowStatus.Fault or ScanRowStatus.Unconfirmed)
        {
            _faultLabel.Text = $"Last communication/input fault: {row.Detail}";
        }
    }

    private void EmitFault(InputFaultKind kind)
    {
        var fault = _camera.EmitInputFault(kind);
        AddResult(ScanRow.From(fault), "");
        _console.RecordInputFault();
        _faultLabel.Text = $"Last communication/input fault: {fault.Message}";
        _feedbackLabel.Text = "Input fault shown. Nothing was submitted.";
    }

    private ListViewItem AddResult(ScanRow row, string context)
    {
        var item = new ListViewItem { UseItemStyleForSubItems = true };
        Show(item, row, context);
        _resultsList.Items.Insert(0, item);
        while (_resultsList.Items.Count > MaxResultRows)
        {
            _resultsList.Items.RemoveAt(_resultsList.Items.Count - 1);
        }

        return item;
    }

    private static void Show(ListViewItem item, ScanRow row, string context)
    {
        item.SubItems.Clear();
        item.Text = row.Time.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        // The status is always written out; the colour only repeats it (P-20: colours provisional).
        var traceability = row.TraceabilityColumn();
        item.SubItems.AddRange(
            [row.Barcode, row.Score, row.Count, row.StatusText, row.Reasons, row.Dispatch, context, row.Detail, traceability]);
        item.BackColor = row.Status switch
        {
            ScanRowStatus.Pass => PassColor,
            ScanRowStatus.Red => RedColor,
            ScanRowStatus.NoRead => NoReadColor,
            ScanRowStatus.Fault => FaultColor,
            ScanRowStatus.Unconfirmed => UnconfirmedColor,
            _ => SystemColors.Window,
        };
        item.ToolTipText = $"{row.StatusText} {row.Reasons} {row.Dispatch} {row.Detail} {row.Traceability}".Trim();
    }

    // --- status and warnings --------------------------------------------------

    private async Task RefreshStatusAsync()
    {
        await GuardedAsync(async token =>
        {
            var history = await _api.GetHistorySettingAsync(token);
            if (IsDisposed)
            {
                return;
            }

            _historyLabel.Text = HistoryNotice.StateText(history.Value);
            _historyLabel.ForeColor = history.Value is { Enabled: true } ? Color.DarkGreen : Color.DarkRed;
            _historyNoticeLabel.Text = history.IsConfirmed
                ? HistoryNotice.NoticeText(history.Value)
                : $"{HistoryNotice.NoticeText(null)} {history.Message}";
        });
        await ReadWarningsAsync(_warnings.RefreshAsync);
    }

    private async Task ReadWarningsAsync(Func<CancellationToken, Task> read)
    {
        _refreshButton.Enabled = false;
        _loadMoreButton.Enabled = false;
        await GuardedAsync(async token =>
        {
            await read(token);
            if (IsDisposed)
            {
                return;
            }

            _warningsLabel.Text = _warnings.Summary;
            _warningsLabel.ForeColor = _warnings.HasMore || _warnings.LastError is not null
                ? Color.DarkRed
                : SystemColors.ControlText;
            _warningsList.BeginUpdate();
            _warningsList.Items.Clear();
            foreach (var warning in _warnings.Items)
            {
                _warningsList.Items.Add(new ListViewItem(
                [
                    warning.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    warning.Barcode,
                    string.Join(", ", warning.Reasons.Select(ScanRow.ReasonText)),
                    ScanRow.StateText(warning.State),
                    warning.Warning switch
                    {
                        RejectWarning.NotDispatched => "NOT_DISPATCHED",
                        RejectWarning.OutcomeUncertain => "OUTCOME_UNCERTAIN",
                        RejectWarning.DispatchFailed => "DISPATCH_FAILED",
                        _ => "",
                    },
                    warning.SourceEventId.ToString(),
                ]));
            }

            _warningsList.EndUpdate();
        });
        if (!IsDisposed)
        {
            _refreshButton.Enabled = _enabled;
            _loadMoreButton.Enabled = _enabled && _warnings.HasMore;
        }
    }

    // --- layout ---------------------------------------------------------------

    private void BuildLayout()
    {
        const int groupWidth = 360;

        // The left column scrolls: on a small or strongly scaled screen every
        // control stays reachable instead of being cut off.
        var left = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = groupWidth + 30,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(6, 4, 0, 4),
        };
        left.Controls.Add(Group(
            "Active context", groupWidth,
            ("", _factoryLabel), ("Product", _productBox), ("Batch", _batchBox), ("", _limitsLabel), ("", Row(_refreshLimitsButton)),
            ("", _lockLabel), ("", Row(_lockButton, _unlockButton)),
            ("", _sessionLabel), ("", Row(_startButton, _stopButton)), ("", _blockerLabel), ("", _contextFeedback)));
        left.Controls.Add(Group("Camera source", groupWidth, ("", _cameraLabel)));
        left.Controls.Add(Group(
            "FakeCamera (synthetic input)", groupWidth,
            ("Barcode / OCR", _barcodeBox), ("Camera Score", _scoreBox), ("Camera Count", _countBox),
            ("", Row(_scanButton)), ("Camera line", _lineBox), ("", Row(_lineButton)),
            ("", Row(_disconnectButton, _malformedButton)), ("", _feedbackLabel)));
        left.Controls.Add(Group("PLC (Reject output)", groupWidth, ("", _plcModeLabel), ("", _plcSignalLabel)));
        _fakePlcGroup = Group(
            "FakePLC (synthetic, in memory)", groupWidth, ("Outcome", _plcBox), ("Delay (ms)", _plcDelayBox));
        left.Controls.Add(_fakePlcGroup);

        var status = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(6, 2, 6, 2),
        };
        status.Controls.AddRange([_historyLabel, _historyNoticeLabel, _faultLabel, _limitsNoticeLabel, _countersLabel]);

        var warningsBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        _loadMoreButton.Enabled = false;
        _warningsLabel.Margin = new Padding(8, 8, 0, 0);
        warningsBar.Controls.AddRange([_refreshButton, _loadMoreButton, _warningsLabel]);

        var results = new GroupBox { Dock = DockStyle.Fill, Text = "Live Scan Results (newest first)" };
        results.Controls.Add(_resultsList);
        var warnings = new GroupBox
        {
            Dock = DockStyle.Fill,
            Text = "Reject Warnings (read-only: listing never dispatches)",
        };
        warnings.Controls.Add(_warningsList);
        warnings.Controls.Add(warningsBar);

        _split.Panel1.Controls.Add(results);
        _split.Panel2.Controls.Add(warnings);

        Controls.Add(_split);
        Controls.Add(status);
        Controls.Add(left);

        if (!_enabled)
        {
            foreach (Control control in new Control[]
                     {
                         _productBox, _batchBox, _refreshLimitsButton, _lockButton, _unlockButton, _startButton, _stopButton, _barcodeBox,
                         _scoreBox, _countBox, _scanButton, _lineBox, _lineButton, _disconnectButton, _malformedButton,
                         _plcBox, _plcDelayBox,
                         _refreshButton, _loadMoreButton,
                     })
            {
                control.Enabled = false;
            }

            _contextFeedback.Text = "Fake scanning is not enabled in this configuration.";
        }
    }
}
