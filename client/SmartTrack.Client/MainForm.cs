using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Logging;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Main window: the connection status, the Factory selector shared by the three
/// operator areas, and the areas themselves. Presentation only: everything else
/// is asked of ClientCore.
/// </summary>
public partial class MainForm : Form
{
    private readonly BackendHealthClient _healthClient;
    private readonly FileLogStatus _logStatus;
    private readonly BackendLink _link;
    private readonly ProductionConsole _console;
    private readonly ProductionConsoleView _consoleView;
    private readonly TimeProvider _time;
    private readonly ClientOptions _options;
    private readonly CancellationTokenSource _closing = new();
    private string _lastCheck = "none yet";
    private bool _checking;
    private bool _rendering;
    private bool _closed;

    public MainForm(
        BackendHealthClient healthClient,
        IOptions<ClientOptions> options,
        FileLogStatus logStatus,
        BackendLink link,
        TimeProvider time,
        ProductionConsole console,
        ProductionConsoleView consoleView,
        ProductProfilesView profilesView,
        BatchesView batchesView,
        FixedFieldsView fixedFieldsView,
        HistoryView historyView)
    {
        _healthClient = healthClient;
        _logStatus = logStatus;
        _link = link;
        _time = time;
        _console = console;
        _consoleView = consoleView;
        _options = options.Value;
        InitializeComponent();
        Host(consolePage, consoleView);
        Host(profilesPage, profilesView);
        Host(batchesPage, batchesView);
        // Phase 1.1G-M2: operator fixed fields, a fourth tab.
        var fixedFieldsPage = new TabPage { Name = "fixedFieldsPage", Text = "Fixed Fields", UseVisualStyleBackColor = true };
        tabs.Controls.Add(fixedFieldsPage);
        Host(fixedFieldsPage, fixedFieldsView);
        // Phase 1.1G-M3-2: History, a fifth tab (read only).
        var historyPage = new TabPage { Name = "historyPage", Text = "History", UseVisualStyleBackColor = true };
        tabs.Controls.Add(historyPage);
        Host(historyPage, historyView);
        if (!_options.FakeScanEnabled)
        {
            bannerLabel.BackColor = SystemColors.Control;
            bannerLabel.Text = "Fake scanning is not enabled in this configuration. The operator areas are inactive.";
            factoryBox.Enabled = reloadButton.Enabled = false;
        }

        _console.Changed += Console_Changed;
        _link.Changed += Link_Changed;
        ShowInfo();
        ShowStatus();
    }

    private static void Host(TabPage page, Control view)
    {
        view.Dock = DockStyle.Fill;
        page.Controls.Add(view);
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
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        statusTimer.Start();
        await CheckBackendAsync(manual: false);
        if (!_options.FakeScanEnabled || _closed)
        {
            return;
        }

        // Reads the Factory list, the History setting and the warnings. Nothing
        // is selected for the operator beyond a single existing Factory, nothing
        // is restored from an earlier run, and nothing is dispatched.
        await RunAsync(token => _console.LoadFactoriesAsync(token));
        await _consoleView.StartAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Cancels an in-flight health check so nothing calls back into a closed window.
        _closed = true;
        _console.Changed -= Console_Changed;
        _link.Changed -= Link_Changed;
        _closing.Cancel();
        logStatusTimer.Stop();
        statusTimer.Stop();
        base.OnFormClosing(e);
    }

    // --- one connection status -------------------------------------------------

