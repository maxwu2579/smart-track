using SmartTrack.Client.Ui;
using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// History in Fake mode (Phase 1.1G-M3-2): recorded scans read from the backend, newest first.
/// READ ONLY: it never submits a scan, dispatches, edits History, recomputes a result or changes
/// a fixed field. Values are shown as recorded (Score and Score Threshold as the backend's text,
/// the threshold of the scan's own profile version).
///
/// Search starts a new list with the filters shown; Refresh reads it again from the newest scan;
/// Load more appends the next page. There is no automatic refresh. The list's columns change only
/// when a new list starts (never while paging), and nothing here reacts to row selection.
///
/// Export Excel (Phase 1.1G-M3-3B) downloads the backend's workbook for the filters of the last
/// Search (every matching recorded scan, not the rows shown) to a file the operator chooses. One
/// export at a time, cancellable, never retried automatically; the chosen file is replaced only by
/// a complete workbook (HistoryExportClient).
/// </summary>
public sealed class HistoryView : OperatorView
{
    // The Console's row colours (requirements section 9; values still P-20).
    private static readonly Color PassColor = Theme.Hex(0x0F2A1B);
    private static readonly Color RedColor = Theme.Hex(0x3A0F12);
    private static readonly Color NoReadColor = Theme.Hex(0x2E2208);

    private static readonly int[] PageSizes = [50, 100, 200, 500];

    private readonly ProductionConsole _console;
    private readonly HistoryBrowser _browser;
    private readonly HistoryExportClient _exporter;
    private readonly bool _enabled;
    private readonly FakeScanApiClient? _templateApi;
    private readonly ComboBox _templateBox = NewCombo();
    private readonly Label _csvNotice = NewText("", 1000);
    private Guid? _templateFactory;
    private long _templateGeneration;
    private bool _templatesLoading;
    private bool _fillingTemplates;

    private readonly Label _scopeLabel = NewText("", 1400, bold: true);
    private readonly NoteLabel _settingLabel = new() { Text = "History: not read yet", Tone = Tone.Warn, Margin = new Padding(0, 0, 0, 8) };
    private readonly Label _stateLabel = NewText("", 1400, bold: true);
    private readonly Label _columnsLabel = NewText("", 1400);
    private readonly Label _exportFiltersLabel = NewText("", 1400);
    private readonly Label _exportStateLabel = NewText("", 1400, bold: true);
    private readonly Label _exportPermissionLabel = NewText("", 1400);
    private readonly ComboBox _batchBox = NewCombo();
    private readonly ComboBox _productBox = NewCombo();
    private readonly ComboBox _resultBox = NewCombo();
    private readonly ComboBox _reasonBox = NewCombo();
    private readonly ComboBox _pageSizeBox = NewCombo();
    // A picker with its own tick box holds no date natively while unticked and shows the
    // computer's local "now" instead of the value set. So each bound has a separate tick box, and
    // its picker always holds the site time (Singapore, UTC+08:00) it shows; it is used only while ticked.
    private readonly CheckBox _fromEnabled = NewBoundBox("Recorded from (" + SiteTime.Label + ")");
    private readonly CheckBox _toEnabled = NewBoundBox("to (" + SiteTime.Label + ")");
    private readonly DateTimePicker _fromPicker = NewUtcPicker();
    private readonly DateTimePicker _toPicker = NewUtcPicker();
    private readonly TextBox _barcodeBox = NewBox();
    private readonly Button _searchButton = NewButton("Search", 100);
    private readonly ToolTip _tips = new() { AutoPopDelay = 20000 };
    private readonly Button _refreshButton = NewButton("Refresh", 100);
    private readonly Button _moreButton = NewButton("Load more", 140);
    private readonly Button _exportButton = NewButton("Export...", 140);
    private readonly Button _cancelExportButton = NewButton("Cancel export", 130);
    private readonly SmartTrack.ClientCore.Scanning.ImageArchive? _archive;
    private readonly ListView _list;

    // The initial columns (above) are kept until the first search: they were scaled by the
    // framework, and rebuilding them before the window scales would scale them twice.
    private long _shownSequence;
    private IReadOnlyList<HistoryColumnView>? _shownColumns;
    private int _shownRows;

    // The export in progress (one at a time); cancelled by Cancel export or by closing the window.
    private CancellationTokenSource? _export;

