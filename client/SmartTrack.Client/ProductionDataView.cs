using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Clear the selected Factory's production data before going live (the scans made while setting the machine
/// up would otherwise make real barcodes DUPLICATE). The backend backs the database up first and refuses without a
/// backup. Products, settings and the audit log are never cleared.
/// </summary>
public sealed class ProductionDataView : OperatorView
{
    private readonly SapApiClient _api;
    private readonly ProductionConsole _console;
    private readonly Label _summary = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private readonly CheckBox _batches = new() { Text = "Also clear the Batches", AutoSize = true, ForeColor = Theme.Ink };
    private readonly CheckBox _mappings = new() { Text = "Also clear the SAP mappings", AutoSize = true, ForeColor = Theme.Ink };
    private readonly DarkButton _refresh = new("Refresh", ButtonKind.Neutral) { AutoSize = true };
    private readonly DarkButton _clear = new("Clear production data…", ButtonKind.Stop) { AutoSize = true };
    private readonly Label _message = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false, MaximumSize = new Size(900, 0) };
    private Guid? _factory;
    private long _generation;
    private bool _busy;

    public ProductionDataView(SapApiClient api, ProductionConsole console)
    {
        _api = api;
        _console = console;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        var left = new PageColumn();
        var what = left.Add(new Section("What is cleared"));
        what.Add(PageKit.Note(
            "Every scan of the selected Factory: History, decisions, Reject Requests and the barcode duplicate check. "
            + "Kept: Products, Barcode Profiles, settings, accounts, the license, export templates and the audit log. "
            + "Camera photos stay in the camera's FTP folder."));
        what.Add(PageKit.Note(
            "After clearing, barcodes scanned before are no longer DUPLICATE: they count as new barcodes."));
        what.Add(PageKit.Note("A database backup is taken first; without a backup nothing is cleared. It can take a minute."));
        what.Add(_summary);
        what.Add(PageKit.Buttons(_batches, _mappings));
        what.Add(PageKit.Buttons(_refresh, _clear));
        what.Add(_message);
        left.Finish();
        var right = new PageColumn();
        right.Finish();
        Controls.Add(new PageSplit(left, right, rightLogical: 1));
        Controls.Add(new PageHeader("Production data", PageKit.Note("Stop production first. A database backup is taken before anything is deleted.")));
        _refresh.Click += async (_, _) => await GuardedAsync(async token => await SummaryAsync(token));
        _clear.Click += async (_, _) => await GuardedAsync(ClearAsync);
        _console.Changed += ContextChanged;
        UseDesignScale();
        RenderNow();
    }

    protected override void OnClosing()
    {
        _console.Changed -= ContextChanged;
        _generation++;
    }

    private void ContextChanged(object? sender, EventArgs e) => OnUi(RenderNow);

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated && _api is not null)
        {
            ChangeContext(true);
        }
    }

    private bool Stopped => !_console.IsRunning && !_console.IsStarting;

    protected override void RenderNow()
    {
        if (_console is null)
        {
            return;
        }
        if (_factory != _console.Factory?.Id)
        {
            ChangeContext(false);
            return;
        }
        var allowed = _factory is not null && !_busy;
        _refresh.Enabled = allowed;
        _batches.Enabled = allowed;
        _mappings.Enabled = allowed;
        _clear.Enabled = allowed && Stopped;
    }

    private void ChangeContext(bool force)
    {
        var factory = _console.Factory?.Id;
        if (!force && factory == _factory)
        {
            return;
        }
        _factory = factory;
        _generation++;
        _busy = false;
        _summary.Text = "";
        _message.Text = factory is null ? "Select a Factory in the top bar first." : "";
        RenderNow();
        if (Visible && factory is not null)
        {
            _ = GuardedAsync(async token => await SummaryAsync(token));
        }
    }

    private bool Current(long generation, Guid factory) =>
        !IsDisposed && generation == _generation && _console.Factory?.Id == factory;

    private async Task<ProductionDataSummary?> SummaryAsync(CancellationToken token)
    {
        if (_factory is not { } factory)
        {
            return null;
        }
        var generation = _generation;
        var result = await _api.ProductionDataSummaryAsync(factory, token);
        if (!Current(generation, factory))
        {
            return null;
        }
        if (!result.Ok || result.Value is null)
        {
            _summary.Text = result.Message;
            return null;
        }
        var s = result.Value;
        _summary.Text = $"Now: {s.Scans.ToString(CultureInfo.InvariantCulture)} scans, {s.Batches.ToString(CultureInfo.InvariantCulture)} batches, "
            + $"{s.SapMappings.ToString(CultureInfo.InvariantCulture)} SAP mappings"
            + (s.PendingRejects > 0 ? $"; {s.PendingRejects} Reject Request(s) still pending: clearing is refused until they finish." : ".");
        return s;
    }

    private async Task ClearAsync(CancellationToken token)
    {
        if (_factory is not { } factory
            || _console.Factory is not { } current || current.Id != factory)
        {
            return;
        }
        if (!Stopped)
        {
            _message.Text = "Stop production first.";
            return;
        }
        var summary = await SummaryAsync(token);
        if (summary is null || !Current(_generation, factory))
        {
            return;
        }
        var extra = new List<string>();
        if (_batches.Checked) extra.Add($"{summary.Batches} batches");
        if (_mappings.Checked) extra.Add($"{summary.SapMappings} SAP mappings");
        var typed = ConfirmDialog.Ask(this, "Clear production data",
            $"This deletes {summary.Scans} scans of Factory {current.Code}"
            + (extra.Count > 0 ? " and " + string.Join(" and ", extra) : "") + "." + Environment.NewLine + Environment.NewLine
            + "Barcodes scanned before will no longer be DUPLICATE. A database backup is taken first." + Environment.NewLine
            + Environment.NewLine + $"Type the Factory code ({current.Code}) to confirm:");
        if (typed is null || !Current(_generation, factory))
        {
            _message.Text = "Nothing was cleared.";
            return;
        }
        if (!Stopped)
        {
            _message.Text = "Production was started meanwhile. Nothing was cleared.";
            return;
        }
        var generation = ++_generation;
        _busy = true;
        _message.Text = "Backing up the database, then clearing… This can take a minute.";
        RenderNow();
        try
        {
            var result = await _api.ClearProductionDataAsync(factory, typed, _batches.Checked, _mappings.Checked, token);
            if (!Current(generation, factory))
            {
                return;
            }
            if (!result.Ok || result.Value is null)
            {
                _message.Text = result.Message;
                return;
            }
            var deleted = result.Value.Deleted;
            int Count(string key) => deleted.TryGetValue(key, out var n) ? n : 0;
            _message.Text = $"Cleared: {Count("event_receipts")} scans"
                + (_batches.Checked ? $", {Count("batches")} batches" : "")
                + (_mappings.Checked ? $", {Count("sap_mappings")} SAP mappings" : "")
                + $". Backup: {result.Value.Backup} (in the installation's backups folder).";
            await _console.ReloadListsAsync(token);
        }
        finally
        {
            if (generation == _generation && !IsDisposed)
            {
                _busy = false;
                RenderNow();
            }
            await SummaryAsync(token);
        }
    }
}

/// <summary>A small modal question with one text box; returns the typed text, or null when cancelled.</summary>
internal static class ConfirmDialog
{
    public static string? Ask(IWin32Window owner, string title, string question)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Panel, ForeColor = Theme.Ink, Padding = new Padding(16), ShowInTaskbar = false,
        };
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, BackColor = Theme.Panel };
        var text = new Label { Text = question, AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 10), UseMnemonic = false };
        var box = new TextBox { Width = 240, BackColor = Theme.Well, ForeColor = Theme.Ink };
        var ok = new DarkButton("Clear", ButtonKind.Stop) { AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(text);
        layout.Controls.Add(box);
        layout.Controls.Add(PageKit.Buttons(ok, cancel));
        form.Controls.Add(layout);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }
}
