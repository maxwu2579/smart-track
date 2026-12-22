using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// The operator's Production Console (R2.1 layout): run context, the manual Batch lock, Start and Stop,
/// the latest result, the Camera, recent results, session counters, live results and Reject warnings.
/// The FakeCamera and FakePLC controls are on <see cref="TestBench"/>, shown on its own page.
///
/// Presentation only. What may be selected, locked, started or scanned is asked of
/// <see cref="ProductionConsole"/>; a scan goes through its one scan flow. Nothing here decides a result,
/// compares a measurement or starts a dispatch: every status, reason and limit shown comes from ClientCore
/// and the backend's answer.
/// </summary>
public sealed class ProductionConsoleView : OperatorView
{
    private const int MaxResultRows = 200;

    private readonly FakeScanApiClient _api;
    private readonly ProductionConsole _console;
    private readonly AuditReporter? _audit;
    private readonly SmartTrack.ClientCore.Machine.MachineMonitor? _machine;
    private readonly SmartTrack.ClientCore.Machine.MachineRecipeStore? _recipes;
    private bool _offeringRecipe;
    private readonly SapApiClient? _sap;
    private long _sapGeneration;
    // SAP code, DN and customer of the selected Product (Leschaco); shown only when the Product code is a SAP code.
    private readonly Label _sapLine = new()
    {
        AutoSize = false, AutoEllipsis = true, Height = 22, Width = 120,
        Font = Theme.Body(9.5f), ForeColor = Theme.Ink2,
        Margin = new Padding(0, 2, 0, 0),
        Visible = false,
    };
    private readonly NoteLabel _exportWarning = new() { Visible = false, Tone = Tone.Warn };
    private readonly FixedFieldEditor _fixedFields;
    private readonly ToolTip _productDetailsTip = new();
    private (Guid? Product, Guid? Batch) _detailsContext;
    private bool _detailsContextKnown;
    private long _detailsGeneration;
    private long _scannerLookupGeneration;
    private readonly FakeCamera _camera;
    private readonly FakePlc _plc;
    private readonly RejectWarningsList _warnings;
    private readonly BackendLink _link;
    private readonly CameraFeed _feed;
    private readonly ImageArchive? _archive;
    private readonly string _imageNumberField = "Img";
    private readonly bool _enabled;
    private readonly Microsoft.Extensions.Logging.ILogger<ProductionConsoleView>? _logger;
    private bool _rendering;

    // Rows of real-Camera scans still being processed, by event ID. UI thread only.
    private readonly Dictionary<Guid, ListViewItem> _cameraRows = [];

    // Phase 2: the Reject device, from the validated configuration (fixed while the client runs).
    private readonly PlcStatusView _plcStatus;
    private readonly IRejectDriver _rejectDriver;
    private readonly RejectInterlock _interlock;
    // While the interlock is latched: whether a PLC call or its clean-up still runs (no event tells; read only).
    private readonly System.Windows.Forms.Timer _interlockPoll = new() { Interval = 500 };
    private string _interlockShown = "";

    // --- run context (left) ------------------------------------------------------------------
    private readonly Label _runState = Lbl(12.5f, Theme.Ink, bold: true);
    private readonly Label _runSession = Lbl(9f, Theme.Ink3);
    private readonly Label _factoryLabel = Lbl(9f, Theme.Ink3);
    private readonly DarkCombo _productBox = new();
    private readonly DarkCombo _batchBox = new();
    private readonly Label _productText = Lbl(12f, Theme.Ink, bold: true);
    private readonly Label _productDetails = new()
    {
        AutoSize = false,
        AutoEllipsis = true,
        Font = Theme.Body(9.5f),
        ForeColor = Theme.Ink2,
        Height = 22,
        Width = 120,
        Margin = new Padding(0, 2, 0, 2),
        Visible = false,
    };
    private Control? _batchGroup;
    private readonly Label _minScore = Lbl(18f, Theme.Ink, bold: true);
    private readonly Label _expectedCount = Lbl(18f, Theme.Ink, bold: true);
    private readonly Label _limitsVersion = Lbl(8.5f, Theme.Ink3, body: true);
    private readonly NoteLabel _limitsMessage = new();
    private readonly TableLayoutPanel _limitTiles = new();
    private readonly DarkButton _refreshLimitsButton = new("Refresh", ButtonKind.Neutral, 9f);
    private readonly DarkButton _lockButton = new("LOCK", ButtonKind.Neutral, 11f);
    private readonly DarkButton _startButton = new("START", ButtonKind.Start, 15f);
    private readonly DarkButton _stopButton = new("STOP", ButtonKind.Stop, 15f);
    private readonly NoteLabel _blockerLabel = new();
    private readonly NoteLabel _contextFeedback = new();
    private readonly NoteLabel _plcPreparationLabel = new() { Visible = false };

