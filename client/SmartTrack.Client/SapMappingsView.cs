using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// SAP -> DN mappings of the selected Factory (Leschaco): search, change one by hand, and the state of the picklist
/// import and of the automatic export. The folders are set by the management commands only and never shown here.
/// Administrators only (Settings).
/// </summary>
public sealed class SapMappingsView : OperatorView
{
    private const int PageSize = 200;
    private readonly SapApiClient _api;
    private readonly ProductionConsole _console;
    private readonly UserSession _session;
    private readonly TextBox _query = new() { Width = 260, BackColor = Theme.Well, ForeColor = Theme.Ink };
    private readonly DarkButton _search = new("Search", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _more = new("Load more", ButtonKind.Neutral) { AutoSize = true };
    private readonly Label _message = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private readonly ListView _list;
    private readonly TextBox _sap = new() { Width = 120, BackColor = Theme.Well, ForeColor = Theme.Ink, MaxLength = 6 };
    private readonly TextBox _dn = new() { Width = 260, BackColor = Theme.Well, ForeColor = Theme.Ink, MaxLength = 64 };
    private readonly TextBox _customer = new() { Width = 360, BackColor = Theme.Well, ForeColor = Theme.Ink, MaxLength = 200 };
    private readonly DarkButton _save = new("Save mapping", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _delete = new("Delete mapping", ButtonKind.Neutral) { AutoSize = true };
    private readonly Label _editMessage = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private readonly Label _importState = new();
    private readonly Label _importLast = new();
    private readonly Label _importError = new();
    private readonly Label _exportState = new();
    private readonly Label _exportLast = new();
    private readonly Label _exportError = new();
    private readonly DarkButton _refreshStatus = new("Refresh status", ButtonKind.Neutral) { AutoSize = true };
    private Guid? _factory;
    private CurrentUser? _actor;
    private long _generation;
    private bool _busy;
    private int _loaded;
    private int _total;
    private string? _applied;

    public SapMappingsView(SapApiClient api, ProductionConsole console, UserSession session)
    {
        _api = api;
        _console = console;
        _session = session;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _list = NewList(("SAP", 90), ("DN number", 170), ("Customer", 330), ("Source", 80), ("File", 210), ("Updated (UTC)", 165));
        _list.Dock = DockStyle.None;
        _list.Width = 1050;
        _list.Height = 380;
        _list.MultiSelect = false;
        _list.FullRowSelect = true;
        _list.SelectedIndexChanged += (_, _) => FillEditor();

        var left = new PageColumn();
        var search = left.Add(new Section("Search"));
        search.Add(PageKit.Field("SAP code (start), DN or customer (part)", _query));
        search.Add(PageKit.Buttons(_search));
        var records = left.Add(new Section("Mappings"));
        records.Add(_message);
        records.Add(_list);
        records.Add(_more);
        var edit = left.Add(new Section("Change by hand"));
        edit.Add(PageKit.Note("Picklist files from the customer overwrite a SAP code again. Scans already recorded keep the DN they were recorded with."));
        edit.Add(PageKit.Field("SAP code (6 digits)", _sap));
        edit.Add(PageKit.Field("DN number", _dn));
        edit.Add(PageKit.Field("Customer", _customer));
        edit.Add(PageKit.Buttons(_save, _delete));
        edit.Add(_editMessage);
        left.Finish();

        var right = new PageColumn();
        var import = right.Add(new Section("Picklist import"));
        var importValues = new KeyValues();
        importValues.Add("State", _importState);
        importValues.Add("Last import", _importLast);
        importValues.Add("Last problem", _importError);
        import.Add(importValues);
        var export = right.Add(new Section("Automatic export"));
        var exportValues = new KeyValues();
        exportValues.Add("State", _exportState);
        exportValues.Add("Last file", _exportLast);
        exportValues.Add("Last problem", _exportError);
        export.Add(exportValues);
        export.Add(PageKit.Note("Folders are set with the management commands sap-import and sap-export."));
        export.Add(PageKit.Buttons(_refreshStatus));
        right.Finish();

        Controls.Add(new PageSplit(left, right, rightLogical: 360));
        Controls.Add(new PageHeader("SAP mappings", PageKit.Note("SAP code → DN number and customer, copied into every scan of that product.")));
        _search.Click += async (_, _) => await GuardedAsync(token => LoadAsync(_query.Text, 0, token));
        _more.Click += async (_, _) => await GuardedAsync(token => LoadAsync(_applied, _loaded, token));
        _query.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await GuardedAsync(token => LoadAsync(_query.Text, 0, token));
            }
        };
        _save.Click += async (_, _) => await GuardedAsync(SaveAsync);
        _delete.Click += async (_, _) => await GuardedAsync(DeleteAsync);
        _refreshStatus.Click += async (_, _) => await GuardedAsync(StatusAsync);
        _console.Changed += ContextChanged;
        _session.Changed += SessionChanged;
        UseDesignScale();
        RenderNow();
    }

