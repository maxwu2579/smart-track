using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>Displays this computer's license and applies supplier-issued keys.</summary>
public sealed class LicenseView : OperatorView
{
    private readonly LicenseMonitor _monitor;
    private readonly UserSession _session;
    private readonly Label _machine = new() { AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Mono(16f) };
    private readonly Label _state = new() { AutoSize = true, ForeColor = Theme.Ink };
    private readonly Label _expiry = new() { AutoSize = true, ForeColor = Theme.Ink };
    private readonly Label _days = new() { AutoSize = true, ForeColor = Theme.Ink };
    private readonly Label _environment = new() { AutoSize = true, ForeColor = Theme.Ink2 };
    private readonly Label _message = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private readonly TextBox _key = new()
    {
        Multiline = true,
        Height = 100,
        Width = 500,
        ScrollBars = ScrollBars.Vertical,
        Font = Theme.Mono(10f),
        BackColor = Theme.Well,
        ForeColor = Theme.Ink,
        MaxLength = 400,
    };
    private readonly DarkButton _copy = new("Copy Machine ID", ButtonKind.Neutral) { AutoSize = true };
    private readonly DarkButton _apply = new("Apply key", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _refresh = new("Refresh", ButtonKind.Neutral) { AutoSize = true };
    private bool _busy;

    public LicenseView(LicenseMonitor monitor, UserSession session)
    {
        _monitor = monitor;
        _session = session;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        var left = new PageColumn();
        var machine = left.Add(new Section("This computer"));
        machine.Add(_machine);
        machine.Add(_copy);
        machine.Add(PageKit.Note("Send this Machine ID to your supplier to get a license key."));
        var status = left.Add(new Section("License status"));
        status.Add(_state);
        status.Add(_expiry);
        status.Add(_days);
        status.Add(_environment);
        status.Add(_refresh);
        var right = new PageColumn();
        var enter = right.Add(new Section("Enter a license key"));
        enter.Add(_key);
        enter.Add(_apply);
        enter.Add(_message);
        left.Finish();
        right.Finish();
        Controls.Add(new PageSplit(left, right));
        Controls.Add(new PageHeader("License", PageKit.Note("License status for this computer.")));
        _copy.Click += (_, _) => CopyMachine();
        _apply.Click += async (_, _) => await GuardedAsync(ApplyAsync);
        _refresh.Click += async (_, _) => await GuardedAsync(RefreshAsync);
        _monitor.Changed += MonitorChanged;
        _session.Changed += SessionChanged;
        UseDesignScale();
        RenderNow();
    }

    protected override void OnClosing()
    {
        _monitor.Changed -= MonitorChanged;
        _session.Changed -= SessionChanged;
        _key.Clear();
    }

    private void MonitorChanged(object? sender, EventArgs e) => OnUi(RenderNow);
    private void SessionChanged(object? sender, EventArgs e) => OnUi(RenderNow);

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated && _monitor is not null)
        {
            _ = GuardedAsync(RefreshAsync);
        }
    }

    protected override void RenderNow()
    {
        if (_monitor is null || _session is null)
        {
            return;
        }
        var status = _monitor.Status;
        _machine.Text = status?.MachineId ?? "—";
        _state.Text = status?.State switch
        {
            "active" => "The license is active.",
            "expiring" => "The license will expire soon.",
            "expired" => "The license has expired.",
            "none" => "No license is installed.",
            "clock_problem" => "The computer's clock was set back.",
            "not_configured" => "License checking is not set up in this installation.",
            "machine_id_unavailable" => "The Machine ID cannot be read on this computer.",
            _ => "License status has not been read.",
        };
        _expiry.Text = status?.ExpiresAt is { } at
            ? $"Expires: {at.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} (local) · {at.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC"
            : "Expiry: —";
        _days.Text = status?.ExpiresAt is { } expires
            ? $"Time remaining: {LicenseMonitor.Remaining(expires, DateTimeOffset.UtcNow)}"
            : "Time remaining: —";
        _environment.Text = status is { Enforced: false } ? "Not enforced in this test environment." : "";
        _copy.Enabled = !_busy && status?.MachineId is not null;
        _refresh.Enabled = !_busy && _session.IsLoggedIn;
        _apply.Enabled = !_busy && Permissions.CanEditConfiguration(_session.User);
        _key.Enabled = !_busy && Permissions.CanEditConfiguration(_session.User);
    }

    private void CopyMachine()
    {
        if (_monitor.Status?.MachineId is not { Length: > 0 } id)
        {
            return;
        }
        try
        {
            Clipboard.SetText(id);
            _message.Text = "Copied.";
        }
        catch (Exception)
        {
            _message.Text = "Machine ID could not be copied.";
        }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        if (_busy || !_session.IsLoggedIn)
        {
            return;
        }
        _busy = true;
        RenderNow();
        try
        {
            if (!await _monitor.RefreshAsync(token) && !IsDisposed)
            {
                _message.Text = "The license could not be checked. Try again.";
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                RenderNow();
            }
        }
    }

    private async Task ApplyAsync(CancellationToken token)
    {
        if (_busy || !Permissions.CanEditConfiguration(_session.User))
        {
            return;
        }
        _busy = true;
        RenderNow();
        try
        {
            var result = await _monitor.ApplyKeyAsync(_key.Text, token);
            if (IsDisposed)
            {
                return;
            }
            if (result.Ok && result.Value is { } status)
            {
                _key.Clear();
                _message.Text = status.ExpiresAt is { } at
                    ? $"License updated. It now expires on {at.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}."
                    : "License updated.";
            }
            else
            {
                _message.Text = result.Message;
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                RenderNow();
            }
        }
    }
}
