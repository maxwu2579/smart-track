using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Logging;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// Main window (R2.1 shell): the top bar with the pages (Console, Profiles, Batches, History, Settings; Settings holds
/// Camera, PLC, Fixed Fields and Diagnostics), the device modes, the Factory selector shared by the
/// operator areas and the clock; the pages; and the status rail (backend, Camera link, image preview, Reject
/// output, interlock, History, local log, last fault; what does not fit is listed under STATUS). Presentation only:
/// everything else is asked of ClientCore. The Maintenance and Test Bench is not part of this window: it is reached only
/// through the separate test entry (started with --test-bench, see <see cref="ClientLaunch"/>).
/// Every page is created once and only shown or hidden, so moving between pages subscribes nothing again. The pages the
/// window does not show first are created when they are first opened (<see cref="DeferredPage{T}"/>): creating every
/// page took most of the start.
/// </summary>
public partial class MainForm : Form
{
    private readonly BackendHealthClient _healthClient;
    private readonly FileLogStatus _logStatus;
    private readonly BackendLink _link;
    private readonly ProductionConsole _console;
    private readonly ProductionConsoleView _consoleView;
    private string? _factoryHint;
    private readonly DeferredPage<ProductProfilesView> _profilesPage;
    private readonly ScannerInputReader _scannerInputReader;
    private readonly System.Windows.Forms.Timer _scannerTimer;
    private readonly HistoryView _historyView;
    // Settings › PLC and Settings › Diagnostics: fed from what the window already has.
    private readonly SystemPlcView _systemView = new();
    private readonly DiagnosticsView _diagnosticsView = new();
    private readonly SettingsView _settingsView = new();
    private Action _refreshDevicePermissions = () => { };
    private readonly TimeProvider _time;
    private readonly ClientOptions _options;
    private readonly RejectInterlock _interlock;
    private readonly PlcManualTest _manualTest;
    private readonly PlcStatusView _plcStatus;
    private readonly PlcOptions _plcOptions;
    private readonly bool _mxAvailable;
    private readonly bool _testEntry;
    private readonly CancellationTokenSource _closing = new();
    private string _lastCheck = "none yet";
    private bool _checking;
    private bool _closed;
    private readonly Queue<string> _recentFaults = new();

    /// <summary>No-login edition: every page is open while the backend business connection exists.</summary>
    private void RenderPages()
    {
        _benchButton.Visible = _testEntry;
        foreach (var key in _settingsView.Keys) _settingsView.SetTabVisible(key, CanOpenPage(key));
        _refreshDevicePermissions();
        _railLayout = "";
        LayoutNav();
        LayoutRail();
    }