    protected override void OnClosing()
    {
        _console.Changed -= ContextChanged;
        _session.Changed -= SessionChanged;
        _generation++;
    }

    private void ContextChanged(object? sender, EventArgs e) => OnUi(RenderNow);
    private void SessionChanged(object? sender, EventArgs e) => OnUi(() => ChangeContext(true));

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated && _api is not null)
        {
            ChangeContext(true);
        }
    }

    protected override void RenderNow()
    {
        if (_console is null || _session is null)
        {
            return;
        }
        if (_factory != _console.Factory?.Id || _actor != _session.User)
        {
            ChangeContext(false);
            return;
        }
        var enabled = _factory is not null && Permissions.CanEditConfiguration(_actor) && !_busy;
        foreach (var control in new Control[] { _query, _search, _list, _sap, _dn, _customer, _save, _delete, _refreshStatus })
        {
            control.Enabled = enabled;
        }
        _more.Visible = _loaded < _total;
        _more.Enabled = enabled && _loaded < _total;
    }

    private void ChangeContext(bool force)
    {
        var factory = _console.Factory?.Id;
        var actor = _session.User;
        if (!force && factory == _factory && actor == _actor)
        {
            return;
        }
        _factory = factory;
        _actor = actor;
        _generation++;
        _busy = false;
        _loaded = 0;
        _total = 0;
        _list.Items.Clear();
        _message.Text = factory is null ? "Select a Factory in the top bar first." : "";
        RenderNow();
        if (Visible && factory is not null && Permissions.CanEditConfiguration(actor))
        {
            _ = GuardedAsync(token => LoadAsync(_query.Text, 0, token));
            _ = GuardedAsync(StatusAsync);
        }
    }

    private bool Current(long generation, Guid factory, CurrentUser actor) =>
        !IsDisposed && generation == _generation && _console.Factory?.Id == factory && _session.User == actor;

    private async Task LoadAsync(string? query, int offset, CancellationToken token)
    {
        if (_busy || _factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        var generation = ++_generation;
        _busy = true;
        RenderNow();
        try
        {
            var result = await _api.ListMappingsAsync(factory, query, PageSize, offset, token);
            if (!Current(generation, factory, actor))
            {
                return;
            }
            if (!result.Ok || result.Value is null)
            {
                _message.Text = result.Message;
                return;
            }
            if (offset == 0)
            {
                _list.Items.Clear();
                _applied = query;
                _loaded = 0;
            }
            foreach (var mapping in result.Value.Items)
            {
                var item = new ListViewItem(mapping.SapCode) { Tag = mapping };
                item.SubItems.Add(mapping.DnNumber);
                item.SubItems.Add(mapping.Customer);
                item.SubItems.Add(mapping.Source == "MANUAL" ? "By hand" : "Picklist");
                item.SubItems.Add(mapping.SourceFile ?? "");
                item.SubItems.Add(HistoryPresentation.Time(mapping.UpdatedAt));
                _list.Items.Add(item);
            }
            _loaded += result.Value.Items.Count;
            _total = result.Value.Total;
            _message.Text = _total == 0
                ? (string.IsNullOrWhiteSpace(query) ? "No mappings yet. They arrive with the customer's picklist files." : "Nothing matches.")
                : $"{_total.ToString(CultureInfo.InvariantCulture)} mapping(s).";
        }
        finally
        {
            if (generation == _generation && !IsDisposed)
            {
                _busy = false;
                RenderNow();
            }
        }
    }

    private void FillEditor()
    {
        if (_list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is SapMapping mapping)
        {
            _sap.Text = mapping.SapCode;
            _dn.Text = mapping.DnNumber;
            _customer.Text = mapping.Customer;
            _editMessage.Text = "";
        }
    }

    private async Task SaveAsync(CancellationToken token)
    {
        if (_factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        var sap = _sap.Text.Trim();
        if (!CartonBarcode.IsSapCode(sap))
        {
            _editMessage.Text = "The SAP code must be six digits.";
            return;
        }
        if (_dn.Text.Trim().Length == 0 || _customer.Text.Trim().Length == 0)
        {
            _editMessage.Text = "Enter the DN number and the customer.";
            return;
        }
        var result = await _api.SaveMappingAsync(factory, sap, _dn.Text, _customer.Text, token);
        if (!Current(_generation, factory, actor))
        {
            return;
        }
        _editMessage.Text = result.Ok ? $"Saved SAP {sap}." : result.Message;
        if (result.Ok)
        {
            await LoadAsync(_applied, 0, token);
        }
    }

    private async Task DeleteAsync(CancellationToken token)
    {
        if (_factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        var sap = _sap.Text.Trim();
        if (!CartonBarcode.IsSapCode(sap))
        {
            _editMessage.Text = "Select a mapping or enter its six-digit SAP code.";
            return;
        }
        var answer = MessageBox.Show(this, $"Delete the mapping of SAP {sap}? New scans of this product then get no DN until a picklist brings it again.",
            "Delete mapping", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes || !Current(_generation, factory, actor))
        {
            return;
        }
        var result = await _api.DeleteMappingAsync(factory, sap, token);
        if (!Current(_generation, factory, actor))
        {
            return;
        }
        _editMessage.Text = result.Ok ? $"Deleted SAP {sap}." : result.Message;
        if (result.Ok)
        {
            await LoadAsync(_applied, 0, token);
        }
    }

    private async Task StatusAsync(CancellationToken token)
    {
        if (_factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        var import = await _api.ImportStatusAsync(factory, token);
        var export = await _api.ExportStatusAsync(factory, token);
        if (!Current(_generation, factory, actor))
        {
            return;
        }
        if (import.Ok && import.Value is { } i)
        {
            _importState.Text = !i.Configured ? "Not set up (management command sap-import)"
                : (i.Enabled ? "On, every 60 seconds" : "Off") + $" · {i.Mappings.ToString(CultureInfo.InvariantCulture)} mapping(s)"
                  + (i.LastPollAt is { } polled ? $" · checked {HistoryPresentation.Time(polled)}" : "");
            _importLast.Text = i.LastSuccessAt is { } imported ? $"{HistoryPresentation.Time(imported)} · {i.LastFile}" : "—";
            _importError.Text = SapPresentation.ErrorText(i.LastError);
        }
        else
        {
            _importState.Text = import.Message;
        }
        if (export.Ok && export.Value is { } x)
        {
            _exportState.Text = !x.Configured ? "Not set up (management command sap-export)"
                : (x.Enabled ? (x.Mode == "INTERVAL" ? $"On, every {x.IntervalMinutes} minutes" : "On, when a Batch is unlocked") : "Off")
                  + (x.ColumnsFrom == "history" ? " · History format" : x.Template is { } template ? $" · template {template}" : "")
                  + (x.PendingBatches > 0 ? $" · {x.PendingBatches} batch(es) waiting" : "");
            _exportLast.Text = x.LastSuccessAt is { } done && x.LastFile is { } file ? $"{HistoryPresentation.Time(done)} · {file}" : "—";
            _exportError.Text = SapPresentation.ErrorText(x.LastError);
        }
        else
        {
            _exportState.Text = export.Message;
        }
    }
}