    public HistoryView(
        ProductionConsole console, HistoryBrowser browser, HistoryExportClient exporter, IOptions<ClientOptions> options,
        FakeScanApiClient? templateApi = null, ImageArchive? archive = null)
    {
        _archive = archive;
        _console = console;
        _browser = browser;
        _exporter = exporter;
        _enabled = options.Value.BusinessApiEnabled;
        _templateApi = templateApi;
        _templateBox.Items.Add(new TemplateChoice(null, "Standard", "xlsx"));
        _templateBox.SelectedIndex = 0;
        // Design widths (96 dpi): the framework scales these first columns with the window.
        _list = NewList([
            .. HistoryPresentation.CoreHeaders.Select((title, i) => (title, HistoryColumnLayout.CoreDesignWidths[i])),
            ("Fields (CAMERA / FIXED)", HistoryColumnLayout.AggregateDesignWidth)]);
        // Double-click (or Enter) opens the scan with its picture from the image archive.
        _list.ItemActivate += (_, _) => ShowDetails();

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _resultBox.Items.AddRange(["All results", "PASS", "RED", "NO_READ"]);
        _reasonBox.Items.AddRange(["All reasons", "DUPLICATE", "LOW_SCORE", "COUNT_TOO_SHORT"]);
        _pageSizeBox.Items.AddRange([.. PageSizes.Select(size => (object)size.ToString(CultureInfo.InvariantCulture))]);
        _resultBox.SelectedIndex = _reasonBox.SelectedIndex = 0;
        // Today in site time, not the computer's local time (a picker starts at local "now" otherwise).
        (_fromPicker.Value, _toPicker.Value) = SiteTime.TodayPickerRange(TimeProvider.System.GetUtcNow());
        _fromEnabled.CheckedChanged += (_, _) => _fromPicker.Enabled = _fromEnabled.Checked;
        _toEnabled.CheckedChanged += (_, _) => _toPicker.Enabled = _toEnabled.Checked;
        _pageSizeBox.SelectedIndex = Array.IndexOf(PageSizes, HistoryQuery.DefaultPageSize);

        _searchButton.Click += async (_, _) => await GuardedAsync(token => _browser.LoadFirstAsync(QueryFromFilters(), token));
        _refreshButton.Click += async (_, _) => await GuardedAsync(_browser.RefreshAsync);
        _moreButton.Click += async (_, _) => await GuardedAsync(_browser.LoadMoreAsync);
        _exportButton.Click += async (_, _) => await GuardedAsync(ExportAsync);
        _cancelExportButton.Click += (_, _) => _export?.Cancel();
        _templateBox.SelectedIndexChanged += (_, _) =>
        {
            if (!_fillingTemplates && _console.Factory is { } factory && _templateBox.SelectedItem is TemplateChoice choice)
            {
                ExportTemplateSelection.Save(factory.Id, choice.Id);
            }
            ShowTemplate();
        };
        _shownSequence = _browser.Sequence;
        _shownColumns = _browser.Columns;
        _console.Changed += Changed;
        _browser.Changed += Changed;
        RenderNow();
    }

    protected override void OnClosing()
    {
        _console.Changed -= Changed;
        _browser.Changed -= Changed;
        // An export in progress stops; its temporary file is removed and the chosen file is untouched.
        _export?.Cancel();
    }

