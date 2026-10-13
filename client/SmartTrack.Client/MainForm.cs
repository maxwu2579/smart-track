using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Logging;

namespace SmartTrack.Client;

/// <summary>Main window. Presentation only: everything else is asked of ClientCore.</summary>
public partial class MainForm : Form
{
    private readonly BackendHealthClient _healthClient;
    private readonly FileLogStatus _logStatus;
    private readonly FakeScanView _fakeScanView;
    private readonly CancellationTokenSource _closing = new();

    public MainForm(
        BackendHealthClient healthClient,
        IOptions<ClientOptions> options,
        FileLogStatus logStatus,
        FakeScanView fakeScanView)
    {
        _healthClient = healthClient;
        _logStatus = logStatus;
        _fakeScanView = fakeScanView;
        InitializeComponent();
        // Below the connection block, filling the rest of the window.
        _fakeScanView.Dock = DockStyle.Fill;
        fakeScanHost.Controls.Add(_fakeScanView);
        environmentValueLabel.Text = options.Value.Environment;
        apiValueLabel.Text = options.Value.ApiBaseUrl;
        ShowLogStatus();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await CheckBackendAsync();
        // Reads the test context, the History setting and the warnings. Nothing is dispatched.
        await _fakeScanView.StartAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Cancels an in-flight health check so nothing calls back into a closed window.
        _closing.Cancel();
        logStatusTimer.Stop();
        base.OnFormClosing(e);
    }

    private async void CheckButton_Click(object? sender, EventArgs e) => await CheckBackendAsync();

    // The log cannot report its own failure, so the window shows its health instead.
    private void LogStatusTimer_Tick(object? sender, EventArgs e) => ShowLogStatus();

    private void ShowLogStatus()
    {
        var healthy = _logStatus.Health == FileLogHealth.Healthy
            && _logStatus.DroppedEntries + _logStatus.EntriesLostToWriteFailures == 0;
        loggingValueLabel.ForeColor = healthy ? SystemColors.ControlText : Color.DarkRed;
        loggingValueLabel.Text = _logStatus.Describe();
    }

    private async Task CheckBackendAsync()
    {
        checkButton.Enabled = false;
        statusValueLabel.ForeColor = SystemColors.ControlText;
        statusValueLabel.Text = "Checking...";
        referenceValueLabel.Text = "";

        BackendHealthResult result;
        try
        {
            result = await _healthClient.CheckAsync(_closing.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (IsDisposed)
        {
            return;
        }

        statusValueLabel.ForeColor = result.IsHealthy ? Color.DarkGreen : Color.DarkRed;
        statusValueLabel.Text = result.Message;
        referenceValueLabel.Text = result.CorrelationId;
        checkButton.Enabled = true;
    }
}