    // --- shell ------------------------------------------------------------------------------------
    private readonly TableLayoutPanel _top = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 7, RowCount = 1, BackColor = Theme.Top, Padding = new Padding(0) };
    private readonly BrandLabel _brand = new() { Text = "Smart Track", Suffix = "V2", ForeColor = Theme.Ink, Font = Theme.BrandFont(15f), SuffixFont = Theme.Body(10.5f), Anchor = AnchorStyles.Left, Margin = new Padding(14, 0, 14, 0) };
    private readonly FlowLayoutPanel _nav = new() { AutoSize = true, WrapContents = false, Margin = new Padding(0), BackColor = Theme.Top, Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Bottom };
    private readonly FlowLayoutPanel _badges = new() { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 8, 0), Anchor = AnchorStyles.Right, BackColor = Theme.Top };
    private readonly Chip _cameraBadge = new(9f);
    private readonly DarkButton _factoryButton = new("FACTORY ▾", ButtonKind.Neutral, 10f) { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 6, 10, 6) };
    private readonly DarkButton _helpButton = new("HELP ▾", ButtonKind.Neutral, 10f) { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 6, 10, 6) };
    private readonly ContextMenuStrip _helpMenu = new() { Renderer = new ToolStripProfessionalRenderer(new DarkMenuColours()), ShowImageMargin = false };
    private readonly Label _clock = new() { AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Head(15f, FontStyle.Bold), Anchor = AnchorStyles.Right, Margin = new Padding(0, 0, 14, 0) };
    private readonly Label _notice = new() { Dock = DockStyle.Top, AutoSize = true, Visible = false, Font = Theme.Body(9.5f, FontStyle.Bold), Padding = new Padding(14, 6, 14, 6) };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    private readonly TableLayoutPanel _rail = new() { Dock = DockStyle.Bottom, ColumnCount = 10, RowCount = 1, BackColor = Theme.Top, Height = 54, Padding = new Padding(0) };
    private readonly RailItem _backendItem = new("Server");
    private readonly DarkButton _checkButton = new("Test server connection", ButtonKind.Neutral, 8.5f) { AutoSize = true, Margin = new Padding(2, 5, 6, 5) };
    private readonly RailItem _cameraItem = new("Camera");
    private readonly RailItem _rejectItem = new("PLC");
    private readonly RailItem _historyItem = new("History");
    private readonly RailItem _logItem = new("Log");
    private readonly RailItem _faultItem = new("Last fault");
    private readonly DarkButton _benchButton = new("TEST BENCH", ButtonKind.Bench, 9.5f) { AutoSize = true, Margin = new Padding(0), Dock = DockStyle.Fill };
    private readonly ContextMenuStrip _factoryMenu = new() { Renderer = new ToolStripProfessionalRenderer(new DarkMenuColours()), ShowImageMargin = false, ShowCheckMargin = true };
    private readonly ToolTip _tips = new() { InitialDelay = 300 };
    private readonly Dictionary<string, (Panel Page, DarkButton? Button)> _pages = [];
    // Overflow entries: pages that do not fit the top bar, status items that do not fit the rail.
    private readonly DarkButton _moreButton = new("MORE ▾", ButtonKind.Nav, 10f) { AutoSize = true, Margin = new Padding(0), Padding = new Padding(12, 0, 12, 0), TouchHeight = 56, Visible = false };
    private readonly ContextMenuStrip _moreMenu = new() { Renderer = new ToolStripProfessionalRenderer(new DarkMenuColours()), ShowImageMargin = false, ShowCheckMargin = true };
    private readonly DarkButton _statusButton = new("STATUS ▾", ButtonKind.Neutral, 8.5f) { AutoSize = true, Margin = new Padding(2, 5, 2, 5), Visible = false };
    private readonly ContextMenuStrip _statusMenu = new() { Renderer = new ToolStripProfessionalRenderer(new DarkMenuColours()), ShowImageMargin = false };
    private readonly List<string> _navHidden = [];
    private readonly List<RailItem> _railHidden = [];
    private string _railLayout = "";
    private string _page = "";
    private bool _noticeShown;

    public MainForm(
        BackendHealthClient healthClient,
        IOptions<ClientOptions> options,
        FileLogStatus logStatus,
        BackendLink link,
        TimeProvider time,
        ProductionConsole console,
        ProductionConsoleView consoleView,
        PageFactory<ProductProfilesView> profilesView,
        PageFactory<BatchesView> batchesView,
        PageFactory<FixedFieldsView> fixedFieldsView,
        HistoryView historyView,
        PageFactory<CameraSettingsView> cameraSettingsView,
        RejectInterlock interlock,
        IOptions<PlcOptions> plcOptions,
        IMxComponentSessionFactory mxComponent,
        PlcFieldConfiguration plcField,
        PlcManualTest manualTest,
        ClientLaunch? launch = null,
        CameraFeed? cameraFeed = null,
        Microsoft.Extensions.Logging.ILogger<MainForm>? logger = null,
        IOptions<CameraOptions>? cameraOptions = null,
        PageFactory<ExportTemplatesView>? exportTemplatesView = null,
        CameraLineLog? cameraLineLog = null,
        PageFactory<AuditLogView>? auditLogView = null,
        AuditReporter? auditReporter = null,
        PageFactory<SapMappingsView>? sapMappingsView = null,
        PageFactory<ProductionDataView>? productionDataView = null,
        PageFactory<MachineView>? machineView = null,
        PageFactory<MachineLinkView>? machineLinkView = null,
        PageFactory<MachineProfilesView>? machineProfilesView = null,
        PageFactory<ImageArchiveSettingsView>? imageArchiveView = null)
    {
        _healthClient = healthClient;
        _logStatus = logStatus;
        _link = link;
        _time = time;
        _console = console;
        _consoleView = consoleView;
        _profilesPage = new(profilesView.Create);
        _scannerInputReader = new ScannerInputReader(time.TimestampFrequency);
        _historyView = historyView;
        _options = options.Value;
        _interlock = interlock;
        _plcOptions = plcOptions.Value;
        _plcStatus = PlcStatusView.Describe(_plcOptions, mxComponent);
        // A registry read only (whether ActUtlType is registered); never creates or calls anything.
        _mxAvailable = _plcStatus.RealPlc && mxComponent.IsAvailable(out _);
        _testEntry = launch?.TestBench == true;
        InitializeComponent();
        // The AuraPlex triangle (the program icon) in the title bar and on the taskbar.
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath) ?? Icon;
        KeyPreview = true;
        KeyPress += MainForm_KeyPress;
        _scannerTimer = new System.Windows.Forms.Timer(components!) { Interval = 10 };
        _scannerTimer.Tick += ScannerTimer_Tick;
        if (_testEntry)
        {
            Text += " — TEST ENTRY (Maintenance and Test Bench)";
        }

        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        BuildShell();

        AddPage("console", "CONSOLE", consoleView);
        DeferredPage<MachineView>? machinePage = null;
        if (machineView is not null)
        {
            machinePage = new DeferredPage<MachineView>(machineView.Create);
            AddPage("machine", "MACHINE", machinePage);
        }
        AddPage("profiles", "PRODUCTS", _profilesPage);
        AddPage("batches", "BATCHES", new DeferredPage<BatchesView>(batchesView.Create,
            batches => batches.OpenConsoleRequested += (_, _) => ShowPage("console")));
        AddPage("history", "HISTORY", historyView);
        // Settings: one top-bar page; its sections are reached by their keys too (the rail opens them directly).
        _settingsView.PageRequested += (_, key) => ShowPage(key);
        var cameraPage = new DeferredPage<CameraSettingsView>(cameraSettingsView.Create,
            camera => camera.BindPermission(() => _options.BusinessApiEnabled));
        _systemView.BindPermission(() => _options.BusinessApiEnabled);
        // A Camera page not built yet takes the permission when it is built.
        _refreshDevicePermissions = () => { cameraPage.Built?.RefreshPermission(); _systemView.RefreshFieldSettings(); _systemView.RefreshManualTest(); };
        _settingsView.Add("camera", "CAMERA", cameraPage);
        if (imageArchiveView is not null)
        {
            _settingsView.Add("image-archive", "IMAGE ARCHIVE", new DeferredPage<ImageArchiveSettingsView>(imageArchiveView.Create));
        }
        _settingsView.Add("system", "PLC", _systemView);
        _settingsView.Add("fixed", "FIXED FIELDS", new DeferredPage<FixedFieldsView>(fixedFieldsView.Create));
        if (auditLogView is not null)
        {
            _settingsView.Add("audit", "AUDIT LOG", new DeferredPage<AuditLogView>(auditLogView.Create));
        }
        if (auditReporter is not null)
        {
            // Saved PLC settings are reported by name (never by value) to the audit log.
            _systemView.BindAudit(auditReporter);
        }
        if (machineLinkView is not null)
        {
            // The MACHINE page's layout is edited from here (the page itself is what customers see).
            _settingsView.Add("machine-link", "MACHINE LINK", new DeferredPage<MachineLinkView>(machineLinkView.Create,
                link => link.EditPageRequested += async (_, _) =>
                {
                    if (machinePage is null)
                    {
                        return;
                    }

                    await ShowPageAsync("machine");
                    machinePage.Page.StartEditing();
                }));
        }
        if (machineProfilesView is not null)
        {
            _settingsView.Add("machine-profiles", "MACHINE PROFILES", new DeferredPage<MachineProfilesView>(machineProfilesView.Create));
        }
        _settingsView.Add("diagnostics", "DIAGNOSTICS", _diagnosticsView);
        if (exportTemplatesView is not null)
        {
            _settingsView.Add("export-templates", "EXPORT TEMPLATES", new DeferredPage<ExportTemplatesView>(exportTemplatesView.Create));
        }
        if (sapMappingsView is not null)
        {
            _settingsView.Add("sap-mappings", "SAP MAPPINGS", new DeferredPage<SapMappingsView>(sapMappingsView.Create));
        }
        if (productionDataView is not null)
        {
            _settingsView.Add("production-data", "PRODUCTION DATA", new DeferredPage<ProductionDataView>(productionDataView.Create));
        }
        AddPage("settings", "SETTINGS", _settingsView);
        if (_testEntry)
        {
            AddPage("bench", null, consoleView.TestBench);
        }

        _systemView.OpenConsoleRequested += (_, _) => ShowPage("console");
        _diagnosticsView.CheckBackendRequested += async (_, _) => await CheckBackendAsync(manual: true);
        var diagnosticsState = string.IsNullOrEmpty(_options.StateDirectory) ? ProfileSaveGuard.DefaultDirectory : _options.StateDirectory;
        var installation = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        _diagnosticsView.ConfigureExport(() =>
        {
            var snapshot = new DiagnosticsSnapshot();
            snapshot.Values["Snapshot"] = "Current client runtime";
            snapshot.Values["Version"] = typeof(MainForm).Assembly.GetName().Version?.ToString() ?? "unknown";
            snapshot.Values["StateDirectory"] = diagnosticsState;
            if (cameraFeed is not null)
            {
                snapshot.Camera(cameraFeed.Active, cameraOptions?.Value);
            }
            snapshot.Plc(_plcOptions);
            snapshot.Values["PLC.Interlock"] = _interlock.IsLatched ? "latched" : "not latched";
            snapshot.Values["Backend.Address"] = _options.ApiBaseUrl;
            snapshot.Values["Backend.LastCheck"] = _lastCheck + "; " + BackendStatus.Describe(_link, _time.GetUtcNow()).Text;
            snapshot.Faults.AddRange(_recentFaults);
            return snapshot;
        }, diagnosticsState, installation, logger);
        _diagnosticsView.ConfigureCameraLines(cameraLineLog);
        _systemView.ShowPlc(_plcStatus, _plcOptions, _mxAvailable);
        _systemView.BindFieldSettings(plcField, _console, _plcOptions);
        _manualTest = manualTest;
        _systemView.BindManualTest(manualTest, time, _closing.Token);
        _nav.Controls.Add(_moreButton);
        _moreButton.Click += (_, _) => ShowMoreMenu();
        _moreButton.AccessibleName = "MORE pages";
        _statusButton.Click += (_, _) => ShowStatusMenu();
        _statusButton.AccessibleName = "More status";
        ShowPage("console");

        if (!_options.BusinessApiEnabled)
        {
            ShowNotice("No backend business connection is configured (no station credential). The operator areas are inactive.", Tone.Warn);
            _factoryButton.Enabled = false;
        }

        _console.Changed += Console_Changed;
        _link.Changed += Link_Changed;
        _interlock.Changed += Interlock_Changed;
        _manualTest.Changed += ManualTest_Changed;
        _consoleView.StatusChanged += ConsoleView_StatusChanged;
        _consoleView.CreateProductRequested += ConsoleView_CreateProductRequested;
        RenderPages();
        RenderContext();
        ShowInfo();
        ShowStatus();
        ShowRail();
    }

    private async void ConsoleView_CreateProductRequested(object? sender, string code)
    {
        await ShowPageAsync("profiles");
        if (_page == "profiles" && CanOpenPage("profiles"))
        {
            _profilesPage.Page.PrepareCreateProduct(code);
        }
    }

    // --- shell ------------------------------------------------------------------------------------

    private void BuildShell()
    {
        SuspendLayout();
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _top.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawLine(pen, 0, _top.Height - 1, _top.Width, _top.Height - 1);
        };
        // The window notice (for example "The Factories could not be read") sits in the top bar's right corner, left of the
        // simulation badge, instead of a full-width bar. One badge, shown only while a simulated device is in use; the real
        // devices' state is on the rail.
        _notice.Dock = DockStyle.None;
        _notice.Anchor = AnchorStyles.Right;
        _notice.Margin = new Padding(0, 0, 8, 0);
        _notice.Padding = new Padding(10, 5, 10, 5);
        _cameraBadge.Margin = new Padding(0);
        _badges.Controls.Add(_notice);
        _badges.Controls.Add(_cameraBadge);
        _top.Controls.Add(_brand, 0, 0);
        _top.Controls.Add(_nav, 1, 0);
        _top.Controls.Add(_badges, 3, 0);
        _top.Controls.Add(_factoryButton, 4, 0);
        _top.Controls.Add(_clock, 6, 0);
        _factoryButton.Click += (_, _) => ShowFactoryMenu();
        _factoryButton.AccessibleName = "Factory";
        _top.Controls.Add(_helpButton, 5, 0);
        _helpButton.Click += (_, _) => ShowHelpMenu();
        _helpButton.AccessibleName = "Help";
        _tips.SetToolTip(_helpButton, "User manual (PDF) / 使用说明");

        _rail.ColumnCount = 11;
        for (var i = 0; i < 11; i++)
        {
            _rail.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }

        _rail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _rail.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawLine(pen, 0, 0, _rail.Width, 0);
        };
        // The TEST BENCH button only in the separate test entry; the production window has none.
        // Six items: the Reject interlock is part of the PLC item; the image preview (no interface yet) is not shown.
        var items = new Control[] { _backendItem, _checkButton, _cameraItem, _rejectItem, _historyItem, _logItem, _faultItem, _statusButton }
            .Concat(_testEntry ? [_benchButton] : Array.Empty<Control>()).ToArray();
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i] is RailItem rail)
            {
                rail.Tip = _tips;
            }

            _rail.Controls.Add(items[i], i, 0);
        }

        _checkButton.Click += CheckButton_Click;
        _benchButton.Click += (_, _) => ShowPage(_page == "bench" ? "console" : "bench");
        _benchButton.AccessibleName = "Maintenance and Test Bench";
        foreach (var (item, page) in new (RailItem, string)[]
                 {
                     (_backendItem, "diagnostics"), (_cameraItem, "camera"), (_rejectItem, "system"),
                     (_historyItem, "history"), (_logItem, "diagnostics"), (_faultItem, "console"),
                 })
        {
            item.Cursor = Cursors.Hand;
            item.Click += (_, _) => ShowPage(page);
        }

        // Docking order: the content fills what the bars leave.
        Controls.Add(_content);
        Controls.Add(_top);
        Controls.Add(_rail);
        ResumeLayout(false);
    }

    private void AddPage(string key, string? title, Control view)
    {
        var page = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Theme.Bg };
        view.Dock = DockStyle.Fill;
        page.Controls.Add(view);
        _content.Controls.Add(page);
        if (_pages.Count == 0)
        {
            PageKit.FitHiddenPages(_content);
        }
        DarkButton? button = null;
        if (title is not null)
        {
            button = new DarkButton(title, ButtonKind.Nav, 10f) { AutoSize = true, Margin = new Padding(0), Padding = new Padding(14, 0, 14, 0), TouchHeight = 56, UseMnemonic = false };
            button.Click += (_, _) => ShowPage(key);
            _nav.Controls.Add(button);
        }

        _pages[key] = (page, button);
    }

    /// <summary>
    /// No-login edition: every page is open. Without a business API (no station credential) only the
    /// Console and the read-only Diagnostics stay open, so support can still check the station.
    /// </summary>
    private bool CanOpenPage(string key) => _options.BusinessApiEnabled || key is "console" or "machine" or "machine-link" or "machine-profiles" or "settings" or "diagnostics";

    private long _navigationGeneration;

    private async void ShowPage(string key) => await ShowPageAsync(key);

    private async Task ShowPageAsync(string key)
    {
        var generation = ++_navigationGeneration;
        // The chosen button lights up and the pointer waits at once: building and painting a page can take a moment.
        var target = _settingsView.Has(key) ? "settings" : key;
        if (_pages.TryGetValue(target, out var chosen) && chosen.Button is { } pressed)
        {
            pressed.Selected = true;
            pressed.Update();
        }

        try
        {
            await Task.Yield();
            if (_closed || generation != _navigationGeneration) return;
            Cursor.Current = Cursors.WaitCursor;
            if (!CanOpenPage(key)) { DisplayPage("console"); return; }
            DisplayPage(key);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        finally
        {
            if (!_closed && generation == _navigationGeneration)
            {
                // Whatever was shown in the end, the buttons say so (also after a refused or superseded choice).
                foreach (var (name, (_, button)) in _pages)
                {
                    if (button is not null) button.Selected = name == _page;
                }

                _settingsView.Mark(_settingsView.Current);
            }
        }
    }

    private void DisplayPage(string key)
    {
        if (!CanOpenPage(key) || (_settingsView.Has(key) && !CanOpenPage("settings")))
        {
            ShowNotice("This page needs the backend business connection.", Tone.Warn);
            return;
        }

        // A Settings section: shown inside the Settings page.
        if (_settingsView.Has(key))
        {
            _settingsView.Show(key);
            key = "settings";
        }

        if (_page == key || !_pages.ContainsKey(key))
        {
            return;
        }

        if (key != "console")
        {
            ResetScannerInput();
        }

        _page = key;
        // The old page is hidden first, then the new one shown with a single layout (PageKit.SetVisible).
        foreach (var (name, (page, button)) in _pages.OrderBy(pair => pair.Key == key))
        {
            PageKit.SetVisible(page, name == key);
            if (button is not null)
            {
                button.Selected = name == key;
            }
        }

        _benchButton.Text = key == "bench" ? "◀ CONSOLE" : "TEST BENCH";
        _moreButton.Selected = _navHidden.Contains(key);
    }

    // --- overflow: top bar pages and rail status ---------------------------------------------------------------

    private static int Wide(Control control) => control.GetPreferredSize(Size.Empty).Width + control.Margin.Horizontal;

    /// <summary>The page buttons that fit stay in the top bar, in order; the rest are listed under MORE.</summary>
    private void LayoutNav()
    {
        foreach (var (key, (_, button)) in _pages)
        {
            if (button is not null && !CanOpenPage(key))
            {
                button.Visible = false;
            }
        }
        var buttons = _pages.Where(p => p.Value.Button is not null && CanOpenPage(p.Key))
            .Select(p => (p.Key, Button: p.Value.Button!)).ToList();
        var space = ClientSize.Width - Wide(_brand) - Wide(_badges) - Wide(_factoryButton) - Wide(_helpButton)
            - (_clock.Visible ? Wide(_clock) : 0) - 12;
        _navHidden.Clear();
        if (buttons.Sum(b => Wide(b.Button)) > space)
        {
            var used = Wide(_moreButton);
            var full = false;
            foreach (var (key, button) in buttons)
            {
                // CONSOLE always stays; after the first page that does not fit, the rest go to MORE too (order kept).
                if (key != "console" && (full || used + Wide(button) > space))
                {
                    full = true;
                    _navHidden.Add(key);
                    continue;
                }

                used += Wide(button);
            }
        }

        foreach (var (key, button) in buttons)
        {
            button.Visible = !_navHidden.Contains(key);
        }

        _moreButton.Visible = _navHidden.Count > 0;
        _moreButton.Selected = _navHidden.Contains(_page);
    }

    private void ShowMoreMenu()
    {
        _moreMenu.Items.Clear();
        foreach (var key in _navHidden)
        {
            var title = _pages[key].Button!.Text;
            var item = new ToolStripMenuItem(title.Replace("&", "&&", StringComparison.Ordinal)) { Checked = key == _page, Font = Theme.Head(11f), Padding = new Padding(4, 8, 4, 8) };
            item.Click += (_, _) => ShowPage(key);
            _moreMenu.Items.Add(item);
        }

        _moreMenu.Show(_moreButton, new Point(0, _moreButton.Height));
    }

    /// <summary>
    /// Rail items by importance: those that fit keep a share of the rail; the others are listed under STATUS.
    /// Check backend (and TEST BENCH in the test entry) always stay.
    /// </summary>
    private void LayoutRail()
    {
        var items = new (RailItem Item, int Rank, float Share)[]
        {
            (_backendItem, 1, 14), (_rejectItem, 2, 20), (_cameraItem, 3, 16), (_faultItem, 4, 28),
            (_historyItem, 5, 11), (_logItem, 6, 11),
        };
        var fixedWidth = Wide(_checkButton) + (_testEntry && CanOpenPage("bench") ? Wide(_benchButton) : 0) + Wide(_statusButton) + 8;
        var minimum = (int)(130 * Theme.Scale(this));
        var fit = Math.Max(1, (ClientSize.Width - fixedWidth) / Math.Max(1, minimum));
        var keep = items.OrderBy(i => i.Rank).Take(fit).Select(i => i.Item).ToHashSet();
        var layout = string.Join(",", keep.Select(i => i.AccessibleName));
        if (layout == _railLayout)
        {
            return;
        }

        _railLayout = layout;
        _railHidden.Clear();
        _rail.SuspendLayout();
        for (var column = 0; column < _rail.ColumnCount; column++)
        {
            var control = _rail.GetControlFromPosition(column, 0);
            if (control is RailItem rail)
            {
                var shown = keep.Contains(rail);
                rail.Visible = shown;
                if (!shown)
                {
                    _railHidden.Add(rail);
                }

                var share = items.First(i => i.Item == rail).Share;
                _rail.ColumnStyles[column] = shown ? new ColumnStyle(SizeType.Percent, share) : new ColumnStyle(SizeType.Absolute, 0);
            }
            else
            {
                _rail.ColumnStyles[column] = new ColumnStyle(SizeType.AutoSize);
            }
        }

        _statusButton.Visible = _railHidden.Count > 0;
        _statusButton.Text = $"STATUS ▾ +{_railHidden.Count}";
        _rail.ResumeLayout(true);
    }

    private void ShowStatusMenu()
    {
        _statusMenu.Items.Clear();
        foreach (var rail in _railHidden)
        {
            // Information only: the full status of an item that does not fit the rail.
            _statusMenu.Items.Add(new ToolStripMenuItem($"{rail.Caption}: {rail.Value}")
            {
                ToolTipText = rail.Detail, Font = Theme.Body(10f), Padding = new Padding(4, 6, 4, 6), ForeColor = Theme.Ink,
            });
        }

        _statusMenu.Show(_statusButton, new Point(0, -_statusMenu.GetPreferredSize(Size.Empty).Height));
    }

    // Narrow windows (for example 1366 x 768 at 125 %): shorter top bar texts instead of an overflowing bar.
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        var k = Theme.Scale(this);
        // Not while closing: the last size change comes while the window is destroyed, when its tool tips can no longer
        // be set (a NullReferenceException in ToolTip, reported as an unexpected error).
        if (k <= 0 || _pages.Count == 0 || _closed || IsDisposed || Disposing)
        {
            return;
        }

        var compact = ClientSize.Width / k < 1500;
        var tiny = ClientSize.Width / k < 1300;
        var minimal = ClientSize.Width / k < 1100;
        // The rail is as tall as a touch button needs; the clock gives way first on very narrow windows (the FAKE badges never do).
        _rail.Height = Theme.Touch(this, 56);
        _clock.Visible = !minimal;
        // "Smart Track" with a smaller grey "V2" behind the company mark (the ⚡ only when no mark is built in).
        _brand.Text = _brand.HasMark ? "Smart Track" : "⚡ Smart Track";
        _brand.Font = Theme.BrandFont(tiny ? 12f : compact ? 13.5f : 15f);
        _brand.SuffixFont = Theme.Body(tiny ? 8.5f : compact ? 9.5f : 10.5f);
        _brand.Margin = new Padding(compact ? 8 : 14, 0, compact ? 6 : 14, 0);
        foreach (var (_, button) in _pages.Values)
        {
            if (button is not null)
            {
                button.Padding = new Padding(tiny ? 6 : compact ? 9 : 14, 0, tiny ? 6 : compact ? 9 : 14, 0);
                button.Font = Theme.Head(tiny ? 8.5f : compact ? 9f : 10f, FontStyle.Bold);
            }
        }

        _clock.Font = Theme.Head(compact ? 12f : 15f, FontStyle.Bold);
        _cameraItem.Caption = "Camera";
        _rejectItem.Caption = "PLC";
        _logItem.Caption = "Log";
        _faultItem.Caption = "Last fault";
        ShowModes(compact);
        LayoutNav();
        LayoutRail();
    }

    private void ShowModes(bool compact)
    {
        // The Camera source in use, as CameraFeed reports it: FakeCamera, or the SICK TCP link in whatever state it is.
        // Simulation stays unmistakable: one yellow badge naming what is simulated. Nothing shown with real devices only.
        var fakeCamera = _consoleView.CameraStatus.State == CameraFeedState.Fake;
        var fakePlc = !_plcStatus.RealPlc;
        var what = fakeCamera && fakePlc ? (compact ? "CAM + PLC" : "CAMERA + PLC") : fakeCamera ? "CAMERA" : "PLC";
        _cameraBadge.Visible = fakeCamera || fakePlc;
        if (_cameraBadge.Visible)
        {
            _cameraBadge.Show($"SIMULATION · {what}", (Color.Black, Theme.FakeYellow, Theme.FakeYellow));
            _tips.SetToolTip(_cameraBadge, $"{_consoleView.CameraStatus.Text}{Environment.NewLine}{_plcStatus.ModeText}");
        }
    }

    private void ShowNotice(string? text, Tone tone)
    {
        _noticeShown = !string.IsNullOrEmpty(text);
        _notice.Visible = _noticeShown;
        _notice.Text = text ?? "";
        var (fore, back, _) = Theme.Tone(tone);
        _notice.BackColor = back;
        _notice.ForeColor = fore;
        // In the top bar: at most about a third of the window wide (wraps to a second line); the full text as a tooltip.
        _notice.MaximumSize = new Size(Math.Max(200, ClientSize.Width / 3), 0);
        _tips.SetToolTip(_notice, text ?? "");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // The window never starts larger than the screen it is on, whatever the
        // display scaling: what does not fit is reached by scrolling inside it.
        var area = Screen.FromControl(this).WorkingArea;
        var size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Bounds = new Rectangle(
            area.Left + ((area.Width - size.Width) / 2), area.Top + ((area.Height - size.Height) / 2),
            size.Width, size.Height);
        OnResize(EventArgs.Empty);
    }

    protected override async void OnShown(EventArgs e)
    {
        StartPreparing();
        base.OnShown(e);
        statusTimer.Start();
        await CheckBackendAsync(manual: false);
        if (!_options.BusinessApiEnabled || _closed)
        {
            return;
        }

        // No-login edition: the Factory list is read as soon as the station status is known.
        await _consoleView.StartAsync();
        if (_closed || IsDisposed)
        {
            return;
        }
        await RunAsync(token => _console.LoadFactoriesAsync(token));
    }

    // --- pages made ready ahead of their first opening ----------------------------------------------------------

    private System.Windows.Forms.Timer? _prepareTimer;

    private void StartPreparing()
    {
        // Once the window is up, the pages built on first opening (DeferredPage) are made ready one at a time, so
        // that opening one later does not hold the window for seconds. Never while production runs or starts: a
        // page takes up to about a second of this thread.
        _prepareTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _prepareTimer.Tick += (_, _) => PrepareNextPage();
        _prepareTimer.Start();
    }

    private void PrepareNextPage()
    {
        if (_prepareTimer is null)
        {
            return;
        }

        _prepareTimer.Interval = 400;
        if (_closed || IsDisposed)
        {
            StopPreparing();
            return;
        }

        if (!_console.CanEditProfiles)
        {
            return; // production runs or starts: try again later
        }

        var next = Preparable(this).FirstOrDefault(page => !page.Prepared);
        if (next is null)
        {
            StopPreparing();
            return;
        }

        next.Prepare();
    }

    private static IEnumerable<IPreparablePage> Preparable(Control control)
    {
        foreach (Control child in control.Controls)
        {
            if (child is IPreparablePage page)
            {
                yield return page; // a page's own controls hold none
            }
            else
            {
                foreach (var inner in Preparable(child))
                {
                    yield return inner;
                }
            }
        }
    }

    private void StopPreparing()
    {
        _prepareTimer?.Stop();
        _prepareTimer?.Dispose();
        _prepareTimer = null;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Cancels an in-flight health check so nothing calls back into a closed window.
        _closed = true;
        StopPreparing();
        ResetScannerInput();
        _console.Changed -= Console_Changed;
        _link.Changed -= Link_Changed;
        _interlock.Changed -= Interlock_Changed;
        _manualTest.Changed -= ManualTest_Changed;
        _consoleView.StatusChanged -= ConsoleView_StatusChanged;
        _consoleView.CreateProductRequested -= ConsoleView_CreateProductRequested;
        _closing.Cancel();
        logStatusTimer.Stop();
        statusTimer.Stop();
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        var key = keyData & Keys.KeyCode;
        var modifiers = keyData & Keys.Modifiers;
        var hasShortcutModifier = (modifiers & (Keys.Control | Keys.Alt)) != Keys.None;
        if (!hasShortcutModifier
            && (key is Keys.Enter or Keys.Tab)
            && _scannerInputReader.HasBufferedInput
            && CanCaptureScannerInput())
        {
            CompleteScannerInput(_time.GetTimestamp());
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void MainForm_KeyPress(object? sender, KeyPressEventArgs e)
    {
        if (!CanCaptureScannerInput()
            || (ModifierKeys & (Keys.Control | Keys.Alt)) != Keys.None
            || char.IsControl(e.KeyChar))
        {
            return;
        }

        if (e.KeyChar == ' ' && !_scannerInputReader.HasBufferedInput)
        {
            return;
        }

        e.Handled = true;
        var completed = _scannerInputReader.Append(e.KeyChar, _time.GetTimestamp());
        _scannerTimer.Stop();
        if (_scannerInputReader.HasBufferedInput)
        {
            _scannerTimer.Start();
        }

        if (completed is not null)
        {
            RouteScannerProductCode(completed);
        }
    }

    private void ScannerTimer_Tick(object? sender, EventArgs e)
    {
        if (!CanCaptureScannerInput())
        {
            ResetScannerInput();
            return;
        }

        var completed = _scannerInputReader.CompleteAfterInactivity(_time.GetTimestamp());
        if (!_scannerInputReader.HasBufferedInput)
        {
            _scannerTimer.Stop();
        }

        if (completed is not null)
        {
            RouteScannerProductCode(completed);
        }
    }

    private bool CanCaptureScannerInput()
    {
        if (_closed
            || IsDisposed
            || Disposing
            || !ContainsFocus
            || Form.ActiveForm != this
            || _page != "console"
            || !_consoleView.ScannerInputAvailable)
        {
            return false;
        }

        Control? focused = ActiveControl;
        while (focused is ContainerControl container && container.ActiveControl is { } active)
        {
            focused = active;
        }

        return focused is not TextBoxBase && focused is not NumericUpDown;
    }

    private void CompleteScannerInput(long timestamp)
    {
        _scannerTimer.Stop();
        var completed = _scannerInputReader.Complete(timestamp);
        if (completed is not null)
        {
            RouteScannerProductCode(completed);
        }
    }

    private void RouteScannerProductCode(string code)
    {
        _ = _consoleView.SelectProductFromScannerAsync(code);
    }

    private void ResetScannerInput()
    {
        _scannerTimer.Stop();
        _scannerInputReader.ResetPendingInput();
    }

    // --- one connection status -------------------------------------------------

    private void Link_Changed(object? sender, EventArgs e) => OnUi(ShowStatus);

    private void Interlock_Changed(object? sender, EventArgs e) => OnUi(ShowRail);

    private void ManualTest_Changed(object? sender, EventArgs e) => OnUi(_systemView.RefreshFieldSettings);

    private void ConsoleView_StatusChanged(object? sender, EventArgs e) => ShowRail();

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        ShowStatus();
        // Local time for the operator; recorded times (results, History, exports) stay in UTC and say so.
        _clock.Text = $"{_time.GetLocalNow():HH:mm:ss}";
        // A PLC call starting or ending raises no event: the Test button's availability is refreshed here.
        _systemView.RefreshManualTest();
        // What is known has become old: ask again instead of repeating it.
        if (BackendStatus.IsStale(_link, _time.GetUtcNow()))
        {
            _ = CheckBackendAsync(manual: false);
        }
    }

    private void ShowStatus()
    {
        var status = BackendStatus.Describe(_link, _time.GetUtcNow());
        var (value, tone) = status.Kind switch
        {
            BackendStatusKind.Reachable => ("Online", Tone.Good),
            BackendStatusKind.NotReachable => ("NOT REACHABLE", Tone.Bad),
            _ => ("Unknown", Tone.Warn),
        };
        _backendItem.Show(value, tone, $"{status.Text}{Environment.NewLine}{Info()}");
        ShowStation();
    }

    // Settings › Diagnostics shows what the rail shows, in full.
    private void ShowStation()
    {
        if (_closed || IsDisposed)
        {
            return;
        }

        var status = BackendStatus.Describe(_link, _time.GetUtcNow());
        var tone = status.Kind switch
        {
            BackendStatusKind.Reachable => Tone.Good,
            BackendStatusKind.NotReachable => Tone.Bad,
            _ => Tone.Warn,
        };
        var healthy = _logStatus.Health == FileLogHealth.Healthy
            && _logStatus.DroppedEntries + _logStatus.EntriesLostToWriteFailures == 0;
        _diagnosticsView.ShowStation(
            status.Text, tone, _lastCheck, _options.Environment, _options.ApiBaseUrl, _consoleView.CameraStatus.Text,
            _logStatus.Describe(), healthy);
    }

    private async void CheckButton_Click(object? sender, EventArgs e) => await CheckBackendAsync(manual: true);

    private async Task CheckBackendAsync(bool manual)
    {
        if (_checking || _closed)
        {
            return;
        }

        _checking = true;
        _checkButton.Enabled = false;
        _diagnosticsView.EnableCheck(false);
        try
        {
            // The result reaches the status line through the shared BackendLink,
            // like the result of every other request.
            var result = await _healthClient.CheckAsync(_closing.Token);
            if (manual && !IsDisposed)
            {
                _lastCheck = $"{result.Message} Reference {result.CorrelationId}";
                ShowInfo();
                ShowStatus();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _checking = false;
            if (!IsDisposed && !_closed)
            {
                _checkButton.Enabled = true;
                _diagnosticsView.EnableCheck(true);
            }
        }
    }

    // The log cannot report its own failure, so the window shows its health instead.
    private void LogStatusTimer_Tick(object? sender, EventArgs e) => ShowInfo();

    private string Info() =>
        $"Environment: {_options.Environment} | Backend API: {_options.ApiBaseUrl} | Local log: {_logStatus.Describe()} | Last manual check: {_lastCheck}";

    private void ShowInfo()
    {
        var healthy = _logStatus.Health == FileLogHealth.Healthy
            && _logStatus.DroppedEntries + _logStatus.EntriesLostToWriteFailures == 0;
        _logItem.Show(healthy ? "OK" : "PROBLEM", healthy ? Tone.Neutral : Tone.Bad, $"Local log: {_logStatus.Describe()}{Environment.NewLine}{Info()}");
        ShowStation();
    }

    // --- status rail: what the Console and ClientCore report ------------------------------------------

    private void ShowRail()
    {
        if (_closed || IsDisposed)
        {
            return;
        }

        var camera = _consoleView.CameraStatus;
        var (cameraText, cameraTone) = camera.State switch
        {
            CameraFeedState.Connected => ("CONNECTED", Tone.Good),
            CameraFeedState.Connecting => ("CONNECTING", Tone.Warn),
            CameraFeedState.Disconnected => ("DISCONNECTED", Tone.Bad),
            CameraFeedState.Error => ("ERROR", Tone.Bad),
            CameraFeedState.Blocked => ("BLOCKED", Tone.Warn),
            CameraFeedState.Fake => ("Simulation", Tone.Warn),
            _ => ("Not connected", Tone.Neutral),
        };
        _cameraItem.Show(cameraText, cameraTone, camera.Text);

        // The PLC item: the Reject interlock first (it blocks every write), then what the configuration allows.
        // Configured is not connected: "allowed" only names what the configuration permits; the link is never verified here.
        var state = _interlock.State;
        var (rejectText, rejectTone) = state.Latched ? ("BLOCKED · resume on Console", Tone.Bad)
            : !_plcStatus.RealPlc ? ("Simulation", Tone.Warn)
            : !_mxAvailable ? ("MX not available", Tone.Warn)
            : _plcOptions.WriteBlockReason is not null ? ("Writes disabled", Tone.Warn)
            : ("Writes allowed", Tone.Info);
        _rejectItem.Show(rejectText, rejectTone,
            (state.Latched ? $"Reject interlock: {state.Reason}{Environment.NewLine}" : "Reject interlock: not latched." + Environment.NewLine)
            + $"{_plcStatus.ModeText}{Environment.NewLine}{_plcStatus.SignalText}");

        var history = _consoleView.HistoryEnabled;
        var historyText = _consoleView.HistoryText.Replace("History: ", "", StringComparison.Ordinal);
        _historyItem.Show(historyText, history switch { true => Tone.Good, false => Tone.Warn, _ => Tone.Warn },
            $"{_consoleView.HistoryText} (the setting as last read; each scan's own answer says whether it was recorded). {_consoleView.HistoryDetail}");

        _historyView.ShowSetting(_consoleView.HistoryText, history, _consoleView.HistoryDetail);
        _systemView.ShowInterlock(state);
        ShowStation();

        var fault = _consoleView.LastFault;
        if (fault.Length > 0 && (_recentFaults.Count == 0 || _recentFaults.Last() != fault))
        {
            _recentFaults.Enqueue(fault);
            while (_recentFaults.Count > 50)
            {
                _recentFaults.Dequeue();
            }
        }
        _faultItem.Show(fault.Length == 0 ? "none" : fault, fault.Length == 0 ? Tone.Neutral : Tone.Warn, fault.Length == 0 ? "No communication or input fault shown." : fault);
        ShowModes(ClientSize.Width / Math.Max(0.1f, Theme.Scale(this)) < 1500);
    }

    // --- Factory selector ------------------------------------------------------

    private void Console_Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        RenderContext();
        // The PLC field settings are editable only while production is stopped.
        _systemView.RefreshFieldSettings();
    });

    private void RenderContext()
    {
        var factory = _console.Factory;
        _factoryButton.Text = factory is null ? "FACTORY: SELECT ▾" : $"FACTORY: {factory.Code} ▾";
        _tips.SetToolTip(_factoryButton, factory is null ? "No Factory selected." : $"{factory.Code} - {factory.Name}");
        var hint = !_console.FactoriesLoaded ? null
            : _console.Factories.Count == 0
                ? _options.StationApiEnabled
                    ? "This station sees no Factory. Factories and stations are set up with the management command."
                    : "No Factory exists. Create one in Product Profiles."
            : _console.Factory is null ? "Several Factories exist: select one with the Factory button in the top bar."
            : null;
        if (_options.BusinessApiEnabled && hint is not null)
        {
            _factoryHint = hint;
            ShowNotice(hint, Tone.Warn);
        }
        else if (_factoryHint is not null && _notice.Text == _factoryHint)
        {
            _factoryHint = null;
            ShowNotice(null, Tone.Warn);
        }
    }

    private void ShowFactoryMenu()
    {
        _factoryMenu.Items.Clear();
        // Disabled while the Batch selection is locked or production runs: a Batch belongs to one
        // Factory, so the Factory cannot change underneath a locked Batch.
        var canChange = _options.BusinessApiEnabled && _console.CanChangeFactory;
        var reason = _console.IsRunning ? "Fixed while production is running."
            : _console.IsBatchLocked ? "Fixed while the Batch is locked. Unlock Batch on the Console to change the Factory."
            : !_console.FactoriesLoaded ? "The Factory list has not been read yet."
            : null;
        if (reason is not null)
        {
            _factoryMenu.Items.Add(new ToolStripMenuItem(reason) { Enabled = false });
            _factoryMenu.Items.Add(new ToolStripSeparator());
        }

        foreach (var factory in _console.Factories)
        {
            var id = factory.Id;
            var item = new ToolStripMenuItem($"{factory.Code} - {factory.Name}")
            {
                Checked = _console.Factory?.Id == id, Enabled = canChange, Font = Theme.Head(11f), Padding = new Padding(4, 8, 4, 8),
            };
            item.Click += async (_, _) =>
            {
                if (_console.Factory?.Id != id)
                {
                    await RunAsync(token => _console.SelectFactoryAsync(id, token));
                }
            };
            _factoryMenu.Items.Add(item);
        }

        _factoryMenu.Items.Add(new ToolStripSeparator());
        var reload = new ToolStripMenuItem("Reload lists") { Enabled = _options.BusinessApiEnabled, Font = Theme.Head(11f), Padding = new Padding(4, 8, 4, 8) };
        // With a locked Batch only the Product and Batch lists are read again; the selection stays.
        reload.Click += async (_, _) => await RunAsync(token => _console.CanChangeFactory
            ? _console.LoadFactoriesAsync(token)
            : _console.ReloadListsAsync(token));
        _factoryMenu.Items.Add(reload);
        _factoryMenu.Show(_factoryButton, new Point(0, _factoryButton.Height));
    }

    /// <summary>HELP: the user manual in Chinese or English, installed with the program (no internet needed).</summary>
    private void ShowHelpMenu()
    {
        _helpMenu.Items.Clear();
        foreach (var (title, file) in UserManual.Files)
        {
            var item = new ToolStripMenuItem(title) { Font = Theme.Head(11f), Padding = new Padding(4, 8, 4, 8), ForeColor = Theme.Ink };
            item.Click += (_, _) => OpenManual(file);
            _helpMenu.Items.Add(item);
        }

        _helpMenu.Show(_helpButton, new Point(0, _helpButton.Height));
    }

    private void OpenManual(string file)
    {
        var path = UserManual.PathOf(file);
        if (!File.Exists(path))
        {
            ShowNotice($"The user manual is not installed on this computer ({path}).", Tone.Bad);
            return;
        }

        try
        {
            // Opens in the computer's PDF viewer (Microsoft Edge when nothing else is set).
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowNotice($"The user manual could not be opened: {ex.Message}", Tone.Bad);
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task<ConsoleResult>> action)
    {
        try
        {
            var result = await action(_closing.Token);
            if (IsDisposed || _closed)
            {
                return;
            }

            RenderContext();
            if (!result.Ok)
            {
                ShowNotice(result.Message, Tone.Bad);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnUi(Action render)
    {
        if (_closed || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        BeginInvoke(() =>
        {
            if (!_closed && !IsDisposed)
            {
                render();
            }
        });
    }

    /// <summary>The Factory menu in the dark theme.</summary>
    internal sealed class DarkMenuColours : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Panel2;
        public override Color MenuBorder => Theme.Line;
        public override Color MenuItemBorder => Theme.Cyan;
        public override Color MenuItemSelected => Theme.Hex(0x12304A);
        public override Color ImageMarginGradientBegin => Theme.Panel2;
        public override Color ImageMarginGradientMiddle => Theme.Panel2;
        public override Color ImageMarginGradientEnd => Theme.Panel2;
        public override Color CheckBackground => Theme.Hex(0x0B2530);
        public override Color CheckSelectedBackground => Theme.Hex(0x0B2530);
        public override Color SeparatorDark => Theme.Line;
        public override Color SeparatorLight => Theme.Line;
    }
}