    private void Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        if (_templateFactory != _console.Factory?.Id)
        {
            _ = GuardedAsync(token => LoadTemplatesAsync(token));
        }
        RenderNow();
    });

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated)
        {
            if (_templateApi is not null)
            {
                _ = GuardedAsync(token => LoadTemplatesAsync(token));
            }
        }
    }

    private async Task LoadTemplatesAsync(CancellationToken token, bool missingSelection = false)
    {
        if (_templateApi is null)
        {
            return;
        }
        var factory = _console.Factory?.Id;
        var previousFactory = _templateFactory;
        var generation = ++_templateGeneration;
        _templateFactory = factory;
        var wanted = previousFactory == factory && _templateBox.SelectedItem is TemplateChoice choice
            ? choice.Id : factory is { } id ? ExportTemplateSelection.Read(id) : null;
        _templatesLoading = true;
        RenderNow();
        var result = factory is null ? null : await _templateApi.GetExportTemplatesAsync(factory.Value, token);
        if (generation != _templateGeneration || IsDisposed || factory != _console.Factory?.Id)
        {
            return;
        }
        _fillingTemplates = true;
        _templateBox.Items.Clear();
        _templateBox.Items.Add(new TemplateChoice(null, "Standard", "xlsx"));
        if (result?.IsConfirmed == true)
        {
            foreach (var template in result.Value!)
            {
                _templateBox.Items.Add(new TemplateChoice(template.Id, template.Name, template.FileFormat,
                    template.UtcOffsetMinutes, template.VersionNumber));
            }
        }
        var selected = _templateBox.Items.Cast<TemplateChoice>().FirstOrDefault(t => t.Id == wanted);
        var deleted = wanted is not null && selected is null && result?.IsConfirmed == true;
        _templateBox.SelectedItem = missingSelection || deleted ? null : selected ?? _templateBox.Items[0];
        _fillingTemplates = false;
        _templatesLoading = false;
        ShowTemplate();
        if (deleted)
        {
            ShowExportState("This template no longer exists. Select a template before exporting again.", Theme.WarnText);
        }
        if (result is { IsConfirmed: false })
        {
            ShowExportState("Templates could not be read. Select Standard explicitly or refresh the page. " + result.Message, Theme.WarnText);
            _templateBox.SelectedIndex = -1;
        }
        RenderNow();
    }

    private void ShowTemplate()
    {
        var selected = _templateBox.SelectedItem as TemplateChoice;
        _csvNotice.Text = selected?.Format == "csv"
            ? "CSV: Excel may display long numbers in scientific notation or remove leading zeros. The file retains the original text." : "";
        RenderNow();
    }

    /// <summary>
    /// Exports the applied search (the browser's query, not the filter boxes as edited since) to a
    /// chosen file. Runs on the UI thread between awaits; the download itself is asynchronous.
    /// </summary>
    private async Task ExportAsync(CancellationToken closing)
    {
        if (_export is not null || _browser.Query is not { } query || query.FilterProblem() is not null || _templateBox.SelectedItem is not TemplateChoice selected || _templatesLoading)
        {
            return;
        }

        string destination;
        using (var dialog = new SaveFileDialog
               {
                   Title = selected.Format == "csv" ? "Export History to CSV" : "Export History to Excel",
                   Filter = selected.Format == "csv" ? "CSV file (*.csv)|*.csv" : "Excel workbook (*.xlsx)|*.xlsx",
                   DefaultExt = selected.Format,
                   AddExtension = true,
                   OverwritePrompt = true,
                   FileName = $"smarttrack-history-{TimeProvider.System.GetUtcNow():yyyyMMdd'T'HHmmss'Z'}.{selected.Format}",
               })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.FileName.Length == 0)
            {
                return;
            }

            destination = dialog.FileName;
        }

        using var export = CancellationTokenSource.CreateLinkedTokenSource(closing);
        _export = export;
        ShowExportState($"Exporting to {Path.GetFileName(destination)}... (up to {_exporter.Timeout.TotalSeconds:0} s; Cancel export stops it)", Theme.Ink);
        RenderNow();
        try
        {
            var result = await _exporter.ExportAsync(query, destination, export.Token, selected.Id, selected.Format);
            if (selected.Id is not null && (result.StatusCode == 404 || result.ErrorCode == "export_template_format_mismatch"))
            {
                await LoadTemplatesAsync(export.Token, missingSelection: true);
            }
            ShowExportState(
                result.ErrorCode == "export_not_permitted" ? "History export is not enabled for this account."
                    : result.Saved ? $"{result.Message} File: {destination}" : result.Message,
                result.Outcome switch
                {
                    HistoryExportOutcome.Saved => result.BlankWarning is null ? Theme.GoodText : Theme.WarnText,
                    HistoryExportOutcome.Cancelled => Theme.Ink,
                    _ => Theme.BadText,
                });
        }
        finally
        {
            _export = null;
            if (!IsDisposed)
            {
                RenderNow();
            }
        }
    }

    private void ShowExportState(string text, Color colour)
    {
        if (!IsDisposed)
        {
            _exportStateLabel.Text = text;
            _exportStateLabel.ForeColor = colour;
        }
    }

    private static DateTimePicker NewUtcPicker() => new()
    {
        Format = DateTimePickerFormat.Custom,
        CustomFormat = "yyyy-MM-dd HH:mm:ss",
        ShowCheckBox = false,
        Enabled = false,
        Width = 175,
    };

    private static CheckBox NewBoundBox(string caption) =>
        new() { Text = caption, AutoSize = true, Checked = false, Margin = new Padding(3, 6, 3, 3) };

    /// <summary>The picker's wall time is site time (UTC+08:00); unticked means no bound, whatever the picker holds.</summary>
    private static DateTimeOffset? Utc(CheckBox enabled, DateTimePicker picker) =>
        SiteTime.Bound(enabled.Checked, picker.Value);

    private HistoryQuery QueryFromFilters() => new()
    {
        BatchId = (_batchBox.SelectedItem as Choice)?.Id is { } batch && batch != Guid.Empty ? batch : null,
        ProductId = (_productBox.SelectedItem as Choice)?.Id is { } product && product != Guid.Empty ? product : null,
        Result = _resultBox.SelectedIndex switch { 1 => ScanResult.Pass, 2 => ScanResult.Red, 3 => ScanResult.NoRead, _ => null },
        Reason = _reasonBox.SelectedIndex switch
        {
            1 => RedReason.Duplicate, 2 => RedReason.LowScore, 3 => RedReason.CountTooShort, _ => null,
        },
        RecordedFrom = Utc(_fromEnabled, _fromPicker),
        RecordedTo = Utc(_toEnabled, _toPicker),
        // Exact: no trim, no case change. An empty box means no Barcode filter.
        Barcode = _barcodeBox.Text.Length == 0 ? null : _barcodeBox.Text,
        PageSize = PageSizes[Math.Max(0, _pageSizeBox.SelectedIndex)],
    };

    protected override void RenderNow()
    {
        var factory = _console.Factory;
        _templateBox.Enabled = _export is null && !_templatesLoading;
        _scopeLabel.Text = "";
        Fill(_batchBox, [new Choice(Guid.Empty, "All batches"), .. _console.Batches.Select(b => new Choice(b.Id, b.Code))],
            (_batchBox.SelectedItem as Choice)?.Id ?? Guid.Empty);
        Fill(_productBox, [new Choice(Guid.Empty, "All products"), .. _console.Products.Select(p => new Choice(p.Id, $"{p.Code} - {p.Name}"))],
            (_productBox.SelectedItem as Choice)?.Id ?? Guid.Empty);
        if (_batchBox.SelectedIndex < 0)
        {
            _batchBox.SelectedIndex = 0;
        }

        if (_productBox.SelectedIndex < 0)
        {
            _productBox.SelectedIndex = 0;
        }

        var state = _browser.State;
        _stateLabel.Text = _enabled ? _browser.Message : "No backend business connection is configured (no station credential).";
        _stateLabel.ForeColor = state is HistoryState.Failed or HistoryState.RestartNeeded
                                || (state == HistoryState.NotLoaded && _browser.Message != HistoryBrowser.NotLoadedMessage)
            ? Theme.BadText
            : Theme.Ink;
        _columnsLabel.Text = _browser.View switch
        {
            HistoryViewKind.Batch => _browser.Columns.Count == 0
                ? "This Batch had no CAMERA or FIXED field names when the list was read; any value is in Other fields."
                : $"{_browser.Columns.Count} field column(s) pinned at catalogue entry {_browser.ColumnSetVersion}; names first recorded later are in Other fields. Refresh to include them.",
            HistoryViewKind.All => "No Batch filter: no per-field columns; every value is in Fields, labelled CAMERA or FIXED.",
            _ => "",
        };

        _searchButton.Enabled = _enabled;
        _refreshButton.Enabled = _enabled && _browser.Query is not null && state != HistoryState.Loading;
        _moreButton.Enabled = _enabled && _browser.CanLoadMore;
        _moreButton.Text = _browser.AtRowLimit ? "Row limit reached" : $"Load more (next {_browser.Query?.PageSize ?? HistoryQuery.DefaultPageSize})";
        var applied = _browser.Query;
        // The full list of filters is in the tooltip; the page shows one line.
        _exportFiltersLabel.Text = applied is null ? "Press Search, then Export." : "Export uses the last search filters.";
        _tips.SetToolTip(_exportFiltersLabel, HistoryPresentation.ExportFilters(
            applied,
            applied?.BatchId is { } batchId ? _batchBox.Items.OfType<Choice>().FirstOrDefault(c => c.Id == batchId)?.Text : null,
            applied?.ProductId is { } productId ? _productBox.Items.OfType<Choice>().FirstOrDefault(c => c.Id == productId)?.Text : null));
        _templateBox.Enabled = _export is null && !_templatesLoading;
        _exportPermissionLabel.Text = "";
        _exportButton.Enabled = _enabled && _export is null && !_templatesLoading
            && _templateBox.SelectedItem is TemplateChoice && applied is not null && applied.FilterProblem() is null;
        _exportButton.Text = _export is null ? "Export..." : "Exporting...";
        _cancelExportButton.Enabled = _export is not null;

        ShowRows();
    }

    /// <summary>
    /// Rebuilds the columns only when a new list started or its first page arrived; otherwise
    /// appends only the rows not shown yet. Never called from a list event.
    /// </summary>
    private void ShowRows()
    {
        var sequence = _browser.Sequence;
        var columns = _browser.Columns;
        var rows = _browser.Rows;
        _list.BeginUpdate();
        try
        {
            if (sequence != _shownSequence || !ReferenceEquals(columns, _shownColumns) || rows.Count < _shownRows)
            {
                RebuildColumns(columns);
                _list.Items.Clear();
                _shownSequence = sequence;
                _shownColumns = columns;
                _shownRows = 0;
            }

            for (var i = _shownRows; i < rows.Count; i++)
            {
                _list.Items.Add(Item(rows[i]));
            }

            _shownRows = rows.Count;
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private void RebuildColumns(IReadOnlyList<HistoryColumnView> columns)
    {
        // Scaled by the list's own DPI: after the window has scaled, AutoScaleDimensions equals
        // CurrentAutoScaleDimensions, so their ratio (1) cannot scale columns added now.
        var dpi = _list.DeviceDpi;
        _list.Columns.Clear();
        for (var i = 0; i < HistoryPresentation.CoreHeaders.Count; i++)
        {
            _list.Columns.Add(HistoryPresentation.CoreHeaders[i], HistoryColumnLayout.Scaled(HistoryColumnLayout.CoreDesignWidths[i], dpi));
        }

        foreach (var column in columns)
        {
            _list.Columns.Add(HistoryPresentation.Header(column), HistoryColumnLayout.Scaled(HistoryColumnLayout.FieldDesignWidth, dpi));
        }

        _list.Columns.Add(
            HistoryPresentation.AggregateHeader(_browser.View ?? HistoryViewKind.All),
            HistoryColumnLayout.Scaled(HistoryColumnLayout.AggregateDesignWidth, dpi));
        PageKit.FillLastColumn(_list);
    }

    private void ShowDetails()
    {
        if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not Guid eventId
            || _browser.Rows.FirstOrDefault(row => row.SourceEventId == eventId) is not { } scan)
        {
            return;
        }

        var status = HistoryPresentation.Result(scan.Result);
        string Local(DateTimeOffset at) =>
            $"{at.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}  ({at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} UTC)";
        var details = new ScanDetails(
            scan.Result switch
            {
                ScanResult.Pass => SmartTrack.ClientCore.Presentation.ScanRowStatus.Pass,
                ScanResult.Red => SmartTrack.ClientCore.Presentation.ScanRowStatus.Red,
                _ => SmartTrack.ClientCore.Presentation.ScanRowStatus.NoRead,
            },
            status,
            scan.Barcode,
            scan.CapturedAt,
            scan.SourceEventId,
            [
                new DetailGroup("Result", [
                    new DetailLine("Status", status),
                    new DetailLine("Reason", HistoryPresentation.Reasons(scan.Reasons)),
                    new DetailLine("Reject request", HistoryPresentation.RejectStatus(scan.RejectRequestState)),
                ]),
                new DetailGroup("Camera", [
                    new DetailLine("Barcode", scan.Barcode.Length == 0 ? "(none)" : scan.Barcode, Mono: true),
                    new DetailLine("Score", $"{scan.CameraScore}   (minimum {scan.ScoreThreshold})"),
                    new DetailLine("Count", $"{scan.CameraCount.ToString(CultureInfo.InvariantCulture)}   (expected "
                                            + $"{scan.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)})"),
                    new DetailLine("Camera data", string.Join("   ", scan.CameraFields.Select(f => $"{f.Name}={f.Value}")), Mono: true),
                    new DetailLine("Field issues", HistoryPresentation.Issues(scan)),
                ]),
                new DetailGroup("Product", [
                    new DetailLine("Factory", scan.FactoryCode),
                    new DetailLine("Product", $"{scan.ProductCode}  {scan.ProductName}".Trim()),
                    new DetailLine("Batch", scan.BatchCode ?? ""),
                    new DetailLine("Profile version", scan.ProfileVersionNumber.ToString(CultureInfo.InvariantCulture)),
                    new DetailLine("Operator", scan.Operator ?? ""),
                    new DetailLine("SAP code", scan.SapCode ?? ""),
                    new DetailLine("DN number", scan.DnNumber ?? ""),
                    new DetailLine("Customer", scan.Customer ?? ""),
                ]),
                new DetailGroup("Time", [
                    new DetailLine("Captured", Local(scan.CapturedAt)),
                    new DetailLine("Recorded", Local(scan.RecordedAt)),
                ]),
                new DetailGroup("Traceability", [
                    new DetailLine("Fixed fields", string.Join("   ", scan.FixedFields.Select(f => $"{f.Name}={f.Value}"))),
                    new DetailLine("Other fields", HistoryPresentation.Aggregate(scan.OtherFields)),
                ]),
                new DetailGroup("Record", [
                    new DetailLine("Source event ID", scan.SourceEventId.ToString(), Mono: true),
                ]),
            ]);
        using var dialog = new ScanDetailsDialog(details, _archive);
        dialog.ShowDialog(this);
    }

    private static ListViewItem Item(HistoryScanView scan)
    {
        var cells = HistoryPresentation.Cells(scan).ToArray();
        if (scan.RejectRequestState == RejectState.Dispatched)
            cells[12] = "DISPATCHED\nPhysical rejection unconfirmed.";
        var item = new ListViewItem(cells[0]) { Tag = scan.SourceEventId };
        item.SubItems.AddRange([.. cells.Skip(1)]);
        if (scan.RejectRequestState == RejectState.Dispatched)
        {
            item.UseItemStyleForSubItems = false;
            item.SubItems[12].ForeColor = Theme.Blue;
        }
        // The written Result is always there; the colour only repeats it.
        item.BackColor = HistoryPresentation.Colour(scan.Result) switch
        {
            HistoryRowColour.Red => RedColor,
            HistoryRowColour.NoRead => NoReadColor,
            _ => PassColor,
        };
        item.ToolTipText = $"{HistoryPresentation.Result(scan.Result)} {HistoryPresentation.Reasons(scan.Reasons)} | {cells[^1]}".Trim();
        return item;
    }

    /// <summary>
    /// The History setting as the Console last read it, with its notice (shown by the window; this page reads nothing
    /// for it). Whether one scan was recorded is that scan's own answer, never this setting.
    /// </summary>
    public void ShowSetting(string text, bool? enabled, string detail)
    {
        _settingLabel.Text = string.IsNullOrWhiteSpace(detail) ? text : $"{text}. {detail}";
        _settingLabel.Tone = enabled switch { true => Tone.Info, false => Tone.Warn, _ => Tone.Warn };
        // ON is on the status rail; only OFF or unknown is worth the room above the filters.
        _settingLabel.Visible = enabled != true;
    }

    /// <summary>A tick box (the bound is used only when ticked) and its picker.</summary>
    private static Control Bound(CheckBox enabled, DateTimePicker picker)
    {
        enabled.ForeColor = Theme.Ink3;
        enabled.Font = Theme.Head(8.5f, FontStyle.Bold);
        enabled.MinimumSize = new Size(0, 44);
        picker.MinimumSize = new Size(0, 44);
        enabled.Margin = new Padding(0, 0, 0, 4);
        picker.Font = Theme.Body(10.5f);
        picker.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        picker.Margin = new Padding(0);
        var field = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 12, 8),
            Width = 230,
        };
        field.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        field.Controls.Add(enabled, 0, 0);
        field.Controls.Add(picker, 0, 1);
        return field;
    }

    private static Control Pair(string caption, Control control, int width)
    {
        var field = PageKit.Field(caption, control);
        field.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        field.Margin = new Padding(0, 0, 12, 8);
        field.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, Math.Max(width, 150));
        return field;
    }

    private void BuildLayout()
    {
        // R2.1 History: the setting, the filters with the actions, the messages, then the recorded scans.
        // The controls, their states and their actions are the ones above.
        var filters = new Section("Filters") { Margin = new Padding(0, 0, 0, 8) };
        var fields = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0), BackColor = Theme.Panel,
        };
        fields.Controls.AddRange(
        [
            Pair("Batch", _batchBox, 200), Pair("Product", _productBox, 260), Pair("Result", _resultBox, 160),
            Pair("Reason", _reasonBox, 200), Bound(_fromEnabled, _fromPicker), Bound(_toEnabled, _toPicker),
            Pair("Exact barcode", _barcodeBox, 230), Pair("Page size", _pageSizeBox, 110),
        ]);
        filters.Add(FitRows(fields));
        ((DarkButton)_searchButton).Kind = ButtonKind.Primary;
        filters.Add(FitRows(PageKit.Buttons(_searchButton, _refreshButton, Pair("Template", _templateBox, 240), _exportButton, _cancelExportButton)));
        filters.Add(PageKit.HideWhenEmpty(_exportPermissionLabel));
        filters.Add(_exportFiltersLabel);
        filters.Add(PageKit.HideWhenEmpty(_csvNotice));
        // The scope, column and export notes are not shown: the rows get the height (the Factory column shows the scope).

        var top = new PageColumn(scroll: false) { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16, 0, 16, 0) };
        top.Add(_settingLabel);
        top.Add(filters);
        top.Add(_stateLabel);
        top.Add(PageKit.HideWhenEmpty(_exportStateLabel));
        top.Finish(); // laid out once, now (PageColumn); the extra auto-sized row is empty and takes no height

        var list = new Card("Recorded scans");
        // The line above the list already counts the scans and says newest first.
        list.Header.Visible = false;
        var body = new Panel { BackColor = Theme.Panel };
        var more = new MessageStack { Dock = DockStyle.Bottom, BackColor = Theme.Panel, Padding = new Padding(8, 6, 8, 4) };
        _moreButton.Margin = new Padding(0, 0, 0, 4);
        more.Add(_moreButton);
        _list.Dock = DockStyle.Fill;
        body.Controls.Add(ColumnPages.Wrap(_list, 5, 10, 11, 12, 3, 4));
        body.Controls.Add(more);
        list.SetBody(body);
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 4, 16, 12), BackColor = Theme.Bg, MinimumSize = new Size(0, 160) };
        list.Dock = DockStyle.Fill;
        listHost.Controls.Add(list);

        // The list takes what the filters leave, never less than 300 px (96 dpi): below that the page scrolls.
        top.Dock = DockStyle.None;
        listHost.Dock = DockStyle.None;
        Controls.Add(new TopAndFill(top, listHost, 300));
        Controls.Add(new PageHeader("History", new Label { AutoSize = true, Text = "" }));
        BackColor = Theme.Bg;
    }

    // As wide as the section, as high as its wrapped rows at that width. Auto-sized, a wrapping row was measured before
    // its width was known (one control per line), leaving an empty band that pushed the scans below the window.
    private static FlowLayoutPanel FitRows(FlowLayoutPanel row)
    {
        row.AutoSize = false;
        row.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        row.SizeChanged += (_, _) =>
        {
            var height = row.GetPreferredSize(new Size(Math.Max(1, row.Width), 0)).Height;
            if (row.Height != height)
            {
                row.Height = height;
            }
        };
        return row;
    }

    private sealed record TemplateChoice(Guid? Id, string Name, string Format, int Offset = 0, int Version = 0)
    {
        public string Description => Id is null ? "Standard (" + SiteTime.Label + ", xlsx)"
            : $"{Name} (v{Version}, UTC{(Offset >= 0 ? '+' : '-')}{Math.Abs(Offset) / 60:00}:{Math.Abs(Offset) % 60:00}, {Format})";
        public override string ToString() => Name;
    }
}
