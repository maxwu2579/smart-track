using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// The Fake scanning station: test context, FakeCamera input, live results, status
/// and Reject warnings. Presentation only. It reads text from ClientCore and adds
/// colours; it compares no Score or Count and decides no result. The warning list
/// is display only: nothing here dispatches a listed request.
/// </summary>
public sealed class FakeScanView : UserControl
{
    private const int MaxResultRows = 500;
    private static readonly Color PassColor = Color.FromArgb(198, 239, 206);
    private static readonly Color RedColor = Color.FromArgb(255, 199, 206);
    private static readonly Color NoReadColor = Color.FromArgb(255, 204, 128);
    private static readonly Color FaultColor = Color.FromArgb(217, 217, 217);
    private static readonly Color UnconfirmedColor = Color.FromArgb(255, 242, 170);

    private readonly FakeScanApiClient _api;
    private readonly FakeCamera _camera;
    private readonly ScanProcessor _processor;
    private readonly FakePlc _plc;
    private readonly RejectWarningsList _warnings;
    private readonly BackendLink _link;
    private readonly bool _enabled;
    private readonly CancellationTokenSource _closing = new();
    private bool _disposed;

    private readonly ComboBox _factoryBox = NewCombo();
    private readonly ComboBox _productBox = NewCombo();
    private readonly ComboBox _batchBox = NewCombo();
    private readonly Button _reloadButton = NewButton("Reload context");
    private readonly TextBox _barcodeBox = new() { Dock = DockStyle.Fill, Text = "SYN-0001" };
    private readonly TextBox _scoreBox = new() { Dock = DockStyle.Fill, Text = "90" };
    private readonly TextBox _countBox = new() { Dock = DockStyle.Fill, Text = "12" };
    private readonly Button _scanButton = NewButton("Emit Scan");
    private readonly Button _disconnectButton = NewButton("Emit Input Fault: disconnect");
    private readonly Button _malformedButton = NewButton("Emit Input Fault: malformed");
    private readonly Label _feedbackLabel = NewText("Ready.");
    private readonly ComboBox _plcBox = NewCombo();
    private readonly NumericUpDown _plcDelayBox = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 10000, Increment = 250 };
    private readonly Label _backendLabel = NewText("Backend: not contacted yet", 580);
    private readonly Label _historyLabel = NewText("History: UNKNOWN", 580);
    private readonly Label _historyNoticeLabel = NewText("", 580);
    private readonly Label _faultLabel = NewText("Last communication/input fault: none", 580);
    private readonly ListView _resultsList = NewList(
        ("Captured (UTC)", 100), ("Barcode", 130), ("Score", 55), ("Count", 50), ("Status", 95),
        ("RED reasons", 150), ("Reject Request / dispatch", 330), ("Detail", 420));
    private readonly Label _warningsLabel = NewText("Warnings not loaded.", 1200);
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly Button _refreshButton = NewButton("Refresh");
    private readonly Button _loadMoreButton = NewButton("Load More");
    private readonly ListView _warningsList = NewList(
        ("Created (UTC)", 150), ("Barcode", 130), ("RED reasons", 170), ("State", 115), ("Warning", 140),
        ("Source event ID", 260));

    public FakeScanView(
        FakeScanApiClient api,
        FakeCamera camera,
        ScanProcessor processor,
        FakePlc plc,
        RejectWarningsList warnings,
        BackendLink link,
        IOptions<ClientOptions> options)
    {
        _api = api;
        _camera = camera;
        _processor = processor;
        _plc = plc;
        _warnings = warnings;
        _link = link;
        _enabled = options.Value.FakeScanEnabled;

        SuspendLayout();
        BuildLayout();
        // Sizes below are written for the 96 dpi design font, like the designer's
        // forms; the framework scales them to the font actually in use.
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ResumeLayout(false);

        _plcBox.Items.AddRange(["Success", "Failure", "Timeout (outcome unknown)"]);
        _plcBox.SelectedIndex = 0;
        _plcBox.SelectedIndexChanged += (_, _) => _plc.Behaviour = (FakePlcBehaviour)_plcBox.SelectedIndex;
        _plcDelayBox.ValueChanged += (_, _) => _plc.Delay = TimeSpan.FromMilliseconds((double)_plcDelayBox.Value);
        _factoryBox.SelectedIndexChanged += async (_, _) => await LoadProductsAndBatchesAsync();
        _reloadButton.Click += async (_, _) => await ReloadContextAsync();
        _scanButton.Click += async (_, _) => await EmitScanAsync();
        _disconnectButton.Click += (_, _) => EmitFault(InputFaultKind.Disconnected);
        _malformedButton.Click += (_, _) => EmitFault(InputFaultKind.MalformedMessage);
        _refreshButton.Click += async (_, _) => await RefreshStatusAsync();
        _loadMoreButton.Click += async (_, _) => await ReadWarningsAsync(_warnings.LoadMoreAsync);
        _link.Changed += Link_Changed;

        if (!_enabled)
        {
            foreach (Control control in new Control[]
                     {
                         _factoryBox, _productBox, _batchBox, _reloadButton, _barcodeBox, _scoreBox, _countBox,
                         _scanButton, _disconnectButton, _malformedButton, _plcBox, _plcDelayBox, _refreshButton,
                         _loadMoreButton,
                     })
            {
                control.Enabled = false;
            }

            _feedbackLabel.Text = "Fake scanning is not enabled in this configuration.";
        }
    }

    /// <summary>Reads what the view shows. Reading only: nothing is dispatched or changed.</summary>
    public async Task StartAsync()
    {
        if (!_enabled)
        {
            return;
        }

        await ReloadContextAsync();
        await RefreshStatusAsync();
    }

    protected override void Dispose(bool disposing)
    {
        // Disposed twice in normal use: by the window that holds it, then by the container.
        if (disposing && !_disposed)
        {
            _disposed = true;
            _link.Changed -= Link_Changed;
            _closing.Cancel();
            _closing.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        base.ScaleControl(factor, specified);
        // Column widths are not bounds, so the framework leaves them alone.
        foreach (var list in new[] { _resultsList, _warningsList })
        {
            foreach (ColumnHeader column in list.Columns)
            {
                column.Width = (int)Math.Round(column.Width * factor.Width);
            }
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _split.SplitterDistance = Math.Max(_split.Panel1MinSize, (int)(_split.Height * 0.55));
    }

    // --- test context ---------------------------------------------------------

    private async Task ReloadContextAsync()
    {
        await GuardedAsync(async token =>
        {
            var factories = await _api.GetFactoriesAsync(token);
            if (IsDisposed)
            {
                return;
            }

            _factoryBox.Items.Clear();
            _productBox.Items.Clear();
            _batchBox.Items.Clear();
            if (!factories.IsConfirmed)
            {
                _feedbackLabel.Text = $"Test context not loaded. {factories.Message}";
                return;
            }

            _factoryBox.Items.AddRange([.. factories.Value!.Items.Select(f => new Choice(f.Id, $"{f.Code} - {f.Name}"))]);
            if (_factoryBox.Items.Count == 0)
            {
                _feedbackLabel.Text = "No Factory exists in the backend. Create synthetic test data first.";
                return;
            }

            // Raises SelectedIndexChanged, which loads the Products and Batches.
            _factoryBox.SelectedIndex = 0;
        });
    }

    private async Task LoadProductsAndBatchesAsync()
    {
        if (_factoryBox.SelectedItem is not Choice { Id: { } factoryId })
        {
            return;
        }

        await GuardedAsync(async token =>
        {
            var products = await _api.GetProductsAsync(factoryId, token);
            var batches = await _api.GetBatchesAsync(factoryId, token);
            if (IsDisposed)
            {
                return;
            }

            _productBox.Items.Clear();
            _batchBox.Items.Clear();
            _batchBox.Items.Add(new Choice(null, "(no Batch)"));
            _batchBox.SelectedIndex = 0;
            if (!products.IsConfirmed || !batches.IsConfirmed)
            {
                _feedbackLabel.Text = $"Test context not loaded. {(products.IsConfirmed ? batches.Message : products.Message)}";
                return;
            }

            _productBox.Items.AddRange([.. products.Value!.Items.Select(p => new Choice(p.Id, $"{p.Code} - {p.Name}"))]);
            _batchBox.Items.AddRange([.. batches.Value!.Items.Select(b => new Choice(b.Id, b.Code))]);
            if (_productBox.Items.Count > 0)
            {
                _productBox.SelectedIndex = 0;
            }

            _feedbackLabel.Text = _productBox.Items.Count > 0
                ? "Test context loaded."
                : "The selected Factory has no Product.";
        });
    }

    // --- FakeCamera -----------------------------------------------------------

    private async Task EmitScanAsync()
    {
        if (_productBox.SelectedItem is not Choice { Id: { } productId })
        {
            _feedbackLabel.Text = "Not emitted: select a test Product first.";
            return;
        }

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

        var batchId = (_batchBox.SelectedItem as Choice)?.Id;
        var observation = _camera.EmitScan(new FakeTestContext(productId, batchId), _barcodeBox.Text, score, count);
        var item = AddResult(ScanRow.Submitting(observation));
        _feedbackLabel.Text = "Scan emitted; waiting for the backend.";

        await GuardedAsync(async token =>
        {
            var row = ScanRow.From(await _processor.ProcessAsync(observation, token));
            if (IsDisposed)
            {
                return;
            }

            Show(item, row);
            _feedbackLabel.Text = $"Last scan: {row.StatusText}.";
            if (row.Status is ScanRowStatus.Fault or ScanRowStatus.Unconfirmed)
            {
                _faultLabel.Text = $"Last communication/input fault: {row.Detail}";
            }
        });
        await RefreshStatusAsync();
    }

    private void EmitFault(InputFaultKind kind)
    {
        var fault = _camera.EmitInputFault(kind);
        AddResult(ScanRow.From(fault));
        _faultLabel.Text = $"Last communication/input fault: {fault.Message}";
        _feedbackLabel.Text = "Input fault shown. Nothing was submitted.";
    }

    private ListViewItem AddResult(ScanRow row)
    {
        var item = new ListViewItem { UseItemStyleForSubItems = true };
        Show(item, row);
        _resultsList.Items.Insert(0, item);
        while (_resultsList.Items.Count > MaxResultRows)
        {
            _resultsList.Items.RemoveAt(_resultsList.Items.Count - 1);
        }

        return item;
    }

    private static void Show(ListViewItem item, ScanRow row)
    {
        item.SubItems.Clear();
        item.Text = row.Time.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        // The status is always written out; the colour only repeats it (P-20: colours provisional).
        item.SubItems.AddRange([row.Barcode, row.Score, row.Count, row.StatusText, row.Reasons, row.Dispatch, row.Detail]);
        item.BackColor = row.Status switch
        {
            ScanRowStatus.Pass => PassColor,
            ScanRowStatus.Red => RedColor,
            ScanRowStatus.NoRead => NoReadColor,
            ScanRowStatus.Fault => FaultColor,
            ScanRowStatus.Unconfirmed => UnconfirmedColor,
            _ => SystemColors.Window,
        };
        item.ToolTipText = $"{row.StatusText} {row.Reasons} {row.Dispatch} {row.Detail}".Trim();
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

    private void Link_Changed(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        // Raised on whatever thread finished the request.
        BeginInvoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var reachable = _link.IsReachable;
            _backendLabel.Text = reachable switch
            {
                true => "Backend: REACHABLE",
                false => "Backend: NOT REACHABLE",
                _ => "Backend: not contacted yet",
            };
            _backendLabel.ForeColor = reachable == true ? Color.DarkGreen : Color.DarkRed;
            if (_link.LastFault is { } fault)
            {
                _faultLabel.Text =
                    $"Last communication/input fault: {fault.At.UtcDateTime:HH:mm:ss}Z {fault.Message}";
            }
        });
    }

    // Runs one piece of work and swallows only the cancellation caused by closing.
    private async Task GuardedAsync(Func<CancellationToken, Task> work)
    {
        try
        {
            await work(_closing.Token);
        }
        catch (OperationCanceledException) when (IsDisposed || Disposing)
        {
        }
        catch (ObjectDisposedException) when (IsDisposed || Disposing)
        {
        }
    }

    // --- layout ---------------------------------------------------------------

    private void BuildLayout()
    {
        var banner = new Label
        {
            Dock = DockStyle.Top,
            Height = 30,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font(Font, FontStyle.Bold),
            BackColor = Color.FromArgb(255, 235, 59),
            ForeColor = Color.Black,
            Text = "FAKE MODE - synthetic camera, synthetic PLC, test data only. No real device is connected.",
        };

        var left = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = 372,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(6, 4, 0, 4),
        };
        left.Controls.Add(Group(
            "Test Context (Fake only)", 184,
            ("Factory", _factoryBox), ("Product", _productBox), ("Batch (optional)", _batchBox), ("", _reloadButton),
            ("", NewText("Selected by hand: the active Product is chosen before scanning. Test panel only, not the production screen."))));
        left.Controls.Add(Group(
            "FakeCamera", 246,
            ("Barcode / OCR", _barcodeBox), ("Camera Score", _scoreBox), ("Camera Count", _countBox),
            ("", _scanButton), ("", _disconnectButton), ("", _malformedButton), ("", _feedbackLabel)));

        // Across the top of the right side, so the long notice has room.
        var status = Group(
            "Status", 150, ("", _backendLabel), ("", _historyLabel), ("", _historyNoticeLabel), ("", _faultLabel));
        status.Dock = DockStyle.Fill;
        var plc = Group("FakePLC (synthetic, in memory)", 150, ("Outcome", _plcBox), ("Delay (ms)", _plcDelayBox));
        plc.Dock = DockStyle.Right;
        plc.Width = 300;
        var top = new Panel { Dock = DockStyle.Top, Height = 150, Controls = { status, plc } };

        var warningsBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, WrapContents = false };
        _refreshButton.Width = 90;
        _loadMoreButton.Width = 90;
        _loadMoreButton.Enabled = false;
        _warningsLabel.AutoSize = true;
        _warningsLabel.Margin = new Padding(8, 8, 0, 0);
        _warningsLabel.Font = new Font(Font, FontStyle.Bold);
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
        Controls.Add(top);
        Controls.Add(left);
        Controls.Add(banner);
    }

    private static GroupBox Group(string title, int height, params (string Caption, Control Control)[] rows)
    {
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = rows.Length };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < rows.Length; i++)
        {
            var (caption, control) = rows[i];
            var isText = control is Label;
            table.RowStyles.Add(isText ? new RowStyle(SizeType.AutoSize) : new RowStyle(SizeType.Absolute, 29));
            if (!isText)
            {
                control.Dock = DockStyle.Fill;
            }

            if (caption.Length == 0)
            {
                table.Controls.Add(control, 0, i);
                table.SetColumnSpan(control, 2);
            }
            else
            {
                table.Controls.Add(new Label { Text = caption, AutoSize = true, Margin = new Padding(3, 7, 3, 0) }, 0, i);
                table.Controls.Add(control, 1, i);
            }
        }

        return new GroupBox { Text = title, Width = 350, Height = height, Padding = new Padding(6, 4, 6, 4), Controls = { table } };
    }

    private static ComboBox NewCombo() => new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };

    private static Button NewButton(string text) => new() { Text = text, Height = 26, UseVisualStyleBackColor = true };

    // Wrapping text: as wide as its cell, as tall as it needs.
    private static Label NewText(string text, int maxWidth = 334) =>
        new() { Text = text, AutoSize = true, MaximumSize = new Size(maxWidth, 0), Margin = new Padding(3, 2, 3, 2) };

    private static ListView NewList(params (string Title, int Width)[] columns)
    {
        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            ShowItemToolTips = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
        };
        foreach (var (title, width) in columns)
        {
            list.Columns.Add(title, width);
        }

        return list;
    }

    private sealed record Choice(Guid? Id, string Text)
    {
        public override string ToString() => Text;
    }
}