    // --- centre ---------------------------------------------------------------------------------
    private readonly Panel _alertBar = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8), Visible = false };
    private readonly Chip _alertCountChip = new(9f);
    private readonly Label _alertSummaryText = new()
    {
        AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        Font = Theme.Head(10f, FontStyle.Bold), Margin = new Padding(6, 0, 8, 0), UseMnemonic = false,
    };
    private readonly DarkButton _alertDetailsButton = new("View warnings (0)", ButtonKind.Warn, 9.5f) { AutoSize = true, TouchHeight = 44 };
    private readonly Panel _stageHost = new() { Dock = DockStyle.Fill, Margin = new Padding(0), BackColor = Theme.Bg };
    private Control? _stageContent;
    private readonly Panel _alertOverlay = new() { Dock = DockStyle.Fill, Visible = false, BackColor = Theme.Panel, Padding = new Padding(1) };
    private readonly Panel _alertOverlayScroll = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Panel, Padding = new Padding(10, 10, 10, 4) };
    private readonly FlowLayoutPanel _alerts = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, Margin = new Padding(0), Padding = new Padding(0), BackColor = Theme.Panel,
    };
    private readonly DarkButton _alertOverlayClose = new("Close", ButtonKind.Primary, 9.5f) { AutoSize = true, TouchHeight = 44 };
    private Tone _alertBarTone = Tone.Warn;
    private bool _alertOverlayOpen;
    private readonly Alert _interlockAlert = new(Tone.Bad);
    private readonly Alert _backendAlert = new(Tone.Bad);
    private readonly Alert _cameraAlert = new(Tone.Bad);
    private readonly Alert _plcAlert = new(Tone.Warn);
    private readonly Alert _plcOpenAlert = new(Tone.Warn);
    private readonly Alert _limitsAlert = new(Tone.Warn);
    private readonly Alert _dnAlert = new(Tone.Warn);
    private readonly DarkButton _dnAlertOk = new("OK", ButtonKind.Primary, 9.5f) { AutoSize = true, TouchHeight = 44 };
    // The DN shown for the selected SAP Product, checked again every 15 s: a new picklist file changes it while production runs.
    private readonly System.Windows.Forms.Timer _dnPoll = new() { Interval = 15000 };
    private (Guid ProductId, string? Dn, string? Customer)? _shownDn;
    private Guid? _dnAlertProductId;
    private bool _dnChecking;
    private readonly DarkButton _resumeButton = new("Resume Reject output...", ButtonKind.Warn, 9.5f) { AutoSize = true, TouchHeight = 44, Visible = false };

    private readonly Card _resultCard = new("Latest result");
    // Fixed summary (result word and dispatch state, never scrolled away) above the scrolling detail.
    private readonly TableLayoutPanel _resultSummary = Column();
    private readonly TableLayoutPanel _resultBody = Column();
    private float _headlinePoints = 34f;
    private readonly Panel _resultBar = new() { Dock = DockStyle.Top, Height = 6, BackColor = Theme.Hex(0x334155) };
    private readonly Label _resultWord = Lbl(34f, Theme.Ink3, bold: true);
    private readonly Label _resultBarcode = new() { AutoSize = true, Font = Theme.Mono(17f, FontStyle.Bold), ForeColor = Theme.Ink, Margin = new Padding(0, 2, 0, 2) };
    private readonly Label _resultContext = Lbl(9f, Theme.Ink2, body: true);
    private readonly FlowLayoutPanel _resultLines = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        Margin = new Padding(0), Anchor = AnchorStyles.Left | AnchorStyles.Right,
    };
    private readonly FlowLayoutPanel _dispatchRow = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        Margin = new Padding(0, 4, 0, 0), Anchor = AnchorStyles.Left | AnchorStyles.Right,
    };
    private readonly Chip _dispatchChip = new();
    private readonly Label _dispatchText = Lbl(9.5f, Theme.Ink2, body: true);
    private readonly Label _historyLine = Lbl(9f, Theme.Ink3, body: true);
    private readonly TableLayoutPanel _valueTiles = new();
    private readonly Label _scoreValue = Lbl(16f, Theme.Ink, bold: true);
    private readonly Label _scoreCaption = Lbl(8.5f, Theme.Ink3, bold: true);
    private readonly Label _countValue = Lbl(16f, Theme.Ink, bold: true);
    private readonly Label _countCaption = Lbl(8.5f, Theme.Ink3, bold: true);

    private readonly Card _cameraCard = new("Camera");
    private readonly NoteLabel _ocrLinkNote = new() { Margin = new Padding(0) };
    private readonly Label _cameraLabel = Lbl(9f, Theme.Ink2, body: true);
    private readonly Control _preview = new PreviewPlaceholder() { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
    private readonly Label _ocrLast = new() { AutoSize = true, Font = Theme.Mono(10f), ForeColor = Theme.Ink, Margin = new Padding(0, 2, 0, 0) };

    private readonly Card _stripCard = new("Recent results · oldest → newest");
    private readonly ResultStrip _strip = new() { Dock = DockStyle.Fill, Margin = new Padding(12, 6, 12, 10) };
    private int _stripSession = -1;
    private readonly CounterCard _passCard = new("PASS", Theme.Pass, "not rejected");
    private readonly CounterCard _redCard = new("RED", Theme.Red, "Reject requested");
    private readonly CounterCard _noReadCard = new("NO_READ", Theme.Amber, "empty OCR · not rejected");
    private readonly CounterCard _faultCard = new("FAULT", Theme.Fault, "refused · invalid frame · link lost");
    private readonly CounterCard _unconfirmedCard = new("UNCONFIRMED", Theme.Unconfirmed, "not known if recorded");

    // --- right: live results and Reject warnings -----------------------------------------------
    private readonly DarkButton _liveTab = new("LIVE RESULTS", ButtonKind.Nav, 9.5f);
    private readonly DarkButton _warningsTab = new("REJECT WARNINGS", ButtonKind.Nav, 9.5f);
    private readonly DarkList _resultsList = new() { Dock = DockStyle.Fill };
    private readonly Panel _warningsPanel = new() { Dock = DockStyle.Fill, BackColor = Theme.Panel, Visible = false };
    // Live results: the list, with its row count and CLEAR above it (the list only; History, the counters and the
    // Reject warnings are never cleared from here).
    private readonly Panel _resultsPanel = new() { Dock = DockStyle.Fill, BackColor = Theme.Panel };
    private readonly Label _resultsInfo = Lbl(9f, Theme.Ink2, body: true, text: "0 rows · UTC");
    private readonly DarkButton _detailsButton = new("DETAILS", ButtonKind.Primary, 9f) { AutoSize = true, TouchHeight = 44, Enabled = false };
    private readonly DarkButton _clearResultsButton = new("CLEAR", ButtonKind.Neutral, 9f);
    private readonly DarkList _warningsList = new() { Dock = DockStyle.Fill };
    private readonly Label _warningsLabel = Lbl(9f, Theme.Ink2, body: true);
    private readonly DarkButton _refreshButton = new("Refresh", ButtonKind.Neutral, 9f);
    private readonly DarkButton _loadMoreButton = new("Load More", ButtonKind.Neutral, 9f);
    private readonly DarkButton _warningDetailsButton = new("DETAILS", ButtonKind.Primary, 9f) { AutoSize = true, TouchHeight = 44, Enabled = false };

    // --- Test Bench (FakeCamera / FakePLC; hosted on its own page) --------------------------------
    private readonly TextBox _barcodeBox = Input("SYN-0001", mono: true);
    private readonly TextBox _scoreBox = Input("90");
    private readonly TextBox _countBox = Input("12");
    private readonly DarkButton _scanButton = new("Emit Scan", ButtonKind.Primary, 10f);
    // Phase 1.1G-M1: a synthetic Camera line, parsed as a real one would be.
    private readonly TextBox _lineBox = Input("OCR=SYN-LINE-0001;Score=90;Count=12;SAP=00114503;Model=100 Plus", mono: true);
    private readonly DarkButton _lineButton = new("Emit Camera line", ButtonKind.Neutral, 10f);
    private readonly DarkButton _disconnectButton = new("Input Fault: disconnect", ButtonKind.Neutral, 10f);
    private readonly DarkButton _malformedButton = new("Input Fault: malformed", ButtonKind.Neutral, 10f);
    private readonly NoteLabel _feedbackLabel = new() { Text = "Emit Scan is available while production is running." };
    private readonly DarkCombo _plcBox = new();
    private readonly NumericUpDown _plcDelayBox = new()
    {
        Minimum = 0, Maximum = 10000, Increment = 250, BackColor = Theme.Well, ForeColor = Theme.Ink, Font = Theme.Head(11f),
        BorderStyle = BorderStyle.FixedSingle, Width = 160,
    };
    private readonly Label _plcModeLabel = Lbl(9.5f, Theme.Ink, body: true);
    private readonly Label _plcSignalLabel = Lbl(9f, Theme.Ink2, body: true);
    private readonly Panel _fakePlcBody = new() { Dock = DockStyle.Top, AutoSize = true, BackColor = Theme.Panel };
    private readonly Label _fakePlcHidden = Lbl(9.5f, Theme.Ink2, body: true);

    // --- status read here and shown by the window's status rail ------------------------------------
    private HistorySettingResponse? _historySetting;
    private bool _historyRead;
    private string _historyMessage = "";
    private string _lastFault = "";

    public ProductionConsoleView(
        FakeScanApiClient api,
        ProductionConsole console,
        FixedFieldEditor fixedFields,
        FakeCamera camera,
        FakePlc plc,
        RejectWarningsList warnings,
        BackendLink link,
        IOptions<ClientOptions> options,
        CameraFeed feed,
        IOptions<PlcOptions> plcOptions,
        IMxComponentSessionFactory mxComponent,
        IRejectDriver rejectDriver,
        RejectInterlock interlock,
        IOptions<CameraOptions>? cameraOptions = null,
        Microsoft.Extensions.Logging.ILogger<ProductionConsoleView>? logger = null,
        AuditReporter? audit = null,
        SapApiClient? sap = null,
        SmartTrack.ClientCore.Machine.MachineMonitor? machine = null,
        SmartTrack.ClientCore.Machine.MachineRecipeStore? recipes = null,
        ImageArchive? archive = null)
    {
        _archive = archive;
        _recipes = recipes;
        _sap = sap;
        _machine = machine;
        _rejectDriver = rejectDriver;
        _interlock = interlock;
        _api = api;
        _console = console;
        _audit = audit;
        _fixedFields = fixedFields;
        _camera = camera;
        _plc = plc;
        _warnings = warnings;
        _link = link;
        _feed = feed;
        _plcStatus = PlcStatusView.Describe(plcOptions.Value, mxComponent);
        _enabled = options.Value.BusinessApiEnabled;
        _logger = logger;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;

        // Four columns fitted to the panel width (zero horizontal scrolling); full record opens in Scan details (Q3: 1).
        _resultsList.Columns.Add("Time", 76);
        _resultsList.Columns.Add("Barcode", 136);
        _resultsList.Columns.Add("Status", 88);
        _resultsList.Columns.Add("Reject", 120);
        _resultsList.Resize += (_, _) => FitResultColumns();
        _resultsList.ClientSizeChanged += (_, _) => FitResultColumns();
        _resultsList.HandleCreated += (_, _) => FitResultColumns();
        Theme.DarkScrollBars(_resultsList);
        // Four columns fitted to the panel (no horizontal scrolling); the state, the dispatch times and the source
        // event ID are in the details (double-click, Enter or DETAILS).
        _warningsList.Columns.Add("Time (UTC)", 120);
        _warningsList.Columns.Add("Barcode", 130);
        _warningsList.Columns.Add("Reason", 130);
        _warningsList.Columns.Add("Warning", 150);
        ScaleColumnsOf(_warningsList);
        _warningsList.Resize += (_, _) => FitWarningColumns();
        _warningsList.ClientSizeChanged += (_, _) => FitWarningColumns();
        _warningsList.HandleCreated += (_, _) => FitWarningColumns();
        Theme.DarkScrollBars(_warningsList);

        var previewFolder = cameraOptions?.Value.ImagePreview.Folder ?? "";
        _imageNumberField = cameraOptions?.Value.ImagePreview.NumberField is { Length: > 0 } field ? field : "Img";
        if (previewFolder.Length > 0)
        {
            _preview = new FolderPreviewPanel(previewFolder, options.Value.StateDirectory.Length > 0
                ? options.Value.StateDirectory : ProfileSaveGuard.DefaultDirectory, cameraOptions?.Value.ImagePreview, logger, archive);
        }
        SuspendLayout();
        BuildLayout();
        TestBench = BuildTestBench();
        UseDesignScale();
        ResumeLayout(false);

        _plcBox.Items.AddRange(["Success", "Failure", "Timeout (outcome unknown)"]);
        _plcBox.SelectedIndex = 0;
        _barcodeBox.AccessibleName = "Barcode / OCR";
        _scoreBox.AccessibleName = "Camera Score";
        _countBox.AccessibleName = "Camera Count";
        _lineBox.AccessibleName = "Camera line";
        _plcBox.AccessibleName = "FakePLC outcome";
        _plcDelayBox.AccessibleName = "FakePLC delay (ms)";
        _resultsList.AccessibleName = "Live results";
        _warningsList.AccessibleName = "Reject warnings";
        _resultWord.AccessibleName = "Latest result";
        _plcBox.SelectedIndexChanged += (_, _) => _plc.Behaviour = (FakePlcBehaviour)_plcBox.SelectedIndex;
        _plcDelayBox.ValueChanged += (_, _) => _plc.Delay = TimeSpan.FromMilliseconds((double)_plcDelayBox.Value);
        _productBox.SelectedIndexChanged += async (_, _) => await ProductChosenAsync();
        _batchBox.SelectedIndexChanged += (_, _) => BatchChosen();
        _refreshLimitsButton.Click += async (_, _) => await RefreshLimitsAsync();
        _lockButton.Click += (_, _) => LockOrUnlock();
        _startButton.Click += async (_, _) => await StartProductionAsync();
        _stopButton.Click += async (_, _) => await StopProductionAsync();
        _scanButton.Click += async (_, _) => await EmitScanAsync();
        _lineButton.Click += async (_, _) => await EmitCameraLineAsync();
        _disconnectButton.Click += (_, _) => EmitFault(InputFaultKind.Disconnected);
        _malformedButton.Click += (_, _) => EmitFault(InputFaultKind.MalformedMessage);
        _refreshButton.Click += async (_, _) => await RefreshStatusAsync();
        _loadMoreButton.Click += async (_, _) => await ReadWarningsAsync(_warnings.LoadMoreAsync);
        _liveTab.Click += (_, _) => ShowTab(warnings: false);
        _warningsTab.Click += (_, _) => ShowTab(warnings: true);
        _resultsList.ItemActivate += (_, _) => ShowDetails();
        _resultsList.SelectedIndexChanged += (_, _) => UpdateDetailsButton();
        _warningsList.SelectedIndexChanged += (_, _) => _warningDetailsButton.Enabled = _warningsList.SelectedItems.Count > 0;
        _warningsList.ItemActivate += (_, _) => ShowWarningDetails();
        _warningDetailsButton.Click += (_, _) => ShowWarningDetails();
        _detailsButton.Click += (_, _) => ShowDetails();
        _clearResultsButton.Click += (_, _) => ClearResults();
        _resumeButton.Click += (_, _) => ResumeRejectOutput();
        _alertSummaryText.SizeChanged += (_, _) => FitAlertTitles();
        _alertDetailsButton.Click += (_, _) => SetAlertOverlayOpen(!_alertOverlayOpen);
        _alertOverlayClose.Click += (_, _) => SetAlertOverlayOpen(false);
        foreach (var alert in AllAlerts())
        {
            alert.Changed += (_, _) => UpdateAlertSummary();
        }
        _interlockPoll.Tick += (_, _) => ShowInterlock();
        _dnAlert.Controls.Add(_dnAlertOk, 1, 0);
        _dnAlert.SetRowSpan(_dnAlertOk, 2);
        _dnAlertOk.Margin = new Padding(8, 0, 0, 0);
        _dnAlertOk.Click += (_, _) => _dnAlert.Set("DN CHANGED", null);
        _dnPoll.Tick += async (_, _) => await CheckDnAsync();
        _dnPoll.Start();
        _console.Changed += Console_Changed;
        _console.BatchUnlocked += Console_BatchUnlocked;
        _fixedFields.Changed += FixedFields_Changed;
        _link.Changed += Link_Changed;
        // One subscription each, for the life of this view (removed in OnClosing).
        _feed.StatusChanged += Feed_StatusChanged;
        _feed.ScanEmitted += Feed_ScanEmitted;
        _feed.ScanProcessed += Feed_ScanProcessed;
        _feed.FaultReceived += Feed_FaultReceived;
        _interlock.Changed += Interlock_Changed;
        ShowTab(warnings: false);
        ShowCameraStatus(_feed.Status);
        ShowPlcStatus();
        ShowBackend();
        ShowLatest(null);
        Render();
    }

    /// <summary>Raised on the UI thread when what the status rail shows from here changed.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Requests the Product Profiles page for an unknown scanner code.</summary>
    public event EventHandler<string>? CreateProductRequested;

    /// <summary>The FakeCamera and FakePLC controls (Maintenance and Test). Hosted on its own page by the window.</summary>
    public Control TestBench { get; }

    /// <summary>Scanner input is accepted only after the Factory data is available for this Console.</summary>
    public bool ScannerInputAvailable => _enabled
        && !IsDisposed
        && !Disposing
        && _console.FactoriesLoaded
        && _console.Factory is not null;

    /// <summary>The History setting as last read: ON, OFF or UNKNOWN (UNKNOWN is not OFF).</summary>
    public string HistoryText => _historyRead ? HistoryNotice.StateText(_historySetting) : "History: not read yet";

    /// <summary>True ON, false OFF, null not known.</summary>
    public bool? HistoryEnabled => _historySetting?.Enabled;

    public string HistoryDetail => _historyRead ? $"{HistoryNotice.NoticeText(_historySetting)} {_historyMessage}".Trim() : "";

    /// <summary>The last communication or input fault shown here, with its time; empty when none.</summary>
    public string LastFault => _lastFault;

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
        _console.BatchUnlocked -= Console_BatchUnlocked;
        _sapGeneration++;
        _fixedFields.Changed -= FixedFields_Changed;
        _detailsGeneration++;
        _scannerLookupGeneration++;
        _productDetailsTip.Dispose();
        _link.Changed -= Link_Changed;
        _feed.StatusChanged -= Feed_StatusChanged;
        _feed.ScanEmitted -= Feed_ScanEmitted;
        _feed.ScanProcessed -= Feed_ScanProcessed;
        _feed.FaultReceived -= Feed_FaultReceived;
        _interlock.Changed -= Interlock_Changed;
        _interlockPoll.Stop();
        _interlockPoll.Dispose();
        _dnPoll.Stop();
        _dnPoll.Dispose();
        if (_preview is FolderPreviewPanel preview)
        {
            preview.Dispose();
        }
        // The connection itself is closed by the host disposing the CameraFeed at exit.
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        ApplyColumns();
        base.OnLayout(e);
    }


    private void Console_Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        Render();
        RefreshDetailsForContext();
    });

    private void FixedFields_Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        _ = ReadProductDetailsAsync();
    });

    private void RefreshDetailsForContext()
    {
        var context = (_console.Product?.Id, _console.Batch?.Id);
        if (!_detailsContextKnown || _detailsContext != context)
        {
            _detailsContext = context;
            _detailsContextKnown = true;
            _ = ReadProductDetailsAsync();
        }
    }

    private async Task ReadProductDetailsAsync()
    {
        var productId = _console.Product?.Id;
        var batchId = _console.Batch?.Id;
        _detailsContext = (productId, batchId);
        _detailsContextKnown = true;
        var generation = ++_detailsGeneration;
        ShowProductDetails("");
        _ = ReadSapInfoAsync();
        if (productId is null)
        {
            return;
        }

        try
        {
            await GuardedAsync(async token =>
            {
                var result = await _fixedFields.EffectiveAsync(productId.Value, batchId, token);
                if (IsDisposed || Disposing || generation != _detailsGeneration
                    || _console.Product?.Id != productId || _console.Batch?.Id != batchId)
                {
                    return;
                }

                if (!result.IsConfirmed || result.Value is null)
                {
                    _logger?.LogWarning("Could not read effective Product details.");
                    return;
                }

                ShowProductDetails(ProductDetails.FormatEffective(result.Value.Items));
            });
        }
        catch (Exception) when (!IsDisposed && !Disposing)
        {
            if (generation == _detailsGeneration && _console.Product?.Id == productId && _console.Batch?.Id == batchId)
            {
                _logger?.LogWarning("Could not read effective Product details.");
            }
        }
    }

    /// <summary>
    /// Leschaco: the SAP code of the selected Product, its DN and customer (copied into every scan record), and an
    /// automatic export failure. A missing DN does not stop production; it is shown so the operator notices.
    /// </summary>
    private async Task ReadSapInfoAsync()
    {
        var product = _console.Product;
        var factoryId = _console.Factory?.Id;
        var generation = ++_sapGeneration;
        _shownDn = null;
        if (_dnAlert.IsActive && _dnAlertProductId != product?.Id)
        {
            _dnAlert.Set("DN CHANGED", null); // about another Product
        }

        _sapLine.Text = "";
        _sapLine.Visible = false;
        _productDetailsTip.SetToolTip(_sapLine, null);
        _exportWarning.Visible = false;
        if (_sap is null || product is null || factoryId is null || !CartonBarcode.IsSapCode(product.Code))
        {
            return;
        }

        try
        {
            await GuardedAsync(async token =>
            {
                var mapping = await _sap.LookupAsync(factoryId.Value, product.Code, token);
                var export = await _sap.ExportStatusAsync(factoryId.Value, token);
                if (IsDisposed || Disposing || generation != _sapGeneration || _console.Product?.Id != product.Id)
                {
                    return;
                }

                ShowSapLine(product, mapping.Ok, mapping.Value);
                _shownDn = mapping.Ok ? (product.Id, mapping.Value?.DnNumber, mapping.Value?.Customer) : null;
                if (export.Ok && export.Value is { Enabled: true, LastError: { Length: > 0 } error })
                {
                    _exportWarning.Text = $"Automatic export failed: {SapPresentation.ErrorText(error)}. Production is not affected.";
                    _exportWarning.Visible = true;
                }
                UpdateRunMessagesVisibility();
            });
        }
        catch (Exception) when (!IsDisposed && !Disposing)
        {
            if (generation == _sapGeneration && _console.Product?.Id == product.Id)
            {
                _sapLine.Text = "DN not read";
                _sapLine.Visible = true;
                _sapLine.ForeColor = Theme.Tone(Tone.Warn).Fore;
                _productDetailsTip.SetToolTip(_sapLine,
                    $"SAP {product.Code}\nDN not read\nCustomer —\nCarton extra {_console.CartonExtra ?? "—"}");
            }
            _logger?.LogWarning("Could not read the SAP mapping of the selected Product.");
        }
    }

    private void ShowSapLine(ProductResponse product, bool read, SapMapping? mapping)
    {
        _sapLine.ForeColor = read && mapping is not null ? Theme.Ink2 : Theme.Tone(Tone.Warn).Fore;
        _sapLine.Text = !read ? "DN not read"
            : mapping is { } found ? $"DN {found.DnNumber} · {found.Customer}"
            : "NO DN — recorded without DN";
        _sapLine.Visible = _sapLine.Text.Length > 0;
        _productDetailsTip.SetToolTip(_sapLine,
            $"SAP {product.Code}\nDN {mapping?.DnNumber ?? "—"}\nCustomer {mapping?.Customer ?? "—"}\nCarton extra {_console.CartonExtra ?? "—"}");
    }

    /// <summary>
    /// Reads the selected SAP Product's mapping again; when its DN or customer is no longer the one shown, shows the new
    /// one and the DN CHANGED notice (until OK). The scans already carry the new DN: the backend copies it at each scan.
    /// </summary>
    private async Task CheckDnAsync()
    {
        var product = _console.Product;
        var factoryId = _console.Factory?.Id;
        if (_dnChecking || _sap is null || IsDisposed || Disposing || product is null || factoryId is null
            || _shownDn is not { } shown || shown.ProductId != product.Id)
        {
            return;
        }

        _dnChecking = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var mapping = await _sap.LookupAsync(factoryId.Value, product.Code, timeout.Token);
            if (!mapping.Ok || IsDisposed || Disposing || _console.Product?.Id != product.Id || _shownDn != shown)
            {
                return;
            }

            var text = DnChangeNotice.Describe(shown.Dn, shown.Customer, mapping.Value?.DnNumber, mapping.Value?.Customer, DateTimeOffset.Now);
            if (text is null)
            {
                return;
            }

            _logger?.LogInformation("The SAP mapping of the selected Product changed: DN {OldDn} -> {NewDn}.",
                shown.Dn ?? "none", mapping.Value?.DnNumber ?? "none");
            _shownDn = (product.Id, mapping.Value?.DnNumber, mapping.Value?.Customer);
            ShowSapLine(product, true, mapping.Value);
            _dnAlertProductId = product.Id;
            _dnAlert.Set("DN CHANGED", text);
        }
        catch (Exception) when (!IsDisposed && !Disposing)
        {
            // Not read this time (backend busy or away): the next check tries again; the backend alert reports an outage.
        }
        finally
        {
            _dnChecking = false;
        }
    }

    /// <summary>Unlocking a Batch queues its automatic export (when the Factory exports on unlock). Never blocks.</summary>
    private void Console_BatchUnlocked(object? sender, (Guid FactoryId, Guid BatchId) unlocked)
    {
        if (_sap is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _sap.RequestExportAsync(unlocked.FactoryId, unlocked.BatchId);
                _logger?.LogInformation("Batch export request on unlock. Ok={Ok} Queued={Queued}", result.Ok, result.Ok && result.Value);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Batch export request on unlock failed: {Type}", ex.GetType().Name);
            }
        });
    }

    private void ShowProductDetails(string text)
    {
        _productDetails.Text = text;
        _productDetails.Visible = text.Length > 0;
        _productDetailsTip.SetToolTip(_productDetails, text);
    }

    protected override void RenderNow()
    {
        Render();
        RefreshDetailsForContext();
        ShowBackend();
        ShowInterlock();
    }

    private void Link_Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        if (_link.LastFault is { } fault)
        {
            SetLastFault($"{fault.At.ToLocalTime():HH:mm:ss} {fault.Message}");
        }

        ShowBackend();
    });

    private void SetLastFault(string text)
    {
        _lastFault = text;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    // --- active context -------------------------------------------------------

    private void Render()
    {
        _rendering = true;
        try
        {
            var factory = _console.Factory;
            _factoryLabel.Text = factory is null ? "Factory: none selected (top bar)" : $"Factory {factory.Code} · {factory.Name}";
            Fill(_productBox, _console.Products.Select(p => new Choice(p.Id, $"{p.Code} · {p.Name}")), _console.Product?.Id);
            Fill(_batchBox, _console.Batches.Select(b => new Choice(b.Id, b.Code)), _console.Batch?.Id);
            _productBox.Enabled = _enabled && _console.CanChangeProduct && factory is not null;
            _batchBox.Enabled = _enabled && _console.CanChangeBatch && factory is not null;
            _productBox.AccessibleName = "Product";
            _batchBox.AccessibleName = "Batch";
            // Locked or running, the selection cannot change: the Product as text, the Batch on the LOCKED button.
            var fixedContext = _console.IsBatchLocked || _console.IsRunning || _console.IsStarting;
            if (_productBox.Parent is { } productHolder)
            {
                productHolder.Visible = !fixedContext;
            }

            _productText.Text = _console.Product?.Code ?? "";
            _productText.Visible = fixedContext;
            if (_batchGroup is not null)
            {
                _batchGroup.Visible = !_console.IsBatchLocked;
            }

            var profile = _console.Profile;
            var loaded = _console.ProfileState == ProfileState.Loaded && profile is not null;
            _limitTiles.Visible = loaded;
            _limitsVersion.Visible = loaded;
            _limitsMessage.Visible = !loaded;
            if (loaded)
            {
                _minScore.Text = profile!.MinCameraScore.ToString(CultureInfo.InvariantCulture);
                _expectedCount.Text = profile.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture);
                _limitsVersion.Text = $"v{profile.VersionNumber}";
            }
            else
            {
                (_limitsMessage.Text, _limitsMessage.Tone) = _console.ProfileState switch
                {
                    ProfileState.None => ("Limits: select a Product.", Tone.Neutral),
                    ProfileState.Loading => ("Limits: reading from the backend...", Tone.Neutral),
                    ProfileState.NotConfigured => ("NO BARCODE PROFILE: this Product has no limits. Production cannot start.", Tone.Bad),
                    _ => ($"Limits NOT CONFIRMED. {_console.ProfileMessage}", Tone.Bad),
                };
            }

            _refreshLimitsButton.Enabled = _enabled && _console.Product is not null;

            var locked = _console.IsBatchLocked;
            _lockButton.Text = locked
                ? (_console.CanUnlockBatch ? $"LOCKED · {_console.Batch?.Code}{Environment.NewLine}Unlock..." : $"LOCKED · {_console.Batch?.Code}")
                : "LOCK";
            _lockButton.Kind = locked ? ButtonKind.Primary : ButtonKind.Neutral;
            _lockButton.Enabled = _enabled && (locked ? _console.CanUnlockBatch : _console.CanLockBatch);
            _lockButton.AccessibleDescription = locked ? "The Batch selection is locked in this window only." : "Start never locks the Batch.";
            _resultsTip.SetToolTip(_lockButton, _lockButton.Enabled
                ? (locked ? "Unlock the Batch selection" : "Lock the selected Batch")
                : (locked ? "Stop production before unlocking the Batch." : "Select a Product and Batch first."));

            var running = _console.IsRunning;
            _runState.Text = running ? "● PRODUCTION RUNNING" : _console.IsStarting ? "● STARTING..." : "● NOT RUNNING";
            _runState.ForeColor = running ? Theme.Pass : _console.IsStarting ? Theme.Amber : Theme.Ink3;
            _runSession.Text = _console.Session == 0 ? "No session yet" : $"Session {_console.Session}{(running ? "" : " · stopped")}";
            // The Camera source can block Start too (SICK TCP selected without approval, unreadable settings).
            var blocker = _console.StartBlocker ?? (running || _console.IsStarting ? null : _feed.StartBlocker);
            _startButton.Enabled = _enabled && blocker is null;
            _stopButton.Enabled = _enabled && running;
            _resultsTip.SetToolTip(_startButton, _startButton.Enabled
                ? "Start production"
                : running ? "Production is already running." : blocker is not null ? $"Start is unavailable: {blocker}" : "Start is unavailable.");
            _resultsTip.SetToolTip(_stopButton, _stopButton.Enabled ? "Stop production" : "Production is not running.");
            // With the real Camera configured, synthetic input is off: no fabricated scan mixes into real production.
            // Only with the FakeCamera as the effective source: never as a stand-in for a real Camera.
            var fakeInput = _enabled && _feed.AllowsFakeInput;
            _scanButton.Enabled = fakeInput && _console.CanEmit;
            _lineButton.Enabled = fakeInput && _console.CanEmit;
            _disconnectButton.Enabled = fakeInput;
            _malformedButton.Enabled = fakeInput;
            var interlockState = _interlock.State;
            var rejectBusy = interlockState.Latched && _rejectDriver is MxComponentRejectDriver { CallInProgress: true };
            _resumeButton.Enabled = _enabled && interlockState.Latched && !rejectBusy;
            if (_feed.UsesRealCamera)
            {
                _feedbackLabel.Text = "FakeCamera is off: the real Camera is configured (Camera:Mode=SickTcp).";
            }
            else if (_feed.RequestsRealCamera)
            {
                _feedbackLabel.Text = "FakeCamera is off: SICK TCP is selected in Camera Settings but cannot be used (see the Camera status).";
            }
            else if (!running && !_console.IsStarting)
            {
                _feedbackLabel.Text = "Emit Scan is available while production is running.";
            }

            var counters = _console.Counters;
            _passCard.Value = counters.Pass;
            _redCard.Value = counters.Red;
            _noReadCard.Value = counters.NoRead;
            _faultCard.Value = counters.Fault;
            _unconfirmedCard.Value = counters.Unconfirmed;
            if (_console.Session != _stripSession && running)
            {
                // A new session: its recent results start empty, like its counters.
                _stripSession = _console.Session;
                _strip.Clear();
            }

            _stripCard.Note = counters.Total == 0 ? "no results in this session"
                : $"{counters.Total} · session {_console.Session}{(running ? "" : " (stopped)")}";
            _limitsAlert.Set("LIMITS DIFFER FROM THOSE SHOWN", _console.LimitsNotice);
            // Show Start blocker on screen when Start is unavailable (touchscreens have no hover);
            // when Ready or Running, give the space back to the stage.
            var showBlocker = !running && (_console.IsStarting || blocker is not null);
            _blockerLabel.Visible = showBlocker;
            _blockerLabel.Text = !showBlocker ? ""
                : _console.IsStarting ? "Verifying the context with the backend..."
                : $"Start is unavailable: {blocker}";
            _blockerLabel.Tone = _console.IsStarting ? Tone.Info : Tone.Bad;
            _contextFeedback.Visible = _contextFeedback.Text.Length > 0 && _contextFeedback.Text != _blockerLabel.Text;
            UpdateRunMessagesVisibility();
            if (_latestShown is null)
            {
                ShowIdleContext();
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private void UpdateRunMessagesVisibility()
    {
        if (_runMessages is not null)
        {
            _runMessages.Visible = _blockerLabel.Visible || _contextFeedback.Visible || _exportWarning.Visible || _plcPreparationLabel.Visible;
        }
    }

    /// <summary>Shows the outcome of an operator action until the next one.</summary>
    private void Say(ConsoleResult result)
    {
        _contextFeedback.Tone = result.Ok ? Tone.Neutral : Tone.Bad;
        _contextFeedback.Text = result.Message;
        Render();
    }

    /// <summary>A success already shows in the run state or the tiles: only a refusal or failure is worded.</summary>
    private void SayIfRefused(ConsoleResult result) => Say(result.Ok ? ConsoleResult.Done() : result);

    /// <summary>Resolves the scanner value against current Product barcodes and codes.</summary>
    public async Task SelectProductFromScannerAsync(string code)
    {
        if (!ScannerInputAvailable)
        {
            return;
        }

        var generation = ++_scannerLookupGeneration;
        var factoryId = _console.Factory?.Id;
        await GuardedAsync(async token =>
        {
            var loaded = false;
            try
            {
                var result = await _fixedFields.LoadAsync(token);
                loaded = result.Ok && _fixedFields.Confirmed && _fixedFields.FactoryId == factoryId;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Product code matching remains available if the fixed fields cannot be read.
            }

            if (IsDisposed || Disposing || generation != _scannerLookupGeneration
                || !ScannerInputAvailable || _console.Factory?.Id != factoryId)
            {
                return;
            }

            if (!loaded)
            {
                _logger?.LogWarning("Scanner Product barcode fields could not be read; matching Product codes only.");
            }

            var match = ProductDetails.MatchScannedCode(code, _console.Products, loaded ? _fixedFields.Fields : []);
            if (match.Kind == ProductBarcodeMatchKind.Conflict)
            {
                _logger?.LogWarning("Scanner Product selection outcome: barcode conflict.");
                Say(ConsoleResult.Refused($"Barcode {code} is set on more than one product. Fix it in Product Profiles."));
                return;
            }

            if (match.Kind == ProductBarcodeMatchKind.NotFound && CartonBarcode.FactoryUsesSapCodes(_console.Products))
            {
                switch (CartonBarcode.Classify(code, out var carton))
                {
                    case ScannedCodeKind.Carton:
                        await SelectCartonAsync(code, carton!);
                        return;
                    case ScannedCodeKind.Ean:
                        _logger?.LogInformation("Scanner Product selection outcome: EAN scanned.");
                        Say(ConsoleResult.Refused(
                            $"Wrong barcode: {code} is the 13-digit EAN product barcode. Scan the long 20-digit carton barcode below the label."));
                        return;
                    case ScannedCodeKind.WrongLength:
                        _logger?.LogInformation("Scanner Product selection outcome: carton barcode length.");
                        Say(ConsoleResult.Refused(
                            $"Wrong barcode: {code.Length} digits scanned. The carton barcode has 20 digits; scan the whole barcode again."));
                        return;
                }
            }

            await SelectResolvedProductAsync(code, match.Product?.Code ?? code);
        });
    }

    /// <summary>
    /// A 20-digit carton barcode (Leschaco): the first 6 digits select the Product by its code (= SAP code), the next 7
    /// are the Batch, created by the backend when missing, then selected and locked; the last 7 are sent with every
    /// scan. Asks before changing a selected Product or a locked Batch; never changes anything while production runs.
    /// </summary>
    private async Task SelectCartonAsync(string scannedCode, CartonCode carton)
    {
        CartonSelectionDecision Decide() => CartonBarcode.Decide(carton, _console.Products, _console.Product, _console.Batch,
            _console.IsRunning, _console.IsStarting, _console.IsBatchLocked);
        var decision = Decide();
        var factoryId = _console.Factory?.Id;
        var currentProduct = _console.Product;
        var batch = _console.Batch;
        var session = _console.Session;
        var generation = _scannerLookupGeneration;
        var confirmed = false;
        switch (decision.Kind)
        {
            case CartonSelectionKind.UnknownSap:
                _logger?.LogInformation("Scanner carton outcome: unknown SAP code.");
                Say(ConsoleResult.Refused(
                    $"Unknown SAP code {carton.SapCode} (carton {scannedCode}). Ask a factory admin to add a product with Product code {carton.SapCode}."));
                return;
            case CartonSelectionKind.AlreadySelected:
                if (batch is not null && _console.CartonExtra != carton.Extra && !_console.IsRunning && !_console.IsStarting)
                {
                    _console.SetCarton(batch.Id, carton.Extra);
                }
                Say(ConsoleResult.Done($"Carton: product {decision.Product!.Code} and batch {carton.BatchCode} are already selected."));
                return;
            case CartonSelectionKind.Running:
                _logger?.LogInformation("Scanner carton outcome: running.");
                Say(ConsoleResult.Refused(
                    $"Carton {carton.SapCode} / {carton.BatchCode} does not match the running product {currentProduct?.Code} / batch {batch?.Code}. Stop production before changing."));
                return;
            case CartonSelectionKind.ConfirmSwitch:
            case CartonSelectionKind.ConfirmUnlockAndSwitch:
                var target = decision.Product!;
                var question = decision.Kind == CartonSelectionKind.ConfirmUnlockAndSwitch
                    ? $"Batch {batch?.Code} is locked to product {currentProduct?.Code}. Scanned carton: product {target.Code}, batch {carton.BatchCode}. Unlock the batch and switch?"
                    : $"Scanned carton: product {target.Code}, batch {carton.BatchCode}. Current product is {currentProduct!.Code}. Switch to {target.Code}?";
                var answer = MessageBox.Show(this, question, "Switch product", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (!ScannerInputAvailable || generation != _scannerLookupGeneration || Decide() != decision
                    || _console.Factory?.Id != factoryId || _console.Product?.Id != currentProduct?.Id
                    || _console.Batch?.Id != batch?.Id || _console.Session != session)
                {
                    _logger?.LogInformation("Scanner carton outcome: console changed.");
                    Say(ConsoleResult.Refused("The console changed while the question was open. Scan again."));
                    return;
                }
                if (answer != DialogResult.Yes)
                {
                    _logger?.LogInformation("Scanner carton outcome: not changed.");
                    Say(ConsoleResult.Done("Product not changed."));
                    return;
                }
                confirmed = true;
                break;
            case CartonSelectionKind.Select:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(carton));
        }

        var product = decision.Product!;
        try
        {
            await GuardedAsync(async token =>
            {
                var unlocked = false;
                if (_console.IsBatchLocked)
                {
                    var unlock = _console.UnlockBatch(confirmed: true);
                    if (!unlock.Ok)
                    {
                        Say(unlock);
                        return;
                    }
                    unlocked = true;
                }

                // Leave no old Batch or carton context available to START while the new Batch is being read.
                var cleared = _console.SelectBatch(null);
                if (!cleared.Ok)
                {
                    Say(cleared);
                    return;
                }
                if (_console.Product?.Id != product.Id)
                {
                    var selecting = _console.SelectProductAsync(product.Id, token);
                    if (confirmed && currentProduct is not null && factoryId is { } switchedFactory
                        && _console.Factory?.Id == switchedFactory && _console.Product?.Id == product.Id)
                    {
                        _audit?.ReportProductSwitched(switchedFactory, currentProduct.Code, product.Code, batch?.Code, unlocked);
                    }
                    var selection = await selecting;
                    if (_console.Product?.Id != product.Id)
                    {
                        SayIfRefused(selection);
                        return;
                    }

                    OfferMachineRecipeLater(currentProduct?.Id);
                }

                if (IsDisposed || Disposing || generation != _scannerLookupGeneration
                    || _console.Factory?.Id != factoryId || _console.Product?.Id != product.Id
                    || _console.Batch is not null || _console.IsRunning || _console.IsStarting || _console.IsBatchLocked)
                {
                    Say(ConsoleResult.Refused("The console changed meanwhile. Scan the carton again."));
                    return;
                }
                if (_sap is null)
                {
                    Say(ConsoleResult.Refused("Carton batches need the backend connection."));
                    return;
                }
                var found = await _sap.CartonBatchAsync(product.Id, carton.BatchCode, token);
                if (!found.Ok || found.Value is null)
                {
                    _logger?.LogInformation("Scanner carton outcome: batch refused.");
                    Say(ConsoleResult.Refused($"Carton batch {carton.BatchCode}: {found.Message}"));
                    return;
                }
                if (_console.Batches.All(b => b.Id != found.Value.Id))
                {
                    var reload = await _console.ReloadListsAsync(token);
                    if (!reload.Ok)
                    {
                        SayIfRefused(reload);
                        return;
                    }
                }
                if (IsDisposed || Disposing || generation != _scannerLookupGeneration
                    || _console.Factory?.Id != factoryId || _console.Product?.Id != product.Id || _console.Batch is not null
                    || _console.IsRunning || _console.IsStarting || _console.IsBatchLocked)
                {
                    Say(ConsoleResult.Refused("The console changed meanwhile. Scan the carton again."));
                    return;
                }
                var selected = _console.SelectBatch(found.Value.Id);
                if (!selected.Ok)
                {
                    Say(selected);
                    return;
                }
                _console.SetCarton(found.Value.Id, carton.Extra);
                var locked = _console.LockBatch();
                if (!locked.Ok)
                {
                    Say(locked);
                    return;
                }
                _logger?.LogInformation("Scanner carton outcome: selected. CreatedBatch={Created}", found.Value.Created);
                Say(ConsoleResult.Done(
                    $"Carton: product {product.Code}, batch {carton.BatchCode}{(found.Value.Created ? " (new batch)" : "")} selected and locked."));
                _ = ReadSapInfoAsync();
                Render();
            });
        }
        catch (Exception exception) when (!IsDisposed && !Disposing)
        {
            _logger?.LogWarning(exception, "Scanner carton outcome: failed.");
            Say(ConsoleResult.Refused("The carton could not be applied. Check the backend connection and try again."));
        }
    }

    private async Task SelectResolvedProductAsync(string scannedCode, string productCode)
    {
        ScannerProductSelectionDecision Decide() => ScannerProductSelector.Decide(
            productCode,
            _console.Products,
            _console.Product,
            _console.IsRunning,
            _console.IsStarting,
            _console.IsBatchLocked);
        var decision = Decide();
        var factoryId = _console.Factory?.Id;
        var currentProduct = _console.Product;
        var batch = _console.Batch;
        var session = _console.Session;
        var generation = _scannerLookupGeneration;
        var confirmedSwitch = false;
        var unlocked = false;

        switch (decision.Kind)
        {
            case ScannerProductSelectionKind.UnknownProduct:
                _logger?.LogInformation("Scanner Product selection outcome: unknown product.");
                Say(ConsoleResult.Refused($"Unknown product code: {scannedCode}"));
                if (_console.CanChangeProduct && !_console.IsBatchLocked)
                {
                    var answer = MessageBox.Show(this,
                        $"Product code {scannedCode} is not set up. Open Product Profiles to create it?",
                        "Unknown product", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2);
                    if (answer == DialogResult.Yes && _console.CanChangeProduct && !_console.IsBatchLocked)
                    {
                        CreateProductRequested?.Invoke(this, scannedCode);
                    }
                }
                return;
            case ScannerProductSelectionKind.AlreadySelected:
                return;
            case ScannerProductSelectionKind.Running:
                _logger?.LogInformation("Scanner Product selection outcome: running.");
                Say(ConsoleResult.Refused(
                    $"Scanned product {decision.Product!.Code} does not match the running product {currentProduct?.Code}. Stop production before changing the product."));
                return;
            case ScannerProductSelectionKind.ConfirmSwitch:
            case ScannerProductSelectionKind.ConfirmUnlockAndSwitch:
                var question = decision.Kind == ScannerProductSelectionKind.ConfirmUnlockAndSwitch
                    ? $"Batch {batch?.Code} is locked to product {currentProduct!.Code}. Scanned product {decision.Product!.Code}. Unlock the batch and switch to {decision.Product.Code}?"
                    : $"Scanned product {decision.Product!.Code}. Current product is {currentProduct!.Code}. Switch to {decision.Product.Code}?";
                var switchAnswer = MessageBox.Show(this, question, "Switch product", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);

                var updated = Decide();
                if (!ScannerInputAvailable || generation != _scannerLookupGeneration
                    || updated != decision || _console.Factory?.Id != factoryId
                    || _console.Product?.Id != currentProduct!.Id || _console.Batch?.Id != batch?.Id
                    || _console.Session != session)
                {
                    _logger?.LogInformation("Scanner Product selection outcome: console changed.");
                    Say(ConsoleResult.Refused("The console changed while the question was open. Scan again."));
                    return;
                }
                if (switchAnswer != DialogResult.Yes)
                {
                    _logger?.LogInformation("Scanner Product selection outcome: not changed.");
                    Say(ConsoleResult.Done("Product not changed."));
                    return;
                }
                if (decision.Kind == ScannerProductSelectionKind.ConfirmUnlockAndSwitch)
                {
                    var unlockResult = _console.UnlockBatch(confirmed: true);
                    if (!unlockResult.Ok)
                    {
                        _logger?.LogInformation("Scanner Product selection outcome: unlock refused.");
                        Say(unlockResult);
                        return;
                    }
                    unlocked = true;
                }
                confirmedSwitch = true;
                break;
            case ScannerProductSelectionKind.Select:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(decision));
        }

        try
        {
            await GuardedAsync(async token =>
            {
                var selection = _console.SelectProductAsync(decision.Product!.Id, token);
                // Selection is applied before limits are read; a limits error does not undo the switch.
                if (confirmedSwitch && factoryId is { } switchedFactory
                    && _console.Factory?.Id == switchedFactory && _console.Product?.Id == decision.Product.Id)
                {
                    _audit?.ReportProductSwitched(switchedFactory, currentProduct!.Code,
                        decision.Product.Code, batch?.Code, unlocked);
                }
                var result = await selection;
                if (IsDisposed || Disposing)
                {
                    return;
                }

                if (result.Ok)
                {
                    _logger?.LogInformation("Scanner Product selection outcome: selected.");
                    Say(ConsoleResult.Done($"Product {decision.Product.Code} selected by scanner."));
                    OfferMachineRecipeLater(currentProduct?.Id);
                }
                else
                {
                    _logger?.LogInformation("Scanner Product selection outcome: selection refused.");
                }

                if (!result.Ok)
                {
                    SayIfRefused(result);
                }
                Render();
            });
        }
        catch (Exception exception) when (!IsDisposed && !Disposing)
        {
            _logger?.LogWarning(exception, "Scanner Product selection outcome: failed.");
            Say(ConsoleResult.Refused("Product selection failed. Check the backend connection and try again."));
        }
    }

    // After the operator changed the product: once the current work is done, offer the new product's machine recipe.
    private void OfferMachineRecipeLater(Guid? before)
    {
        if (_machine is null || !_machine.Options.RecipeFollowsProduct || IsDisposed || !IsHandleCreated
            || _console.Product is not { } product || product.Id == before)
        {
            return;
        }

        BeginInvoke(async () => await OfferMachineRecipeAsync(product));
    }

    /// <summary>
    /// Settings › Machine link, "offer to load its machine recipe": reads the product's recipe detail, asks, and loads the
    /// recipe through the machine profile's Recipe row. Says on the console what happened; audited like the Machine page.
    /// </summary>
    private async Task OfferMachineRecipeAsync(ProductResponse product)
    {
        if (_machine is not { } machine || _offeringRecipe || IsDisposed || _console.Factory is not { } factory)
        {
            return;
        }

        _offeringRecipe = true;
        try
        {
            var fields = await _api.GetCustomFieldsAsync(factory.Id, CancellationToken.None);
            if (IsDisposed || _console.Product?.Id != product.Id)
            {
                return;
            }

            if (!fields.IsConfirmed)
            {
                Say(ConsoleResult.Refused($"Machine recipe not loaded: the product details could not be read. {fields.Message}"));
                return;
            }

            var profile = machine.Profile;
            var kept = SmartTrack.ClientCore.Machine.MachineRecipes.Kept(profile);
            var offer = SmartTrack.ClientCore.Machine.MachineRecipe.For(machine.Options, profile, product, fields.Value!.Items, _recipes?.List(profile));
            if (offer.Command is not { } command)
            {
                if (offer.Message is { } message)
                {
                    Say(ConsoleResult.Refused(message));
                }
                return;
            }

            var where = machine.IsSimulated ? "the simulated machine (no machine connected)" : "the machine";
            if (MessageBox.Show(this,
                    $"Product {product.Code} uses machine recipe {offer.Recipe}.\n\nLoad recipe {offer.Recipe} on {where} now? "
                    + (kept
                        ? "The machine's values are replaced by the recipe's, and the axes move to the recipe's positions."
                        : "The machine loads it from its HMI recipe table and may move its axes to the recipe positions."),
                    "Machine recipe", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1) != DialogResult.Yes
                || IsDisposed || _console.Product?.Id != product.Id)
            {
                Say(ConsoleResult.Done($"Machine recipe not changed (product {product.Code} uses recipe {offer.Recipe})."));
                return;
            }

            Say(ConsoleResult.Done($"Loading machine recipe {offer.Recipe}…"));
            var result = await machine.SendAsync(command, CancellationToken.None);
            _audit?.ReportMachineWrite(factory.Id, command.Address, command.Operation, command.Value, result.Ok, machine.IsSimulated);
            if (!IsDisposed)
            {
                Say(result.Ok
                    ? ConsoleResult.Done(kept
                        ? $"Machine recipe {offer.Recipe} loaded for product {product.Code}."
                        : $"Machine recipe {offer.Recipe} sent for product {product.Code}. The machine's HMI loads it in a few seconds.")
                    : ConsoleResult.Refused(result.Message));
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _offeringRecipe = false;
        }
    }

    private async Task ProductChosenAsync()
    {
        if (_rendering)
        {
            return;
        }

        var id = (_productBox.SelectedItem as Choice)?.Id;
        var before = _console.Product?.Id;
        await GuardedAsync(async token =>
        {
            var result = await _console.SelectProductAsync(id, token);
            if (!IsDisposed)
            {
                SayIfRefused(result);
                Render();
            }
        });
        OfferMachineRecipeLater(before);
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
                SayIfRefused(result);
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
        SayIfRefused(result);
        Render();
    }

    private void LockOrUnlock()
    {
        if (_console.IsBatchLocked)
        {
            Unlock();
        }
        else
        {
            SayIfRefused(_console.LockBatch());
        }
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
        SayIfRefused(_console.UnlockBatch(confirmed: answer == DialogResult.Yes));
    }

    private async Task StartProductionAsync()
    {
        if (_feed.StartBlocker is { } cameraBlocker)
        {
            Say(ConsoleResult.Refused($"Start is unavailable: {cameraBlocker}"));
            return;
        }

        // Disabled at once: a second click cannot begin a second start.
        _startButton.Enabled = false;
        await GuardedAsync(async token =>
        {
            var result = await _console.StartAsync(token);
            if (!IsDisposed)
            {
                SayIfRefused(result);
            }

            // The real Camera connects only for a running session (no effect in Fake mode).
            if (result.Ok && _console.IsRunning)
            {
                // The real PLC station is opened now, off the UI thread, so the first Reject does not wait for Open.
                // Opens only; writes nothing (no effect with the FakePLC or while real writes are disabled).
                _plcPreparationLabel.Text = "PLC: opening the station…";
                _plcOpenAlert.Set("PLC station", null);
                _plcPreparationLabel.Tone = Tone.Info;
                // The FakePLC has no station to open: the SIMULATION badge already says so.
                _plcPreparationLabel.Visible = _plcStatus.RealPlc;
                UpdateRunMessagesVisibility();
                var prepared = await _rejectDriver.PrepareWithResultAsync(token);
                if (IsDisposed) return;
                // Transient "opening" note clears once finished; failure is shown in the consolidated Alert bar and LAST FAULT.
                _plcPreparationLabel.Text = "";
                _plcPreparationLabel.Visible = false;
                UpdateRunMessagesVisibility();
                _plcOpenAlert.Set("PLC STATION NOT OPEN · REJECT OUTPUT NOT READY",
                    prepared.Opened == false ? prepared.Summary + " Check the PLC settings. Rejects may not be written." : null);
                if (prepared.Opened == false) SetLastFault(prepared.Summary);
                if (_console.IsRunning) await _feed.StartAsync();
            }
        });
    }

    private void Interlock_Changed(object? sender, EventArgs e) => OnUi(ShowInterlock);

    private void ResumeRejectOutput()
    {
        var state = _interlock.State;
        if (!state.Latched)
        {
            return;
        }

        // Checked again here: the button may have been enabled a moment before a call began.
        if (_rejectDriver is MxComponentRejectDriver { CallInProgress: true })
        {
            Say(ConsoleResult.Refused("Not resumed: a PLC call or its clean-up has not ended yet. Reject output stays blocked."));
            ShowInterlock();
            return;
        }

        var answer = MessageBox.Show(
            this,
            "Resume the Reject output?" + Environment.NewLine + Environment.NewLine
            + "An earlier Reject write had an UNKNOWN outcome" + (state.SourceEventId is { } id ? $" (event {id})" : "")
            + ". Check that product and the machine first." + Environment.NewLine + Environment.NewLine
            + "Resuming only allows new Reject writes. Nothing is resent and no earlier request is replayed.",
            "Resume Reject output", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
        {
            return;
        }

        var problem = _rejectDriver is MxComponentRejectDriver mx ? mx.ResumeAfterUncertain() : _interlock.Resume();
        Say(problem is null ? ConsoleResult.Done("Reject output resumed. Nothing was resent.") : ConsoleResult.Refused($"Not resumed: {problem}"));
        ShowInterlock();
    }

    private async Task StopProductionAsync()
    {
        // Production stops first, so a frame still in transit is not submitted; then the connection closes.
        var result = _console.Stop();
        SayIfRefused(result);
        if (result.Ok)
        {
            _stopButton.Enabled = false;
            await GuardedAsync(_ => _feed.StopAsync());
        }
    }

    // --- status banners ----------------------------------------------------------------------------

    private void ShowPlcStatus()
    {
        _plcModeLabel.Text = _plcStatus.ModeText;
        _plcModeLabel.ForeColor = _plcStatus.RealPlc && !_plcStatus.RealPlcAvailable ? Theme.Tone(Tone.Warn).Fore : Theme.Ink;
        _plcSignalLabel.Text = _plcStatus.SignalText;
        // The FakePLC outcome and delay apply to the FakePLC only: not shown when MX Component is selected.
        _fakePlcBody.Visible = _plcStatus.FakeControlsVisible;
        _fakePlcHidden.Visible = !_plcStatus.FakeControlsVisible;
        // Configured is not connected: the banner names what the configuration allows, never that a PLC works.
        _plcAlert.Set(
            "REJECT OUTPUT UNAVAILABLE",
            _plcStatus.RealPlc && !_plcStatus.RealPlcAvailable ? _plcStatus.ModeText : null);
    }

    private void ShowInterlock()
    {
        var state = _interlock.State;
        var busy = state.Latched && _rejectDriver is MxComponentRejectDriver { CallInProgress: true };
        if (state.Latched)
        {
            _interlockPoll.Start();
        }
        else
        {
            _interlockPoll.Stop();
        }

        // Polled while latched: shown again only when something changed.
        var key = $"{state.Latched}|{busy}|{state.Reason}|{state.SourceEventId}|{state.At}";
        if (key == _interlockShown)
        {
            return;
        }

        _interlockShown = key;
        _resumeButton.Enabled = _enabled && state.Latched && !busy;
        _resumeButton.Text = busy ? "Resume unavailable" : "Resume Reject output...";
        _interlockAlert.Set(
            "REJECT OUTPUT BLOCKED — UNCERTAIN WRITE",
            state.Latched
                ? $"{state.Reason}{(state.SourceEventId is { } id ? $" Event {id}." : "")}{(state.At is { } at ? $" Since {at.ToLocalTime():HH:mm:ss}." : "")}"
                  + " No Reject is written until it is resumed here; resuming resends nothing."
                  + (busy ? " Resume unavailable: a PLC call or its clean-up has not ended yet." : "")
                : null);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowBackend()
    {
        // The last observation of the link, never a promise about now.
        _backendAlert.Set(
            "SERVER UNREACHABLE",
            _link.IsReachable == false
                ? "The last request got no answer. Scans without an answer show UNCONFIRMED: not dispatched, not resent."
                : null);
    }

    // --- real Camera (Phase 2) -------------------------------------------------
    // Raised on a background thread, in order; shown on the UI thread, in the same order.

    private void Feed_StatusChanged(object? sender, CameraFeedStatus status) => OnUi(() =>
    {
        ShowCameraStatus(status);
        // Applied Camera settings change which input and which Start are available.
        Render();
    });

    private void Feed_ScanEmitted(object? sender, ConsoleScan scan) => OnUi(() =>
    {
        ShowPreviewResult(scan);
        var item = AddResult(ScanRow.Submitting(scan.Observation), $"{scan.Product.Code} / {scan.Batch.Code}", Pending(scan));
        _cameraRows[scan.Observation.SourceEventId] = item;
    });

    private void Feed_ScanProcessed(object? sender, ConsoleScanResult result) => OnUi(() =>
    {
        var id = result.Scan.Observation.SourceEventId;
        var item = _cameraRows.Remove(id, out var row)
            ? row
            : AddResult(ScanRow.Submitting(result.Scan.Observation), "", Pending(result.Scan));
        ShowProcessed(item, result);
        // The warnings change only with a Reject (RED, NO_READ) or an unclear result; not re-read after every scan.
        if (result.Outcome.Status is ScanStatus.Red or ScanStatus.NoRead or ScanStatus.Unconfirmed)
        {
            _ = RefreshStatusAsync();
        }
    });

    private void Feed_FaultReceived(object? sender, InputFault fault) => OnUi(() =>
    {
        ShowFault(fault);
        SetLastFault($"{fault.OccurredAt.ToLocalTime():HH:mm:ss} {fault.Message}");
    });

    private void ShowCameraStatus(CameraFeedStatus status)
    {
        _cameraLabel.Text = status.Text;
        var (label, tone) = status.State switch
        {
            CameraFeedState.Connected => ("CONNECTED", Tone.Good),
            CameraFeedState.Connecting => ("CONNECTING", Tone.Warn),
            CameraFeedState.Disconnected => ("DISCONNECTED", Tone.Bad),
            CameraFeedState.Error => ("ERROR", Tone.Bad),
            CameraFeedState.Blocked => ("BLOCKED", Tone.Warn),
            CameraFeedState.Fake => ("FAKECAMERA · NO DEVICE", Tone.Neutral),
            _ => ("NOT CONNECTED", Tone.Neutral),
        };
        _ocrLinkNote.Text = $"OCR RESULT LINK (TCP): {label}";
        _ocrLinkNote.Tone = tone;
        _cameraCard.Note = $"OCR LINK: {label}";
        _cameraCard.NoteColor = tone switch
        {
            Tone.Good => Theme.GoodText,
            Tone.Warn => Theme.WarnText,
            Tone.Bad => Theme.BadText,
            _ => Theme.Ink2,
        };
        _cameraAlert.Tone = status.State == CameraFeedState.Blocked ? Tone.Warn : Tone.Bad;
        _cameraAlert.Set(
            status.State == CameraFeedState.Blocked ? "CAMERA SOURCE BLOCKED" : "CAMERA OCR LINK NOT WORKING",
            status.State is CameraFeedState.Disconnected or CameraFeedState.Error or CameraFeedState.Blocked
                ? status.Text + (status.State == CameraFeedState.Blocked ? "" : " No scan is created while disconnected: this is a link FAULT, never a NO_READ.")
                : null);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The OCR result link state, for the status rail.</summary>
    public CameraFeedStatus CameraStatus => _feed.Status;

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
            ShowFault(fault);
            SetLastFault(fault.Message);
            _feedbackLabel.Text = "Camera line refused as an input fault. Nothing was submitted.";
            return;
        }

        await ProcessScanAsync(emission.Scan!);
    }

    private void ShowPreviewResult(ConsoleScan scan)
    {
        if (_archive is not null)
        {
            try
            {
                var numbers = scan.Observation.CameraFields.Where(f => f.Name == _imageNumberField).ToArray();
                var number = numbers.Length == 1 ? ImageNumberMatcher.ParseNumber(numbers[0].Value) : null;
                _archive.OfferResult(scan.Observation.SourceEventId, number, scan.Observation.Barcode, scan.Observation.CapturedAt);
            }
            catch
            {
                // The archive is display-only: it never interrupts submission, dispatch or counters.
            }
        }

        if (_preview is FolderPreviewPanel preview)
        {
            try
            {
                preview.ShowResult(scan.Observation.CameraFields, scan.Observation.Barcode, scan.Observation.CapturedAt);
            }
            catch
            {
                // Preview failure must never interrupt submission, dispatch or counters.
            }
        }
    }

    private async Task ProcessScanAsync(ConsoleScan scan)
    {
        ShowPreviewResult(scan);
        var context = $"{scan.Product.Code} / {scan.Batch.Code}";
        var item = AddResult(ScanRow.Submitting(scan.Observation), context, Pending(scan));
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
        var shown = new Shown(row, scan, result.Outcome, null, result.FromEarlierSession);
        try
        {
            _archive?.OfferDecision(scan.Observation.SourceEventId, row.StatusText);
        }
        catch
        {
            // Display-only: never interrupts the scan.
        }

        Show(item, row, result.FromEarlierSession ? $"{context} (session {scan.Session})" : context, shown);
        if (!result.FromEarlierSession)
        {
            _strip.Add(row.Status);
            ShowLatest(shown);
        }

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
            SetLastFault(row.Detail);
        }
    }

    private void EmitFault(InputFaultKind kind)
    {
        var fault = _camera.EmitInputFault(kind);
        ShowFault(fault);
        _console.RecordInputFault();
        SetLastFault(fault.Message);
        _feedbackLabel.Text = "Input fault shown. Nothing was submitted.";
    }

    private void ShowFault(InputFault fault)
    {
        var row = ScanRow.From(fault);
        var shown = new Shown(row, null, null, fault, false);
        AddResult(row, "", shown);
        if (_console.IsRunning)
        {
            _strip.Add(row.Status);
        }

        ShowLatest(shown);
    }

    private static Shown Pending(ConsoleScan scan) => new(ScanRow.Submitting(scan.Observation), scan, null, null, false);

    private ListViewItem AddResult(ScanRow row, string context, Shown shown)
    {
        var item = new ListViewItem();
        Show(item, row, context, shown);
        _resultsList.BeginUpdate();
        _resultsList.Items.Insert(0, item);
        while (_resultsList.Items.Count > MaxResultRows)
        {
            _resultsList.Items.RemoveAt(_resultsList.Items.Count - 1);
        }

        _resultsList.EndUpdate();
        ShowResultsCount();
        if (row.Status == ScanRowStatus.Submitting && !shown.FromEarlierSession)
        {
            ShowLatest(shown);
        }

        return item;
    }

    private static void Show(ListViewItem item, ScanRow row, string context, Shown shown)
    {
        item.SubItems.Clear();
        item.Text = row.Time.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var barcode = row.Barcode.Length > 0 ? row.Barcode : row.Status switch
        {
            ScanRowStatus.NoRead => "(empty OCR)",
            ScanRowStatus.Fault when shown.Fault is not null => "(no scan: input fault)",
            _ => "",
        };
        var badge = shown.Outcome is { } outcome ? BadgeOf(outcome.Dispatch) : DispatchBadge.None;
        // The narrow list writes SIMULATED as SIM (still marked); the full word is in Latest result and Scan details.
        item.SubItems.AddRange([barcode, row.StatusText, badge.Label.Replace(" · SIMULATED", " · SIM", StringComparison.Ordinal)]);
        // The status is always written out; the colour only repeats it.
        item.Tag = new RowLook(Theme.Accent(row.Status), Dimmed: shown.FromEarlierSession)
        {
            Badges = new() { [2] = Theme.Badge(row.Status), [3] = Theme.Badge(badge.Kind) },
            Mono = [1],
            Payload = shown with { Row = row, Context = context },
        };
        item.ToolTipText = $"{row.StatusText} {row.Reasons} {row.Dispatch} {row.Detail} {row.Traceability}".Trim();
    }

    // --- latest result -----------------------------------------------------------------------------

    /// <summary>What a row shows: the row, and what it came from (a scan and its outcome, or an input fault).</summary>
    private sealed record Shown(ScanRow Row, ConsoleScan? Scan, ScanOutcome? Outcome, InputFault? Fault, bool FromEarlierSession)
    {
        public string Context { get; init; } = "";
    }

    private void ShowLatest(Shown? shown)
    {
        // A new result shows its detail from the top (not the scroll position of the previous one).
        if (!ReferenceEquals(_latestShown?.Row, shown?.Row))
        {
            _resultBody.AutoScrollPosition = Point.Empty;
        }

        _latestShown = shown;
        _resultBody.SuspendLayout();
        try
        {
            _resultLines.Controls.Clear();
            if (shown is null)
            {
                _resultBar.BackColor = Theme.Hex(0x334155);
                _resultWord.Text = _console.IsRunning ? "WAITING FOR A SCAN" : "NO RESULT YET";
                _resultWord.AccessibleName = "Latest result: " + _resultWord.Text;
                _resultWord.ForeColor = Theme.Ink3;
                _headlinePoints = _tight ? 18f : 22f;
                _resultBarcode.Text = "";
                _resultBarcode.Visible = false;
                _resultContext.Text = "";
                _dispatchRow.Visible = false;
                _historyLine.Text = "";
                _valueTiles.Visible = false;
                _resultCard.Note = "";
                _ocrLast.Text = "—";
                ShowIdleContext();
                FitHeadline();
                return;
            }

            _resultBarcode.Visible = true;

            var row = shown.Row;
            var outcome = shown.Outcome;
            var response = outcome?.Response;
            _resultCard.Note = $"{row.Time.UtcDateTime:HH:mm:ss.fff} UTC" + (shown.Scan is { } s ? $" · session {s.Session}" : "");
            _resultBar.BackColor = Theme.Accent(row.Status);
            _headlinePoints = _tight ? 24f : 34f;
            _resultWord.ForeColor = Theme.Accent(row.Status);
            _resultWord.Text = row.Status switch
            {
                ScanRowStatus.Pass => "✓ PASS",
                ScanRowStatus.Red => "✕ RED",
                ScanRowStatus.NoRead => "– NO READ",
                ScanRowStatus.Fault => "FAULT",
                ScanRowStatus.Unconfirmed => "? UNCONFIRMED",
                _ => "… WAITING",
            };
            // Read out with the result (screen readers, UI Automation): the word, not its colour.
            _resultWord.AccessibleName = "Latest result: " + _resultWord.Text;
            _resultBarcode.Text = row.Barcode;
            _resultContext.Text = shown.Scan is { } scan
                ? $"{scan.Product.Code} · {scan.Product.Name} · Batch {scan.Batch.Code} · profile v{scan.DisplayedProfile.VersionNumber} shown"
                : "";

            foreach (var (text, tone) in Lines(shown))
            {
                var line = new NoteLabel { Text = text, Tone = tone, Margin = new Padding(0, 4, 0, 0) };
                _resultLines.Controls.Add(line);
            }

            var badge = outcome is not null ? BadgeOf(outcome.Dispatch) : DispatchBadge.None;
            // Decided here, not read back from Visible (false while the Console page is not shown).
            var dispatched = badge.Kind != DispatchBadgeKind.None;
            _dispatchRow.Visible = dispatched;
            if (dispatched)
            {
                _dispatchChip.Show(badge.Label, Theme.Badge(badge.Kind));
                _dispatchChip.AccessibleName = "Reject dispatch: " + badge.Label;
                _dispatchChip.AccessibleDescription = row.Dispatch;
                _dispatchText.Text = row.Dispatch;
            }

            FitHeadline();

            _historyLine.Text = outcome is not null ? HistoryRecordText.Of(outcome).Text
                : row.Status == ScanRowStatus.Submitting ? "History: waiting for the backend's answer"
                : "History: no scan was submitted";

            // Values as measured, with the limits the backend applied (from its answer). No comparison is made here:
            // the colour follows the reasons the backend returned.
            var values = shown.Scan is not null && row.Status is not ScanRowStatus.NoRead;
            _valueTiles.Visible = values;
            if (values)
            {
                var observation = shown.Scan!.Observation;
                _scoreValue.Text = observation.CameraScore.ToString(CultureInfo.InvariantCulture);
                _countValue.Text = observation.CameraCount.ToString(CultureInfo.InvariantCulture);
                _scoreCaption.Text = response is null ? "CAMERA SCORE" : $"CAMERA SCORE · MIN {response.MinCameraScore.ToString(CultureInfo.InvariantCulture)}";
                _countCaption.Text = response is null ? "CAMERA COUNT" : $"CAMERA COUNT · EXPECTED {response.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)}";
                _scoreValue.ForeColor = response is null ? Theme.Ink : response.Reasons.Contains(RedReason.LowScore) ? Theme.Hex(0xFF8080) : Theme.Hex(0x4ADE80);
                _countValue.ForeColor = response is null ? Theme.Ink : response.Reasons.Contains(RedReason.CountTooShort) ? Theme.Hex(0xFF8080) : Theme.Hex(0x4ADE80);
            }

            _ocrLast.Text = shown.Scan is { } last
                ? $"{(last.Observation.Barcode.Length > 0 ? last.Observation.Barcode : "(empty)")}   Score {last.Observation.CameraScore.ToString(CultureInfo.InvariantCulture)}   Count {last.Observation.CameraCount.ToString(CultureInfo.InvariantCulture)}"
                : _ocrLast.Text;
        }
        finally
        {
            _resultBody.ResumeLayout(true);
            FitSummary();
        }
    }

    private void ShowIdleContext()
    {
        if (_latestShown is not null)
        {
            return;
        }

        _resultWord.Text = _console.IsRunning ? "WAITING FOR A SCAN" : "NO RESULT YET";
        _resultWord.AccessibleName = "Latest result: " + _resultWord.Text;
        var factory = _console.Factory is { } f ? $"{f.Code} · {f.Name}" : "Not selected";
        var product = _console.Product is { } p ? $"{p.Code} · {p.Name}" : "Not selected";
        var batch = _console.Batch is { } b ? b.Code : "Not selected";
        var limits = _console.Profile is { } prof
            ? $"Score >= {prof.MinCameraScore.ToString(CultureInfo.InvariantCulture)} · Count >= {prof.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)} (v{prof.VersionNumber})"
            : "Not loaded";
        _resultContext.Text = $"Factory: {factory}{Environment.NewLine}Product: {product}{Environment.NewLine}Batch: {batch}{Environment.NewLine}Limits: {limits}";
        _historyLine.Text = _historyRead ? HistoryText : "";
    }

    /// <summary>The explanation lines of a result, all from the backend's answer or ClientCore's texts.</summary>
    private static IEnumerable<(string Text, Tone Tone)> Lines(Shown shown)
    {
        var row = shown.Row;
        var response = shown.Outcome?.Response;
        var observation = shown.Scan?.Observation;
        switch (row.Status)
        {
            case ScanRowStatus.Pass:
                if (response?.BarcodeClaim == BarcodeClaim.FirstOccurrence)
                {
                    yield return ("Not a duplicate: this exact Barcode text was not recorded before (global check, every Product and Batch).", Tone.Neutral);
                }

                yield return ("No Reject request: PASS is never rejected.", Tone.Neutral);
                break;
            case ScanRowStatus.Red when response is not null && observation is not null:
                foreach (var reason in response.Reasons)
                {
                    yield return reason switch
                    {
                        RedReason.Duplicate => ("DUPLICATE — this exact Barcode text was recorded before (global check, every Product and Batch).", Tone.Bad),
                        RedReason.LowScore => ($"LOW_SCORE — Camera Score {observation.CameraScore.ToString(CultureInfo.InvariantCulture)}; minimum {response.MinCameraScore.ToString(CultureInfo.InvariantCulture)} from the Product profile.", Tone.Bad),
                        RedReason.CountTooShort => ($"COUNT_TOO_SHORT — Camera Count {observation.CameraCount.ToString(CultureInfo.InvariantCulture)}; expected {response.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)} (a higher Count passes).", Tone.Bad),
                        _ => (ScanRow.ReasonText(reason), Tone.Bad),
                    };
                }

                break;
            case ScanRowStatus.NoRead:
                yield return ("Empty OCR text in a complete Camera result: Score and Count are not judged.", Tone.Warn);
                yield return ("No Reject request: NO_READ is not rejected.", Tone.Neutral);
                break;
            case ScanRowStatus.Fault:
                yield return (row.Detail, Tone.Bad);
                yield return ("Not a NO_READ and not judged: no Reject request.", Tone.Neutral);
                break;
            case ScanRowStatus.Unconfirmed:
                yield return (row.Detail, Tone.Warn);
                yield return ("Not a FAULT and not a result: it may or may not be recorded. Nothing was dispatched.", Tone.Neutral);
                break;
            default:
                yield return ("Scan emitted; waiting for the backend's decision.", Tone.Neutral);
                break;
        }

        if (shown.Outcome is { Response.Replayed: true })
        {
            yield return ("Replay: the backend returned the result it recorded earlier for this event.", Tone.Neutral);
        }
    }

    private void ShowDetails()
    {
        if (_resultsList.SelectedItems.Count == 0 || _resultsList.SelectedItems[0].Tag is not RowLook { Payload: Shown shown })
        {
            return;
        }

        var row = shown.Row;
        var scan = shown.Scan;
        var observation = scan?.Observation;
        var profile = scan?.DisplayedProfile;
        string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " UTC";
        var details = new ScanDetails(
            row.Status,
            row.StatusText,
            row.Barcode,
            row.Time,
            row.SourceEventId,
            [
                new DetailGroup("Result", [
                    new DetailLine("Status", row.StatusText),
                    new DetailLine("RED reasons", row.Reasons),
                    new DetailLine("Reject request", row.Dispatch),
                    new DetailLine("Detail", row.Detail),
                ]),
                new DetailGroup("Camera", [
                    new DetailLine("Barcode", row.Barcode.Length == 0 ? "(none)" : row.Barcode, Mono: true),
                    new DetailLine("Score", profile is null ? row.Score
                        : $"{row.Score}   (minimum {profile.MinCameraScore.ToString(CultureInfo.InvariantCulture)})"),
                    new DetailLine("Count", profile is null ? row.Count
                        : $"{row.Count}   (expected {profile.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)})"),
                    new DetailLine("Camera fields", observation is null ? ""
                        : string.Join("   ", observation.CameraFields.Select(f => $"{f.Name}={f.Value}")), Mono: true),
                ]),
                new DetailGroup("Product", [
                    new DetailLine("Product / Batch", shown.Context),
                    new DetailLine("Profile version", profile is null ? "" : profile.VersionNumber.ToString(CultureInfo.InvariantCulture)),
                ]),
                new DetailGroup("Time", [
                    new DetailLine("Captured", $"{row.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}  ({Utc(row.Time)})"),
                ]),
                new DetailGroup("Traceability", [
                    new DetailLine("Fields", row.TraceabilityColumn()),
                ]),
                new DetailGroup("Record", [
                    new DetailLine("History", shown.Outcome is { } o ? HistoryRecordText.Of(o).Text : "No scan was submitted."),
                    new DetailLine("Source event ID", row.SourceEventId?.ToString() ?? "(none: nothing was submitted)", Mono: true),
                ]),
            ]);
        using var dialog = new ScanDetailsDialog(details, _archive);
        dialog.ShowDialog(this);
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

            _historyRead = true;
            _historySetting = history.Value;
            _historyMessage = history.IsConfirmed ? "" : history.Message;
            StatusChanged?.Invoke(this, EventArgs.Empty);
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
            _warningsLabel.ForeColor = _warnings.HasMore || _warnings.LastError is not null ? Theme.Tone(Tone.Bad).Fore : Theme.Ink2;
            _warningsTab.Text = _warnings.Items.Count == 0 ? "REJECT WARNINGS" : $"REJECT WARNINGS ({_warnings.Items.Count}{(_warnings.HasMore ? "+" : "")})";
            _warningsList.BeginUpdate();
            _warningsList.Items.Clear();
            foreach (var warning in _warnings.Items)
            {
                var label = warning.Warning switch
                {
                    RejectWarning.NotDispatched => "NOT_DISPATCHED",
                    RejectWarning.OutcomeUncertain => "OUTCOME_UNCERTAIN",
                    RejectWarning.DispatchFailed => "DISPATCH_FAILED",
                    _ => "",
                };
                var kind = warning.Warning switch
                {
                    RejectWarning.OutcomeUncertain => DispatchBadgeKind.Uncertain,
                    RejectWarning.DispatchFailed => DispatchBadgeKind.DispatchFailed,
                    _ => DispatchBadgeKind.NotDispatched,
                };
                var noRead = warning.Reasons.Count == 0; // the Reject Request of a NO_READ has no RED reasons
                var item = new ListViewItem(
                [
                    warning.CreatedAt.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    warning.Barcode.Length > 0 ? warning.Barcode : "(empty OCR)",
                    noRead ? "NO_READ" : string.Join(", ", warning.Reasons.Select(ScanRow.ReasonText)),
                    label,
                ])
                {
                    Tag = new RowLook(noRead ? Theme.Accent(ScanRowStatus.NoRead) : Theme.Red)
                    {
                        Badges = new() { [3] = Theme.Badge(kind) },
                        Colours = new() { [2] = noRead ? Theme.Badge(ScanRowStatus.NoRead).Fore : Theme.Hex(0xFFB4B4) },
                        Mono = [1],
                        Payload = warning,
                    },
                };
                _warningsList.Items.Add(item);
            }

            _warningsList.EndUpdate();
            _warningDetailsButton.Enabled = false;
            FitWarningColumns();
        });
        if (!IsDisposed)
        {
            _refreshButton.Enabled = _enabled;
            _loadMoreButton.Enabled = _enabled && _warnings.HasMore;
        }
    }

    /// <summary>
    /// CLEAR on Live results: empties the list on screen only. Rows still waiting for the backend (SUBMITTING) stay, so
    /// their result is still seen. Nothing recorded is touched: History, the session counters, the result strip and the
    /// Reject warnings are unchanged.
    /// </summary>
    private void ClearResults()
    {
        var clearable = _resultsList.Items.Cast<ListViewItem>()
            .Where(item => item.Tag is not RowLook { Payload: Shown { Row.Status: ScanRowStatus.Submitting } })
            .ToList();
        if (clearable.Count == 0)
        {
            return;
        }

        if (MessageBox.Show(this,
                $"Clear the live results list ({clearable.Count} row{(clearable.Count == 1 ? "" : "s")})?\n\n"
                + "Only the list on screen is cleared. The scans stay recorded in History; the counters and the Reject "
                + "warnings are not changed. Rows still waiting for the backend stay.",
                "Clear live results", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            return;
        }

        _resultsList.BeginUpdate();
        foreach (var item in clearable)
        {
            _resultsList.Items.Remove(item);
        }

        _resultsList.EndUpdate();
        // Rows no longer in the list are forgotten; a result still arriving for one is shown as a new row.
        foreach (var (id, item) in _cameraRows.Where(pair => pair.Value.ListView is null).ToList())
        {
            _cameraRows.Remove(id);
        }

        _resultsCleared = DateTime.Now;
        ShowResultsCount();
    }

    private DateTime? _resultsCleared;

    private void ShowResultsCount()
    {
        var count = _resultsList.Items.Count;
        var rows = $"{count} row{(count == 1 ? "" : "s")} · UTC";
        _resultsInfo.Text = _resultsCleared is { } at ? $"{rows} · cleared {at:HH:mm}, see History" : rows;
        _clearResultsButton.Enabled = count > 0;
        _resultsTip.SetToolTip(_resultsInfo, _resultsInfo.Text);
        _resultsTip.SetToolTip(_clearResultsButton, count > 0 ? "Clear live results list on screen (History is kept)" : "No live results to clear.");
        UpdateDetailsButton();
    }

    private void UpdateDetailsButton()
    {
        var selected = _resultsList.SelectedItems.Count > 0;
        _detailsButton.Enabled = selected;
        _resultsTip.SetToolTip(_detailsButton, selected
            ? "Open Scan details and image for the selected row (or double-click / Enter)"
            : "Select a row first to view Scan details.");
    }

    private readonly ToolTip _resultsTip = new();

    private void ShowTab(bool warnings)
    {
        _warningsPanel.Visible = warnings;
        _resultsPanel.Visible = !warnings;
        _liveTab.Selected = !warnings;
        _warningsTab.Selected = warnings;
    }

    // --- layout ---------------------------------------------------------------

    private TableLayoutPanel? _root;
    private TableLayoutPanel? _center;
    private TableLayoutPanel? _runMessages;
    private Shown? _latestShown;
    private bool? _tightApplied;
    private bool _tight;
    private float _scaleApplied;

    private void BuildLayout()
    {
        // The run bar across the top (Product, limits, Batch, Lock, Start, Stop: never scrolled away); below it the
        // latest result with the counters, and the live results on the right.
        _root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Theme.Bg, Padding = new Padding(10) };
        _root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
        _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var runBar = BuildRunBar();
        _root.Controls.Add(runBar, 0, 0);
        _root.SetColumnSpan(runBar, 2);
        _root.Controls.Add(BuildCenter(), 0, 1);
        _root.Controls.Add(BuildFeed(), 1, 1);
        Controls.Add(_root);

        if (!_enabled)
        {
            foreach (Control control in new Control[]
                     {
                         _productBox, _batchBox, _refreshLimitsButton, _lockButton, _startButton, _stopButton, _barcodeBox,
                         _scoreBox, _countBox, _scanButton, _lineBox, _lineButton, _disconnectButton, _malformedButton,
                         _plcBox, _plcDelayBox, _refreshButton, _loadMoreButton, _resumeButton,
                     })
            {
                control.Enabled = false;
            }

            _contextFeedback.Text = "No backend business connection is configured (no station credential).";
        }
    }

    // Column widths follow the window: narrower side columns below about 1500 design pixels.
    private void ApplyColumns()
    {
        if (_root is null || _center is null)
        {
            return;
        }

        var k = Theme.Scale(this);
        if (k <= 0)
        {
            return;
        }

        // Logical size: the window in 96-dpi pixels. 1920 x 1080 at 150 % is about 1280 x 720 of them.
        var wide = Width / k >= 1500;
        _tight = Width / k < 1400 || Height / k < 700;
        var wantedRight = (int)((wide ? 480 : 420) * k);
        var right = Math.Min(wantedRight, Math.Max((int)(320 * k), (int)(Width * 0.36f)));
        ApplyDensity(k);
        if ((int)_root.ColumnStyles[1].Width != right)
        {
            _root.ColumnStyles[1].Width = right;
        }

        var tall = Height / k >= 900;
        // On a short window the strip of recent results gives its height to the latest result's detail: the same
        // results stay in the Live results list and the counters.
        var shortWindow = Height / k < 560;
        var counters = (int)((tall ? 96 : 74) * k);
        var strip = shortWindow ? 0 : (int)((tall ? 80 : 70) * k);
        if ((int)_center.RowStyles[3].Height != counters || (int)_center.RowStyles[2].Height != strip)
        {
            _center.RowStyles[3].Height = counters;
            _center.RowStyles[2].Height = strip;
            _stripCard.Margin = new Padding(0, shortWindow ? 0 : PageKit.Px(this, 10), 0, 0);
        }

        ApplyAlertBarHeight();
    }

    // Smaller type and lower (never below 44 px touch height) buttons when the window is small in logical pixels.
    private void ApplyDensity(float k)
    {
        if (_tightApplied == _tight && Math.Abs(_scaleApplied - k) < 0.01f)
        {
            return;
        }

        _tightApplied = _tight;
        _scaleApplied = k;
        _runState.Font = Theme.Head(_tight ? 11f : 12.5f, FontStyle.Bold);
        _minScore.Font = _expectedCount.Font = Theme.Head(_tight ? 15f : 18f, FontStyle.Bold);
        _resultBarcode.Font = Theme.Mono(_tight ? 13f : 17f, FontStyle.Bold);
        _scoreValue.Font = _countValue.Font = Theme.Head(_tight ? 13f : 16f, FontStyle.Bold);
        _lockButton.TouchHeight = _tight ? 44 : 52;
        _startButton.TouchHeight = _stopButton.TouchHeight = _tight ? 48 : 56;
        _startButton.Font = _stopButton.Font = Theme.Head(_tight ? 13f : 15f, FontStyle.Bold);
        ShowLatest(_latestShown);
    }

    private Control BuildRunBar()
    {
        // One compact row: run state · Product · limits · Batch · Lock · Start/Stop.
        // Blocker reason, action feedback and transient PLC station status share a collapsible second row.
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 6, RowCount = 2,
            BackColor = Theme.Panel, Padding = new Padding(12, 6, 12, 6), Margin = new Padding(0, 0, 0, 8),
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _runState.Margin = new Padding(0, 4, 0, 0);
        _runSession.Margin = new Padding(0, 2, 0, 0);
        bar.Controls.Add(Group(null, _runState, _runSession), 0, 0);
        _productText.Visible = false;
        _productText.AutoSize = false;
        _productText.AutoEllipsis = true;
        _productText.Height = 26;
        var productGroup = Group("PRODUCT", _productBox, _productText, _productDetails, _sapLine);
        // Hidden controls keep explicit cells, so locking cannot reorder the Product and DN.
        for (var row = 0; row < productGroup.Controls.Count; row++)
        {
            productGroup.SetCellPosition(productGroup.Controls[row], new TableLayoutPanelCellPosition(0, row));
        }
        bar.Controls.Add(productGroup, 1, 0);

        _limitTiles.AutoSize = true;
        _limitTiles.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _limitTiles.ColumnCount = 2;
        _limitTiles.Margin = new Padding(0);
        _limitTiles.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _limitTiles.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _limitTiles.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _limitTiles.Controls.Add(Tile("MIN SCORE", _minScore), 0, 0);
        _limitTiles.Controls.Add(Tile("EXPECTED COUNT", _expectedCount), 1, 0);
        // The caption carries the profile version; Refresh sits beside the tiles, so the group is one row high.
        var limitsCaption = Caption("LIMITS");
        limitsCaption.Margin = new Padding(0);
        _limitsVersion.Margin = new Padding(6, 0, 0, 0);
        var limitsHead = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 0, 0, 3), BackColor = Theme.Panel,
        };
        limitsHead.Controls.Add(limitsCaption);
        limitsHead.Controls.Add(_limitsVersion);
        _refreshLimitsButton.AutoSize = true;
        _refreshLimitsButton.Anchor = AnchorStyles.None;
        _refreshLimitsButton.Margin = new Padding(4, 0, 0, 0);
        // Limits in force, or (when there are none yet) why not, beside the Product.
        _limitsMessage.MaximumSize = new Size(220, 0);
        _limitsMessage.Margin = new Padding(0, 0, 6, 0);
        var limitsRow = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0), BackColor = Theme.Panel,
        };
        limitsRow.Controls.Add(_limitTiles);
        limitsRow.Controls.Add(_limitsMessage);
        limitsRow.Controls.Add(_refreshLimitsButton);
        var limits = Group(null, limitsHead, limitsRow);
        limits.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        bar.Controls.Add(limits, 2, 0);
        _batchGroup = Group("BATCH", _batchBox);
        bar.Controls.Add(_batchGroup, 3, 0);

        _lockButton.AutoSize = true;
        _lockButton.TouchHeight = 52;
        _lockButton.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        _lockButton.Margin = new Padding(0, 0, 10, 0);
        bar.Controls.Add(_lockButton, 4, 0);

        _startButton.TouchHeight = 56;
        _stopButton.TouchHeight = 56;
        _startButton.AutoSize = _stopButton.AutoSize = true;
        _startButton.Padding = _stopButton.Padding = new Padding(16, 0, 16, 0);
        _startButton.Margin = new Padding(0, 0, 8, 0);
        _stopButton.Margin = new Padding(0);
        _startButton.AccessibleName = "Start Production";
        _stopButton.AccessibleName = "Stop Production";
        var run = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0),
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom, BackColor = Theme.Panel,
        };
        run.Controls.Add(_startButton);
        run.Controls.Add(_stopButton);
        bar.Controls.Add(run, 5, 0);

        // Collapsible message row: visible only when a blocker, action feedback, export warning or PLC open note is shown.
        var messages = Column();
        _runMessages = messages;
        messages.AutoSize = true;
        messages.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        messages.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        messages.Margin = new Padding(0, 4, 0, 0);
        foreach (var label in new[] { _blockerLabel, _contextFeedback, _exportWarning, _plcPreparationLabel })
        {
            label.Margin = new Padding(0, 0, 0, 3);
            messages.Controls.Add(label);
        }

        Finish(messages);
        FitWidth(messages, _blockerLabel, _contextFeedback, _exportWarning, _plcPreparationLabel);
        bar.Controls.Add(messages, 0, 1);
        bar.SetColumnSpan(messages, 6);
        return bar;
    }

    // A caption over its controls, as one cell of the run bar.
    private static TableLayoutPanel Group(string? caption, params Control[] controls)
    {
        var group = Column();
        group.AutoSize = true;
        group.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        group.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        group.Margin = new Padding(0, 0, 10, 0);
        if (caption is not null)
        {
            var label = Caption(caption);
            label.Margin = new Padding(0, 0, 0, 4);
            group.Controls.Add(label);
        }

        foreach (var control in controls)
        {
            var cell = control is ComboBox box ? Holder(box) : control;
            cell.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            group.Controls.Add(cell);
        }

        Finish(group);
        return group;
    }

    // An owner-drawn drop-down reaches its real height only after its handle and the display's font scaling exist; an
    // auto-sized cell measured earlier would cut it off. The holder is exactly as tall as the drop-down is now.
    private static Panel Holder(ComboBox box)
    {
        var holder = new Panel { Height = box.Height, Margin = box.Margin, BackColor = Theme.Panel };
        box.Margin = new Padding(0);
        box.Dock = DockStyle.Top;
        holder.Controls.Add(box);
        box.SizeChanged += (_, _) =>
        {
            if (holder.Height != box.Height)
            {
                holder.Height = box.Height;
            }
        };
        return holder;
    }

    private Control BuildCenter()
    {
        _center = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = new Padding(0), BackColor = Theme.Bg };
        _center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _center.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _center.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));
        _center.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));

        // Single-line consolidated Alert Summary Bar (exact compact height; Resume stays exposed here).
        var barRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4, RowCount = 1, BackColor = Color.Transparent,
            Padding = new Padding(10, 4, 6, 4), Margin = new Padding(0),
        };
        barRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        barRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _alertCountChip.Anchor = AnchorStyles.Left;
        _alertCountChip.Margin = new Padding(0, 0, 8, 0);
        _resumeButton.Anchor = AnchorStyles.Right;
        _resumeButton.Margin = new Padding(6, 0, 6, 0);
        _alertDetailsButton.Anchor = AnchorStyles.Right;
        _alertDetailsButton.Margin = new Padding(0);
        barRow.Controls.Add(_alertCountChip, 0, 0);
        barRow.Controls.Add(_alertSummaryText, 1, 0);
        barRow.Controls.Add(_resumeButton, 2, 0);
        barRow.Controls.Add(_alertDetailsButton, 3, 0);
        _alertBar.AutoSize = false;
        _alertBar.Controls.Add(barRow);
        ApplyAlertBarHeight();
        _alertBar.Paint += (_, e) =>
        {
            var (_, _, border) = Theme.Tone(_alertBarTone);
            using var pen = new Pen(border);
            e.Graphics.DrawRectangle(pen, 0, 0, _alertBar.Width - 1, _alertBar.Height - 1);
            using var edge = new SolidBrush(_alertBarTone == Tone.Bad ? Theme.Red : Theme.Amber);
            e.Graphics.FillRectangle(edge, 0, 0, Math.Max(4, PageKit.Px(_alertBar, 4)), _alertBar.Height);
        };
        _center.Controls.Add(_alertBar, 0, 0);

        // Non-pushing Details panel (replaces the stage slot inside _center Row 1 when opened; never auto-opens, never covers START/STOP).
        foreach (var alert in AllAlerts())
        {
            _alerts.Controls.Add(alert);
        }

        Theme.DarkScrollBars(_alertOverlayScroll);
        _alertOverlayScroll.Controls.Add(_alerts);
        var overlayFoot = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.Top,
            Padding = new Padding(10, 6, 10, 6), Margin = new Padding(0),
        };
        _alertOverlayClose.Margin = new Padding(0);
        overlayFoot.Controls.Add(_alertOverlayClose);
        overlayFoot.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawLine(pen, 0, 0, overlayFoot.Width, 0);
        };
        _alertOverlay.Controls.Add(_alertOverlayScroll);
        _alertOverlay.Controls.Add(overlayFoot);
        _alertOverlay.Paint += (_, e) =>
        {
            var (_, _, border) = Theme.Tone(_alertBarTone);
            using var pen = new Pen(border, Math.Max(1, PageKit.Px(_alertOverlay, 1)));
            e.Graphics.DrawRectangle(pen, 0, 0, _alertOverlay.Width - 1, _alertOverlay.Height - 1);
        };

        // Stage: with an image preview folder, show Latest Result (44%) + Camera photo (56%);
        // without a preview folder, give Latest Result 100% width with a compact OCR link bar below (Q2: 1).
        var imagePreview = _preview is FolderPreviewPanel;
        if (imagePreview)
        {
            var stage = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0), BackColor = Theme.Bg };
            stage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
            stage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
            stage.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            stage.Controls.Add(BuildResult(), 0, 0);
            stage.Controls.Add(BuildCamera(), 1, 0);
            _stageContent = stage;
        }
        else
        {
            var stage = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Theme.Bg };
            stage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            stage.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            stage.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var result = BuildResult();
            result.Margin = new Padding(0);
            stage.Controls.Add(result, 0, 0);
            stage.Controls.Add(BuildCompactCameraStrip(), 0, 1);
            _stageContent = stage;
        }

        _stageHost.Controls.Add(_stageContent);
        _stageHost.Controls.Add(_alertOverlay);
        _stageHost.Resize += (_, _) => LayoutAlertOverlay();
        _center.Controls.Add(_stageHost, 0, 1);

        _stripCard.Dock = DockStyle.Fill;
        _stripCard.Margin = new Padding(0, 10, 0, 0);
        _stripCard.SetBody(_strip);
        _center.Controls.Add(_stripCard, 0, 2);

        var counters = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, Margin = new Padding(0, 10, 0, 0), BackColor = Theme.Bg };
        for (var i = 0; i < 5; i++)
        {
            counters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        }

        counters.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foreach (var (card, column) in new[] { (_passCard, 0), (_redCard, 1), (_noReadCard, 2), (_faultCard, 3), (_unconfirmedCard, 4) })
        {
            card.Dock = DockStyle.Fill;
            card.Margin = new Padding(column == 0 ? 0 : 5, 0, column == 4 ? 0 : 5, 0);
            counters.Controls.Add(card, column, 0);
        }

        _center.Controls.Add(counters, 0, 3);
        return _center;
    }

    private void ApplyAlertBarHeight()
    {
        var height = Math.Max(Theme.Touch(this, 54), _alertDetailsButton.Height + PageKit.Px(this, 10));
        if (_alertBar.Height != height)
        {
            _alertBar.Height = height;
        }
    }

    private Alert[] AllAlerts() =>
        [_interlockAlert, _backendAlert, _cameraAlert, _dnAlert, _plcAlert, _plcOpenAlert, _limitsAlert];

    private bool IsRejectAlert(Alert a) => a == _interlockAlert || a == _plcAlert || a == _plcOpenAlert;

    private List<Alert> OrderedAlerts() => AllAlerts().Where(a => a.IsActive)
        .OrderBy(a => ConsoleText.AlertOrder(a.Tone == Tone.Bad, IsRejectAlert(a))).ToList();

    private void FitAlertTitles()
    {
        var active = OrderedAlerts();
        if (active.Count == 0) return;
        string Titles(int n) => string.Join(" · ", active.Take(n).Select(a => a.Title))
            + (active.Skip(n).Any(IsRejectAlert) ? " · Reject warning" : "")
            + (active.Count > n ? $" +{active.Count - n} more" : "");
        var pair = Titles(2);
        _alertSummaryText.Text = TextRenderer.MeasureText(pair, _alertSummaryText.Font).Width <= _alertSummaryText.ClientSize.Width
            ? pair : Titles(1);
    }

    private void UpdateAlertSummary()
    {
        var active = OrderedAlerts();
        if (active.Count == 0)
        {
            _alertBar.Visible = false;
            SetAlertOverlayOpen(false);
            return;
        }

        var bad = active.Count(a => a.Tone == Tone.Bad);
        var warn = active.Count - bad;
        _alertBarTone = bad > 0 ? Tone.Bad : Tone.Warn;
        var (_, back, _) = Theme.Tone(_alertBarTone);
        _alertBar.BackColor = back;

        var badgeText = bad > 0 && warn > 0 ? $"{bad} BAD · {warn} WARN"
            : bad > 0 ? $"{bad} BAD"
            : $"{warn} WARN";
        var chipColours = _alertBarTone == Tone.Bad
            ? (Theme.Hex(0xFFC2C2), Theme.Hex(0x3A0F12), Theme.Red)
            : (Theme.Hex(0xFBBF24), Theme.Hex(0x3F2C06), Theme.Amber);
        _alertCountChip.Show(badgeText, chipColours);

        for (int i = 0; i < active.Count; i++)
            _alerts.Controls.SetChildIndex(active[i], i);
        _alertSummaryText.ForeColor = _alertBarTone == Tone.Bad ? Theme.Hex(0xFFC2C2) : Theme.Hex(0xFDE3A7);
        FitAlertTitles();
        _resultsTip.SetToolTip(_alertSummaryText, string.Join(Environment.NewLine, active.Select(a => $"{a.Title}: {a.Detail}")));

        // Resume Reject output button stays directly exposed whenever interlock is latched.
        _resumeButton.Visible = _interlockAlert.IsActive;
        _alertDetailsButton.Text = _alertOverlayOpen ? "Hide warnings" : $"View warnings ({active.Count})";
        _alertDetailsButton.Kind = _alertBarTone == Tone.Bad ? ButtonKind.Stop : ButtonKind.Warn;
        ApplyAlertBarHeight();
        _alertBar.Visible = true;
        _alertBar.Invalidate();
        if (_alertOverlayOpen)
        {
            LayoutAlertOverlay();
        }
    }

    private void SetAlertOverlayOpen(bool open)
    {
        var activeCount = AllAlerts().Count(a => a.IsActive);
        _alertOverlayOpen = open && activeCount > 0;
        if (_stageContent is not null)
        {
            _stageContent.Visible = !_alertOverlayOpen;
        }

        _alertOverlay.Visible = _alertOverlayOpen;
        if (activeCount > 0)
        {
            _alertDetailsButton.Text = _alertOverlayOpen ? "Hide warnings" : $"View warnings ({activeCount})";
        }

        if (_alertOverlayOpen)
        {
            LayoutAlertOverlay();
        }
    }

    private void LayoutAlertOverlay()
    {
        if (!_alertOverlayOpen || _stageHost.ClientSize.Width <= 0)
        {
            return;
        }

        var innerWidth = Math.Max(120, _alertOverlayScroll.ClientSize.Width - _alertOverlayScroll.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4);
        _alerts.MinimumSize = new Size(innerWidth, 0);
        foreach (Control alert in _alerts.Controls)
        {
            alert.MinimumSize = new Size(innerWidth, 0);
            alert.MaximumSize = new Size(innerWidth, 0);
            alert.Width = innerWidth;
        }

        _alerts.PerformLayout();
        _alertOverlay.Invalidate();
    }

    private Control BuildResult()
    {
        _resultCard.Dock = DockStyle.Fill;
        _resultCard.Margin = new Padding(0, 0, 5, 0);
        _resultBody.AutoScroll = true;
        Theme.DarkScrollBars(_resultBody);
        _resultBody.Padding = new Padding(12, 4, 12, 6);
        _resultWord.Margin = new Padding(0, 1, 0, 0);
        _resultWord.UseMnemonic = false;
        _dispatchChip.Margin = new Padding(0, 2, 0, 2);
        _dispatchText.Margin = new Padding(0, 1, 0, 0);
        _dispatchRow.Controls.Add(_dispatchChip);
        _dispatchRow.Controls.Add(_dispatchText);

        _resultSummary.Dock = DockStyle.Top;
        _resultSummary.AutoSize = true;
        _resultSummary.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _resultSummary.Padding = new Padding(12, 4, 12, 6);
        _resultSummary.Controls.Add(_resultWord);
        _resultSummary.Controls.Add(_dispatchRow);
        Finish(_resultSummary);
        FitWidth(_resultSummary, _dispatchChip, _dispatchText);
        _resultSummary.Resize += (_, _) => FitHeadline();
        _historyLine.Margin = new Padding(0, 6, 0, 0);

        _valueTiles.AutoSize = true;
        _valueTiles.ColumnCount = 2;
        _valueTiles.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _valueTiles.Margin = new Padding(0, 6, 0, 4);
        _valueTiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _valueTiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _valueTiles.Controls.Add(Tile(_scoreCaption, _scoreValue), 0, 0);
        _valueTiles.Controls.Add(Tile(_countCaption, _countValue), 1, 0);

        // The reason (why RED / NO_READ / FAULT) right under the barcode, so it is seen without scrolling; the
        // Score / Count tiles and the context follow.
        _resultBody.Controls.Add(_resultBarcode);
        _resultBody.Controls.Add(_resultLines);
        _resultBody.Controls.Add(_valueTiles);
        _resultBody.Controls.Add(_resultContext);
        _resultBody.Controls.Add(_historyLine);
        Finish(_resultBody);
        FitWidth(_resultBody, _resultBarcode, _resultContext, _historyLine);
        _resultBody.Resize += (_, _) => FitLines();
        _resultLines.ControlAdded += (_, _) => FitLines();

        // Dock order: the bar, then the summary on top; the detail fills (and scrolls in) what is left.
        var divider = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Line };
        var body = new Panel { BackColor = Theme.Panel };
        body.Controls.Add(_resultBody);
        body.Controls.Add(divider);
        body.Controls.Add(_resultSummary);
        body.Controls.Add(_resultBar);
        _resultBody.Dock = DockStyle.Fill;
        _resultCard.SetBody(body);
        return _resultCard;
    }

    // The result word at its size when it fits the summary's width; otherwise the largest size down to 15 pt that fits,
    // and below that it wraps. It stays the largest text on the card.
    private void FitHeadline()
    {
        var width = _resultSummary.ClientSize.Width - _resultSummary.Padding.Horizontal - _resultWord.Margin.Horizontal;
        if (width <= 0)
        {
            return;
        }

        var points = _headlinePoints;
        var font = Theme.Head(points, FontStyle.Bold);
        while (points > 15f && TextRenderer.MeasureText(_resultWord.Text, font).Width > width)
        {
            points -= 1f;
            font = Theme.Head(points, FontStyle.Bold);
        }

        if (!Equals(_resultWord.Font, font))
        {
            _resultWord.Font = font;
        }

        _resultWord.MaximumSize = new Size(width, 0);
        FitSummary();
    }

    // The summary is exactly as tall as what it shows now (a docked auto-size panel may keep an earlier, taller height).
    private void FitSummary()
    {
        if (_resultSummary.Width <= 0)
        {
            return;
        }

        var height = _resultSummary.GetPreferredSize(new Size(_resultSummary.Width, 0)).Height;
        if (_resultSummary.Height != height)
        {
            _resultSummary.AutoSize = false;
            _resultSummary.Height = height;
        }
    }

    // The explanation lines wrap at the width of the result panel.
    private void FitLines()
    {
        var width = Math.Max(80, _resultBody.ClientSize.Width - _resultBody.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
        foreach (Control line in _resultLines.Controls)
        {
            line.MinimumSize = new Size(width, 0);
            line.MaximumSize = new Size(width, 0);
        }
    }

    private Control BuildCamera()
    {
        _cameraCard.Dock = DockStyle.Fill;
        _cameraCard.Margin = new Padding(5, 0, 0, 0);
        var body = new TableLayoutPanel { ColumnCount = 1, RowCount = 5, BackColor = Theme.Panel, Padding = new Padding(12, 10, 12, 10) };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        // The preview area itself says it is a placeholder.
        var notes = Column();
        notes.AutoSize = true;
        notes.Dock = DockStyle.Fill;
        notes.Controls.Add(_ocrLinkNote);
        FitWidth(notes, _ocrLinkNote);
        body.Controls.Add(notes, 0, 0);
        body.Controls.Add(_cameraLabel, 0, 1);
        body.Controls.Add(_preview, 0, 2);
        var ocrCaption = Caption("LAST OCR RESULT");
        body.Controls.Add(ocrCaption, 0, 3);
        body.Controls.Add(_ocrLast, 0, 4);
        FitWidth(body, _cameraLabel, _ocrLast);
        if (_preview is FolderPreviewPanel)
        {
            // OCR link status sits cleanly in the Camera card header Note, giving maximum height to the photo.
            _ocrLinkNote.Visible = false;
            _cameraLabel.Visible = false;
            ocrCaption.Visible = false;
            _ocrLast.Visible = false;
            body.Padding = new Padding(6, 6, 6, 6);
        }
        _cameraCard.SetBody(body);
        return _cameraCard;
    }

    /// <summary>Compact single-row Camera OCR status strip used when no image preview folder is configured.</summary>
    private Control BuildCompactCameraStrip()
    {
        var strip = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 1, BackColor = Theme.Panel,
            Padding = new Padding(8, 5, 10, 5), Margin = new Padding(0, 6, 0, 0),
        };
        strip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        strip.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _ocrLinkNote.Margin = new Padding(0, 0, 12, 0);
        _ocrLinkNote.Anchor = AnchorStyles.Left;
        _ocrLast.AutoSize = false;
        _ocrLast.Dock = DockStyle.Fill;
        _ocrLast.AutoEllipsis = true;
        _ocrLast.TextAlign = ContentAlignment.MiddleRight;
        _ocrLast.Margin = new Padding(0);
        strip.Controls.Add(_ocrLinkNote, 0, 0);
        strip.Controls.Add(_ocrLast, 1, 0);
        strip.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawRectangle(pen, 0, 0, strip.Width - 1, strip.Height - 1);
        };
        return strip;
    }

    private Control BuildFeed()
    {
        var card = new Card("Results") { Dock = DockStyle.Fill, Margin = new Padding(10, 0, 0, 0) };
        card.Header.Visible = false;
        var tabs = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = Theme.Top, Margin = new Padding(0) };
        tabs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        tabs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _liveTab.Dock = DockStyle.Fill;
        _warningsTab.Dock = DockStyle.Fill;
        _liveTab.Margin = new Padding(0);
        _warningsTab.Margin = new Padding(0);
        tabs.Controls.Add(_liveTab, 0, 0);
        tabs.Controls.Add(_warningsTab, 1, 0);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, BackColor = Theme.Panel, Padding = new Padding(8, 6, 8, 6) };
        _refreshButton.AutoSize = true;
        _loadMoreButton.AutoSize = true;
        _loadMoreButton.Enabled = false;
        _warningDetailsButton.Margin = new Padding(0, 0, 6, 0);
        bar.Controls.Add(_warningDetailsButton);
        bar.Controls.Add(_refreshButton);
        bar.Controls.Add(_loadMoreButton);
        _warningsLabel.Text = "Warnings not loaded.";
        _warningsLabel.Dock = DockStyle.Top;
        _warningsLabel.Padding = new Padding(10, 4, 10, 6);
        _warningsPanel.Controls.Add(_warningsList);
        _warningsPanel.Controls.Add(_warningsLabel);
        _warningsPanel.Controls.Add(bar);
        FitWidth(_warningsPanel, _warningsLabel);

        // Touch-friendly DETAILS button + CLEAR + row count / UTC note.
        var resultsBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, WrapContents = true, BackColor = Theme.Panel, Padding = new Padding(8, 6, 8, 6),
        };
        _detailsButton.AutoSize = true;
        _detailsButton.Enabled = false;
        _detailsButton.Margin = new Padding(0, 0, 6, 0);
        _clearResultsButton.AutoSize = true;
        _clearResultsButton.Enabled = false;
        _clearResultsButton.Margin = new Padding(0);
        _resultsInfo.Anchor = AnchorStyles.Left; // no Top: centred on the buttons
        _resultsInfo.Margin = new Padding(10, 0, 0, 0);
        resultsBar.Controls.Add(_detailsButton);
        resultsBar.Controls.Add(_clearResultsButton);
        resultsBar.Controls.Add(_resultsInfo);
        _resultsPanel.Controls.Add(_resultsList);
        _resultsPanel.Controls.Add(resultsBar);

        var body = new Panel { BackColor = Theme.Panel };
        body.Controls.Add(_resultsPanel);
        body.Controls.Add(_warningsPanel);
        body.Controls.Add(tabs);
        card.SetBody(body);
        return card;
    }

    /// <summary>
    /// The dispatch badge; a call this scan made to the FakePLC is marked SIMULATED, so a simulated dispatch is never
    /// read as a real PLC write.
    /// </summary>
    private static DispatchBadge BadgeOf(DispatchOutcome dispatch)
    {
        var badge = DispatchBadge.Of(dispatch);
        return dispatch.Driver == "FakePLC"
               && dispatch.Status is DispatchStatus.Dispatched or DispatchStatus.DispatchFailed or DispatchStatus.Uncertain
            ? badge with { Label = badge.Label + " · SIMULATED" }
            : badge;
    }

    private Control BuildTestBench()
    {
        var page = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, AutoScroll = true, Padding = new Padding(12) };
        Theme.DarkScrollBars(page);
        var header = new Label
        {
            Dock = DockStyle.Top, AutoSize = false, Height = 64, BackColor = Theme.Hex(0x221A04), ForeColor = Theme.Hex(0xFBBF24),
            Font = Theme.Head(12f, FontStyle.Bold), Padding = new Padding(14, 0, 14, 0), TextAlign = ContentAlignment.MiddleLeft,
            Text = "MAINTENANCE & TEST BENCH — synthetic input for testing. Results are still decided by the backend. Not part of production operation.",
        };

        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = Theme.Bg, Padding = new Padding(0, 12, 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));

        var camera = new Card("FakeCamera (synthetic input)") { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
        var cameraBody = Column();
        cameraBody.AutoSize = true;
        cameraBody.Padding = new Padding(12, 10, 12, 12);
        var fields = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0) };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        fields.Controls.Add(Caption("BARCODE / OCR"), 0, 0);
        fields.Controls.Add(Caption("CAMERA SCORE"), 1, 0);
        fields.Controls.Add(Caption("CAMERA COUNT"), 2, 0);
        fields.Controls.Add(_barcodeBox, 0, 1);
        fields.Controls.Add(_scoreBox, 1, 1);
        fields.Controls.Add(_countBox, 2, 1);
        if (_preview is FolderPreviewPanel previewPanel)
        {
            var writeImage = new DarkButton("Write test image", ButtonKind.Neutral, 9f);
            var autoImage = new CheckBox
            {
                Text = "Auto: one image per second", AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(9.5f), Anchor = AnchorStyles.Left,
            };
            var imageTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            writeImage.Click += async (_, _) => await previewPanel.WriteTestImageAsync();
            imageTimer.Tick += async (_, _) => await previewPanel.WriteTestImageAsync();
            autoImage.CheckedChanged += (_, _) => imageTimer.Enabled = autoImage.Checked;
            page.Disposed += (_, _) => imageTimer.Dispose();
            cameraBody.Controls.Add(Buttons(writeImage, autoImage));
            if (previewPanel.UsesImageNumbers)
            {
                var nextNumber = Lbl(9f, Theme.Ink2, text: $"Next image number: {previewPanel.NextTestNumber}");
                var paired = new DarkButton("Emit scan with image", ButtonKind.Neutral, 9f);
                var later = new DarkButton("Emit scan, image later (1 s)", ButtonKind.Neutral, 9f);
                var missing = new DarkButton("Emit scan without image", ButtonKind.Neutral, 9f);
                var simulating = false;
                async Task EmitImageScan(int kind)
                {
                    if (simulating)
                    {
                        return;
                    }

                    simulating = true;
                    paired.Enabled = false;
                    later.Enabled = false;
                    missing.Enabled = false;
                    try
                    {
                        var number = previewPanel.ReserveTestNumber();
                        nextNumber.Text = $"Next image number: {previewPanel.NextTestNumber}";
                        if (kind == 0 && !await previewPanel.WriteTestImageAsync(number))
                        {
                            return;
                        }

                        var segments = _lineBox.Text.TrimEnd('\r', '\n').Split(';')
                            .Where(segment => !segment.StartsWith(previewPanel.NumberField + "=", StringComparison.Ordinal));
                        var line = string.Join(";", segments) + $";{previewPanel.NumberField}={number}";
                        var emission = _console.EmitFrame(line);
                        if (emission?.Scan is not { } scan)
                        {
                            _feedbackLabel.Text = "Start production and provide a valid Camera line before emitting a scan.";
                            return;
                        }

                        var processing = ProcessScanAsync(scan);
                        if (kind == 1)
                        {
                            await Task.Delay(1000);
                            if (!IsDisposed)
                            {
                                await previewPanel.WriteTestImageAsync(number);
                            }
                        }

                        await processing;
                    }
                    finally
                    {
                        simulating = false;
                        if (!page.IsDisposed)
                        {
                            paired.Enabled = true;
                            later.Enabled = true;
                            missing.Enabled = true;
                        }
                    }
                }

                paired.Click += async (_, _) => await EmitImageScan(0);
                later.Click += async (_, _) => await EmitImageScan(1);
                missing.Click += async (_, _) => await EmitImageScan(2);
                imageTimer.Tick += (_, _) => nextNumber.Text = $"Next image number: {previewPanel.NextTestNumber}";
                writeImage.Click += (_, _) => nextNumber.Text = $"Next image number: {previewPanel.NextTestNumber}";
                cameraBody.Controls.Add(nextNumber);
                cameraBody.Controls.Add(Buttons(paired, later, missing));
            }
        }
        cameraBody.Controls.Add(fields);
        cameraBody.Controls.Add(Buttons(_scanButton));
        cameraBody.Controls.Add(Caption("CAMERA LINE"));
        cameraBody.Controls.Add(_lineBox);
        cameraBody.Controls.Add(Buttons(_lineButton, _disconnectButton, _malformedButton));
        cameraBody.Controls.Add(_feedbackLabel);
        FitWidth(cameraBody, _feedbackLabel);
        camera.SetBody(cameraBody);

        var plc = new Card("FakePLC (synthetic, in memory)") { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
        var plcBody = Column();
        plcBody.AutoSize = true;
        plcBody.Padding = new Padding(12, 10, 12, 12);
        plcBody.Controls.Add(_plcModeLabel);
        plcBody.Controls.Add(_plcSignalLabel);
        var fake = Column();
        fake.AutoSize = true;
        fake.Dock = DockStyle.Top;
        _plcBox.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        fake.Controls.Add(Caption("OUTCOME OF THE NEXT CALLS"));
        fake.Controls.Add(_plcBox);
        fake.Controls.Add(Caption("DELAY (MS)"));
        fake.Controls.Add(_plcDelayBox);
        fake.Controls.Add(Lbl(9f, Theme.Ink3, body: true, text: "Success → DISPATCHED · Failure → DISPATCH_FAILED · Timeout → UNCERTAIN. Nothing is written to a PLC."));
        _fakePlcBody.Controls.Add(fake);
        _fakePlcHidden.Text = "FakePLC settings are hidden: MX Component is selected. They apply to the FakePLC only.";
        plcBody.Controls.Add(_fakePlcBody);
        plcBody.Controls.Add(_fakePlcHidden);
        FitWidth(plcBody, _plcModeLabel, _plcSignalLabel, _fakePlcHidden);
        plc.SetBody(plcBody);

        grid.Controls.Add(camera, 0, 0);
        grid.Controls.Add(plc, 1, 0);
        page.Controls.Add(grid);
        page.Controls.Add(header);
        return page;
    }

    // --- small builders ---------------------------------------------------------------------------

    private static TableLayoutPanel Column() => new()
    {
        ColumnCount = 1, BackColor = Theme.Panel, Margin = new Padding(0), GrowStyle = TableLayoutPanelGrowStyle.AddRows,
        ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) },
    };

    private static Label Lbl(float points, Color colour, bool bold = false, bool body = false, string text = "") => new()
    {
        AutoSize = true, Text = text, ForeColor = colour, Margin = new Padding(0, 2, 0, 2),
        Font = body ? Theme.Body(points, bold ? FontStyle.Bold : FontStyle.Regular) : Theme.Head(points, bold ? FontStyle.Bold : FontStyle.Regular),
    };

    /// <summary>
    /// Ends a column: its rows keep their height at the top; the space left over goes to a last, empty, auto-sized row.
    /// (A percent row there would stop the column from scrolling when its content is taller than the column.)
    /// </summary>
    private static void Finish(TableLayoutPanel column)
    {
        foreach (Control control in column.Controls)
        {
            if ((control.Anchor & (AnchorStyles.Left | AnchorStyles.Right)) == (AnchorStyles.Left | AnchorStyles.Right)
                && (control.Anchor & (AnchorStyles.Top | AnchorStyles.Bottom)) == 0)
            {
                control.Anchor |= AnchorStyles.Top;
            }
        }

        var rows = column.Controls.Count;
        column.RowStyles.Clear();
        for (var i = 0; i < rows; i++)
        {
            column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        column.RowCount = rows + 1;
        column.Controls.Add(new Panel { Height = 0, Width = 0, Margin = new Padding(0), BackColor = column.BackColor }, 0, rows);
    }

    // Time, Barcode, Status and Reject fit cleanly inside the visible width with zero horizontal scrolling.
    private void FitWarningColumns()
    {
        var width = _warningsList.ClientSize.Width - 2;
        if (width < 100 || _warningsList.Columns.Count < 4)
        {
            return;
        }

        var w0 = (int)(width * 0.25);
        var w1 = (int)(width * 0.26);
        var w2 = (int)(width * 0.22);
        _warningsList.Columns[0].Width = w0;
        _warningsList.Columns[1].Width = w1;
        _warningsList.Columns[2].Width = w2;
        _warningsList.Columns[3].Width = Math.Max(40, width - w0 - w1 - w2);
    }

    /// <summary>
    /// The details of one Reject warning (double-click, Enter or DETAILS): what the warning is, the reject state and
    /// times, and the camera picture from the image archive when it was saved. Changes nothing.
    /// </summary>
    private void ShowWarningDetails()
    {
        if (_warningsList.SelectedItems.Count == 0 || _warningsList.SelectedItems[0].Tag is not RowLook { Payload: RejectRequestResponse warning })
        {
            return;
        }

        var noRead = warning.Reasons.Count == 0;
        var status = noRead ? ScanRowStatus.NoRead : ScanRowStatus.Red;
        var statusText = noRead ? "NO_READ" : "RED";
        string Time(DateTimeOffset? at) => at is { } t
            ? $"{t.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}  ({t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} UTC)"
            : "";
        var warningText = warning.Warning switch
        {
            RejectWarning.NotDispatched => "NOT_DISPATCHED: no Reject request was sent to the PLC.",
            RejectWarning.OutcomeUncertain => "OUTCOME_UNCERTAIN: a Reject request was sent, but whether the PLC took it is not known.",
            RejectWarning.DispatchFailed => "DISPATCH_FAILED: the Reject request to the PLC failed.",
            _ => "",
        };
        var details = new ScanDetails(
            status,
            statusText,
            warning.Barcode,
            warning.CreatedAt,
            warning.SourceEventId,
            [
                new DetailGroup("Reject warning", [
                    new DetailLine("Warning", warningText),
                    new DetailLine("Reject state", ScanRow.StateText(warning.State)),
                    new DetailLine("Result", noRead ? "NO_READ (no barcode was read; the product is rejected)" : "RED"),
                    new DetailLine("RED reasons", noRead ? "" : string.Join(", ", warning.Reasons.Select(ScanRow.ReasonText))),
                ]),
                new DetailGroup("Camera", [
                    new DetailLine("Barcode", warning.Barcode.Length == 0 ? "(none)" : warning.Barcode, Mono: true),
                ]),
                new DetailGroup("Time", [
                    new DetailLine("Created", Time(warning.CreatedAt)),
                    new DetailLine("Dispatch started", Time(warning.DispatchStartedAt)),
                    new DetailLine("Dispatch result", Time(warning.DispatchResultAt)),
                ]),
                new DetailGroup("Record", [
                    new DetailLine("Source event ID", warning.SourceEventId.ToString(), Mono: true),
                    new DetailLine("Dispatch attempt", warning.DispatchAttemptId?.ToString() ?? "", Mono: true),
                    new DetailLine("Full record", "HISTORY: search by the Barcode or the time."),
                ]),
            ]);
        using var dialog = new ScanDetailsDialog(details, _archive);
        dialog.ShowDialog(this);
    }

    private void FitResultColumns()
    {
        var width = _resultsList.ClientSize.Width - 2;
        if (width < 100 || _resultsList.Columns.Count < 4)
        {
            return;
        }

        var w0 = (int)(width * 0.21);
        var w1 = (int)(width * 0.29);
        var w2 = (int)(width * 0.19);
        var w3 = Math.Max(40, width - w0 - w1 - w2);
        _resultsList.Columns[0].Width = w0;
        _resultsList.Columns[1].Width = w1;
        _resultsList.Columns[2].Width = w2;
        _resultsList.Columns[3].Width = w3;
    }

    private static Label Caption(string text) => new()
    {
        AutoSize = true, Text = text, ForeColor = Theme.Ink3, Font = Theme.Head(8.5f, FontStyle.Bold), Margin = new Padding(0, 10, 0, 4),
    };

    private static TextBox Input(string text, bool mono = false) => new()
    {
        Text = text, BackColor = Theme.Well, ForeColor = Theme.Ink, BorderStyle = BorderStyle.FixedSingle,
        Font = mono ? Theme.Mono(11f) : Theme.Head(11f), Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0),
    };

    private static FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 10, 0, 0), Anchor = AnchorStyles.Left | AnchorStyles.Right };
        foreach (var button in buttons)
        {
            button.AutoSize = true;
            button.Margin = new Padding(0, 0, 8, 6);
            row.Controls.Add(button);
        }

        return row;
    }

    private static Panel Tile(string caption, Label value) => Tile(new Label
    {
        AutoSize = true, Text = caption, ForeColor = Theme.Ink3, Font = Theme.Head(8.5f, FontStyle.Bold), Margin = new Padding(0),
    }, value);

    private static Panel Tile(Label caption, Label value)
    {
        var tile = new TableLayoutPanel
        {
            AutoSize = true, ColumnCount = 1, BackColor = Theme.Well, Dock = DockStyle.Fill, Padding = new Padding(10, 6, 10, 6),
            Margin = new Padding(0, 0, 6, 0),
        };
        caption.Margin = new Padding(0);
        value.Margin = new Padding(0, 2, 0, 0);
        tile.Controls.Add(caption, 0, 0);
        tile.Controls.Add(value, 0, 1);
        // A narrow tile wraps its caption instead of cutting it (EXPECTED COUNT at 300 %).
        tile.Resize += (_, _) => caption.MaximumSize = new Size(Math.Max(20, tile.ClientSize.Width - tile.Padding.Horizontal), 0);
        return tile;
    }

    /// <summary>Wrapping labels as wide as their container's content area.</summary>
    private static void FitWidth(Control host, params Label[] labels)
    {
        void Fit()
        {
            var scroll = host is ScrollableControl { VerticalScroll.Visible: true } ? SystemInformation.VerticalScrollBarWidth : 0;
            var width = Math.Max(60, host.ClientSize.Width - host.Padding.Horizontal - scroll);
            foreach (var label in labels)
            {
                var w = Math.Max(40, width - label.Margin.Horizontal);
                label.MaximumSize = new Size(w, 0);
                if (label is NoteLabel)
                {
                    label.MinimumSize = new Size(w, 0);
                }
            }
        }

        host.Resize += (_, _) => Fit();
        Fit();
    }

    /// <summary>A banner in the centre column: hidden while it has nothing to say.</summary>
    private sealed class Alert : TableLayoutPanel
    {
        private readonly Label _title = new() { AutoSize = true, Font = Theme.Head(10.5f, FontStyle.Bold), Margin = new Padding(0) };
        private readonly Label _text = new() { AutoSize = true, Font = Theme.Body(9f), Margin = new Padding(0, 2, 0, 0) };
        private Tone _tone;

        public Alert(Tone tone)
        {
            ColumnCount = 2;
            RowCount = 2;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0, 0, 0, 8);
            Padding = new Padding(14, 8, 10, 8);
            Visible = false;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Controls.Add(_title, 0, 0);
            Controls.Add(_text, 0, 1);
            Tone = tone;
            Resize += (_, _) =>
            {
                var w = Math.Max(80, Width - Padding.Horizontal - (GetControlFromPosition(1, 0)?.Width ?? 0) - 12);
                _title.MaximumSize = new Size(w, 0);
                _text.MaximumSize = new Size(w, 0);
            };
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Tone Tone
        {
            get => _tone;
            set
            {
                _tone = value;
                var (fore, back, _) = Theme.Tone(value);
                BackColor = back;
                _text.ForeColor = fore;
                _title.ForeColor = value == Tone.Bad ? Theme.Hex(0xFF8A8A) : Theme.Hex(0xFBBF24);
                Invalidate();
            }
        }

        public string Title => _title.Text;

        public string Detail => _text.Text;

        public bool IsActive { get; private set; }

        public event EventHandler? Changed;

        /// <summary>Shows the banner with this text, or hides it when the text is null or empty.</summary>
        public void Set(string title, string? text)
        {
            _title.Text = title;
            _text.Text = text ?? "";
            IsActive = !string.IsNullOrEmpty(text);
            Visible = IsActive;
            AccessibleName = title;
            AccessibleDescription = text;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var (_, _, border) = Theme.Tone(_tone);
            using var pen = new Pen(border);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            using var edge = new SolidBrush(_tone == Tone.Bad ? Theme.Red : Theme.Amber);
            e.Graphics.FillRectangle(edge, 0, 0, Math.Max(4, Padding.Left / 3), Height);
        }
    }
}
