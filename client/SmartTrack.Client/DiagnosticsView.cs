using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Logging;
using SmartTrack.ClientCore.Scanning;
using Microsoft.Extensions.Logging;

namespace SmartTrack.Client;

/// <summary>
/// Settings › Diagnostics: the backend, Camera and log status of this station as the window shows them in its status
/// rail, with Check backend, local diagnostics export, and dispatch state explanations.
/// Nothing here connects to, tests or writes to a device.
/// </summary>
internal sealed class DiagnosticsView : UserControl
{
    private readonly Label _backend = new();
    private readonly Label _lastCheck = new();
    private readonly Label _environment = new();
    private readonly Label _api = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _camera = new();
    private readonly Label _log = new();
    private readonly DarkButton _check = new("Check backend", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44 };
    private readonly DarkButton _export = new("Export diagnostics…", ButtonKind.Primary, 10f) { AutoSize = true, TouchHeight = 44, Enabled = false };
    private readonly DarkButton _openFolder = new("Open folder", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44, Visible = false };
    private readonly Label _exportResult = new() { AutoSize = true, UseMnemonic = false };
    private readonly ListView _cameraLines = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        GridLines = false,
        HideSelection = false,
        MultiSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        ShowItemToolTips = true,
    };
    private readonly DarkButton _copyCameraLines = new("Copy", ButtonKind.Neutral, 9.5f)
    {
        AutoSize = true,
        TouchHeight = 44,
        Enabled = false,
    };
    private readonly DarkButton _clearCameraLines = new("Clear", ButtonKind.Neutral, 9.5f)
    {
        AutoSize = true,
        TouchHeight = 44,
        Enabled = false,
    };
    private const string CameraLinesMemoryNote = "";
    private readonly Label _cameraLinesNote = PageKit.Note(CameraLinesMemoryNote);
    private readonly System.Windows.Forms.Timer _cameraLinesTimer = new() { Interval = 1000 };
    private CameraLineLog? _cameraLineLog;
    private long _lastRenderedCameraLinesVersion = -1;
    private string? _zipPath;
    private bool _exporting;

    public DiagnosticsView()
    {
        SuspendLayout();
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        BuildLayout();
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ResumeLayout(false);
        _check.Click += (_, _) => CheckBackendRequested?.Invoke(this, EventArgs.Empty);
        _copyCameraLines.Click += (_, _) => CopyCameraLines();
        _clearCameraLines.Click += (_, _) => ClearCameraLines();
        _cameraLinesTimer.Tick += (_, _) => RefreshCameraLines();
        _check.AccessibleName = "Check backend (Diagnostics)";
        _openFolder.Click += (_, _) =>
        {
            if (_zipPath is not null)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(_zipPath)!) { UseShellExecute = true });
                }
                catch
                {
                    _exportResult.Text = "The folder could not be opened. Use the ZIP path shown above.";
                }
            }
        };
    }

    public void ConfigureExport(Func<DiagnosticsSnapshot> capture, string state, string installation, ILogger? logger,
        string? desktop = null, string? programData = null)
    {
        _export.Enabled = true;
        _export.Click += async (_, _) =>
        {
            if (_exporting)
            {
                return;
            }
            _exporting = true;
            _export.Enabled = false;
            _openFolder.Visible = false;
            _exportResult.Text = "Collecting and redacting local logs…";
            try
            {
                var snapshot = capture();
                var result = await Task.Run(() =>
                {
                    if (DiagnosticsOffline.PackageVersion(installation) is { } version)
                    {
                        snapshot.Values["Version"] = version;
                    }
                    return DiagnosticsCollector.Export(snapshot,
                        DiagnosticsCollector.Directories(state, installation, programData), state, desktop);
                });
                if (!IsDisposed)
                {
                    _zipPath = result.Path;
                    _exportResult.Text = $"Diagnostics exported: {result.Path}";
                    _openFolder.Visible = true;
                }
                logger?.LogInformation("Diagnostics export completed. Files={Count}", result.Entries.Count);
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Diagnostics export failed: {Reason}", ex.GetType().Name);
                if (!IsDisposed)
                {
                    _exportResult.Text = "Export failed. Check that the desktop or state directory is writable.";
                }
            }
            finally
            {
                _exporting = false;
                if (!IsDisposed)
                {
                    _export.Enabled = true;
                }
            }
        };
    }

    public event EventHandler? CheckBackendRequested;

    public void ConfigureCameraLines(CameraLineLog? cameraLineLog)
    {
        _cameraLineLog = cameraLineLog;
        _copyCameraLines.Enabled = cameraLineLog is not null;
        _clearCameraLines.Enabled = cameraLineLog is not null;
        _cameraLinesNote.Text = cameraLineLog is null
            ? "Camera line capture is unavailable in this client session. " + CameraLinesMemoryNote
            : CameraLinesMemoryNote + " With no selection, Copy copies all visible rows.";
        _lastRenderedCameraLinesVersion = -1;
        RefreshCameraLines();
        UpdateCameraLinesTimer();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateCameraLinesTimer();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cameraLinesTimer.Stop();
            _cameraLinesTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Enabled while no check is running (the window runs one check at a time).</summary>
    public void EnableCheck(bool enabled) => _check.Enabled = enabled;

    /// <summary>The backend, Camera and log status as the window shows them in its status rail.</summary>
    public void ShowStation(string backend, Tone backendTone, string lastCheck, string environment, string api, string camera, string log, bool logHealthy)
    {
        _backend.Text = backend;
        _backend.ForeColor = backendTone switch { Tone.Bad => Theme.BadText, Tone.Warn => Theme.WarnText, Tone.Good => Theme.GoodText, _ => Theme.Ink };
        _lastCheck.Text = lastCheck;
        _environment.Text = environment;
        _api.Text = api;
        _camera.Text = camera;
        _log.Text = log;
        _log.ForeColor = logHealthy ? Theme.Ink : Theme.BadText;
    }

    private void BuildLayout()
    {
        _cameraLines.Columns.Add("Time (local)", 150);
        _cameraLines.Columns.Add("Camera line", 420);
        _cameraLines.Columns.Add("Result", 150);
        PageKit.Darken(_cameraLines);
        _cameraLines.AccessibleName = "Current-session camera input lines";
        _cameraLines.Height = 220;
        _cameraLines.HandleCreated += (_, _) => ScaleCameraLineColumns();
        _cameraLines.DpiChangedAfterParent += (_, _) => ScaleCameraLineColumns();

        var left = new PageColumn();
        var export = left.Add(new Section("Support diagnostics"));
        export.Add(PageKit.Note("Logs of the last 7 days, without passwords or images."));
        export.Add(PageKit.Buttons(_export, _openFolder));
        export.Add(_exportResult);
        var station = left.Add(new Section("Backend and station"));
        var stationValues = station.Add(new KeyValues());
        stationValues.Add("Backend", _backend);
        stationValues.Add("Last manual check", _lastCheck);
        stationValues.Add("Environment", _environment);
        stationValues.Add("Backend API", _api);
        stationValues.Add("Camera", _camera);
        stationValues.Add("Local log", _log);
        stationValues.Add("Real PLC output", new Label { Text = "One client with real PLC writes per computer (checked at startup)." });
        station.Add(PageKit.Buttons(_check));
        left.Finish();

        var right = new PageColumn();
        var cameraLines = right.Add(new Section("Camera lines (this session)"));
        cameraLines.Add(_cameraLinesNote);
        cameraLines.Add(_cameraLines);
        cameraLines.Add(PageKit.Buttons(_copyCameraLines, _clearCameraLines));

        var states = right.Add(new Section("Dispatch states"));
        foreach (var (kind, label, meaning) in new[]
                 {
                     (DispatchBadgeKind.Dispatched, "DISPATCHED", "The output driver acknowledged one call. NOT a confirmed physical rejection. Marked SIMULATED when the FakePLC made it."),
                     (DispatchBadgeKind.DispatchFailed, "DISPATCH_FAILED", "The driver reported a failure, or nothing was written (output unavailable, disabled or blocked). Not resent."),
                     (DispatchBadgeKind.Uncertain, "UNCERTAIN", "The call began and its outcome is unknown. Not resent. With MX Component the Reject output is blocked until resumed."),
                     (DispatchBadgeKind.NotDispatched, "PENDING · NOT DISPATCHED", "Recorded by the backend; no call was made by this window. Never sent later."),
                     (DispatchBadgeKind.NotCalled, "NOT CALLED", "The output was not called for this scan (for example the start was not confirmed or refused)."),
                 })
        {
            var chip = new Chip(9f) { Margin = new Padding(0, 4, 0, 2) };
            chip.Show(label, Theme.Badge(kind));
            states.Add(chip);
            states.Add(PageKit.Note(meaning));
        }

        right.Finish();

        Controls.Add(new PageSplit(left, right, even: true));
        Controls.Add(new PageHeader(
            "Diagnostics",
            new Label
            {
                AutoSize = true, UseMnemonic = false,
                Text = "",
            }));
    }

    private void ScaleCameraLineColumns()
    {
        if (_cameraLines.Columns.Count < 3)
        {
            return;
        }

        _cameraLines.Columns[0].Width = PageKit.Px(_cameraLines, 150);
        _cameraLines.Columns[1].Width = PageKit.Px(_cameraLines, 420);
        _cameraLines.Columns[2].Width = PageKit.Px(_cameraLines, 150);
        PageKit.FillLastColumn(_cameraLines);
    }

    private void UpdateCameraLinesTimer()
    {
        if (Visible && _cameraLineLog is not null && !IsDisposed)
        {
            RefreshCameraLines();
            _cameraLinesTimer.Start();
        }
        else
        {
            _cameraLinesTimer.Stop();
        }
    }

    private void RefreshCameraLines()
    {
        if (IsDisposed || _cameraLineLog is null)
        {
            _cameraLines.Items.Clear();
            return;
        }

        if (_cameraLines.SelectedItems.Count > 0)
        {
            return;
        }

        var version = _cameraLineLog.Version;
        if (version == _lastRenderedCameraLinesVersion)
        {
            return;
        }

        var entries = _cameraLineLog.Snapshot();
        _cameraLines.BeginUpdate();
        try
        {
            _cameraLines.Items.Clear();
            foreach (var entry in entries.Reverse())
            {
                var item = new ListViewItem(entry.At.ToLocalTime().ToString(
                    "yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture));
                item.SubItems.Add(CameraLineLog.DisplayContent(entry));
                item.SubItems.Add(entry.ParseResult);
                item.ToolTipText = item.SubItems[1].Text;
                item.ForeColor = entry.ParseResult.StartsWith("FAULT:", StringComparison.Ordinal)
                    ? Theme.BadText
                    : Theme.Ink;
                _cameraLines.Items.Add(item);
            }
        }
        finally
        {
            _cameraLines.EndUpdate();
        }

        _lastRenderedCameraLinesVersion = version;
    }

    private void CopyCameraLines()
    {
        if (_cameraLineLog is null)
        {
            return;
        }

        var selected = _cameraLines.SelectedItems.Cast<ListViewItem>().OrderBy(item => item.Index).ToList();
        var rows = selected.Count > 0 ? selected : _cameraLines.Items.Cast<ListViewItem>().ToList();
        var text = string.Join(Environment.NewLine, rows.Select(item =>
            string.Join('\t', item.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(subItem => subItem.Text))));
        try
        {
            if (text.Length > 0)
            {
                Clipboard.SetText(text);
            }

            _cameraLines.SelectedItems.Clear();
            _cameraLinesNote.Text = rows.Count == 0
                ? "There are no camera input lines to copy. " + CameraLinesMemoryNote
                : $"Copied {rows.Count} camera input line(s). " + CameraLinesMemoryNote;
        }
        catch (Exception ex)
        {
            _cameraLinesNote.Text = $"Could not copy camera lines ({ex.GetType().Name}).";
        }
    }

    private void ClearCameraLines()
    {
        _cameraLines.SelectedItems.Clear();
        _cameraLineLog?.Clear();
        _lastRenderedCameraLinesVersion = -1;
        RefreshCameraLines();
        _cameraLinesNote.Text = "Camera lines cleared from current-session memory. Nothing was written to disk. " + CameraLinesMemoryNote;
    }
}