    private void Link_Changed(object? sender, EventArgs e) => OnUi(ShowStatus);

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        ShowStatus();
        // What is known has become old: ask again instead of repeating it.
        if (BackendStatus.IsStale(_link, _time.GetUtcNow()))
        {
            _ = CheckBackendAsync(manual: false);
        }
    }

    private void ShowStatus()
    {
        var status = BackendStatus.Describe(_link, _time.GetUtcNow());
        statusValueLabel.Text = status.Text;
        statusValueLabel.ForeColor = status.Kind switch
        {
            BackendStatusKind.Reachable => Color.DarkGreen,
            BackendStatusKind.NotReachable => Color.DarkRed,
            _ => Color.DarkGoldenrod,
        };
    }

    private async void CheckButton_Click(object? sender, EventArgs e) => await CheckBackendAsync(manual: true);

    private async Task CheckBackendAsync(bool manual)
    {
        if (_checking || _closed)
        {
            return;
        }

        _checking = true;
        checkButton.Enabled = false;
        try
        {
            // The result reaches the status line through the shared BackendLink,
            // like the result of every other request.
            var result = await _healthClient.CheckAsync(_closing.Token);
            if (manual && !IsDisposed)
            {
                _lastCheck = $"{result.Message} Reference {result.CorrelationId}";
                ShowInfo();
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
                checkButton.Enabled = true;
            }
        }
    }

    // The log cannot report its own failure, so the window shows its health instead.
    private void LogStatusTimer_Tick(object? sender, EventArgs e) => ShowInfo();

    private void ShowInfo()
    {
        var healthy = _logStatus.Health == FileLogHealth.Healthy
            && _logStatus.DroppedEntries + _logStatus.EntriesLostToWriteFailures == 0;
        infoLabel.ForeColor = healthy ? SystemColors.ControlText : Color.DarkRed;
        infoLabel.Text =
            $"Environment: {_options.Environment}   |   Backend API: {_options.ApiBaseUrl}   |   Local log: {_logStatus.Describe()}"
            + $"   |   Last manual check: {_lastCheck}";
    }

    // --- Factory selector ------------------------------------------------------

    private void Console_Changed(object? sender, EventArgs e) => OnUi(RenderContext);

    private void RenderContext()
    {
        _rendering = true;
        try
        {
            var wanted = _console.Factories.Select(f => new FactoryChoice(f.Id, $"{f.Code} - {f.Name}")).ToList();
            if (!factoryBox.Items.Cast<FactoryChoice>().SequenceEqual(wanted))
            {
                factoryBox.BeginUpdate();
                factoryBox.Items.Clear();
                factoryBox.Items.AddRange([.. wanted]);
                factoryBox.EndUpdate();
            }

            var index = _console.Factory is { } factory ? wanted.FindIndex(choice => choice.Id == factory.Id) : -1;
            if (factoryBox.SelectedIndex != index)
            {
                factoryBox.SelectedIndex = index;
            }

            // Disabled while the Batch selection is locked: a Batch belongs to one
            // Factory, so the Factory cannot change underneath a locked Batch.
            factoryBox.Enabled = _options.FakeScanEnabled && _console.CanChangeFactory;
            contextHintLabel.ForeColor = SystemColors.ControlText;
            contextHintLabel.Text = !_console.FactoriesLoaded ? "The Factory list has not been read yet."
                : _console.Factories.Count == 0 ? "No Factory exists. Create one in Product Profiles."
                : _console.IsRunning ? "Fixed while production is running."
                : _console.IsBatchLocked ? "Fixed while the Batch is locked. Unlock Batch on the Console to change the Factory."
                : _console.Factory is null ? "Several Factories exist: select one."
                : "";
        }
        finally
        {
            _rendering = false;
        }
    }

    private async void FactoryBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_rendering || factoryBox.SelectedItem is not FactoryChoice choice || _console.Factory?.Id == choice.Id)
        {
            return;
        }

        await RunAsync(token => _console.SelectFactoryAsync(choice.Id, token));
    }

    private async void ReloadButton_Click(object? sender, EventArgs e)
    {
        reloadButton.Enabled = false;
        // With a locked Batch only the Product and Batch lists are read again; the selection stays.
        await RunAsync(token => _console.CanChangeFactory
            ? _console.LoadFactoriesAsync(token)
            : _console.ReloadListsAsync(token));
        if (!IsDisposed && !_closed)
        {
            reloadButton.Enabled = _options.FakeScanEnabled;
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
                contextHintLabel.ForeColor = Color.DarkRed;
                contextHintLabel.Text = result.Message;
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

    private sealed record FactoryChoice(Guid Id, string Text)
    {
        public override string ToString() => Text;
    }
}
