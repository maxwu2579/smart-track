using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>Factory-scoped, read-only audit history.</summary>
public sealed class AuditLogView : OperatorView
{
    private static readonly string[] Actions =
    [
        "login", "logout", "login_failed", "login_locked", "user_created", "user_updated", "password_changed",
        "password_reset", "setting_changed", "settings_changed", "production_started", "production_stopped",
    ];
    private readonly AdminApiClient _api;
    private readonly ProductionConsole _console;
    private readonly UserSession _session;
    private readonly ComboBox _action = new DarkCombo { Width = 220 };
    private readonly CheckBox _fromEnabled = new() { Text = "From (UTC)", AutoSize = true, ForeColor = Theme.Ink };
    private readonly CheckBox _toEnabled = new() { Text = "To (UTC)", AutoSize = true, ForeColor = Theme.Ink };
    private readonly DateTimePicker _from = Picker();
    private readonly DateTimePicker _to = Picker();
    private readonly DarkButton _search = new("Search", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _refresh = new("Refresh", ButtonKind.Neutral) { AutoSize = true };
    private readonly DarkButton _more = new("Load more", ButtonKind.Neutral) { AutoSize = true };
    private readonly Label _message = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private readonly ListView _list;
    private Guid? _factory;
    private CurrentUser? _actor;
    private long _generation;
    private bool _busy;
    private string? _next;
    private Query? _applied;

    private sealed record Query(DateTimeOffset? From, DateTimeOffset? To, string? Action);
    private sealed record ActionChoice(string? Key, string Label)
    {
        public override string ToString() => Label;
    }

    public AuditLogView(AdminApiClient api, ProductionConsole console, UserSession session)
    {
        _api = api;
        _console = console;
        _session = session;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _action.BackColor = Theme.Well;
        _action.ForeColor = Theme.Ink;
        _action.Items.Add(new ActionChoice(null, "(all)"));
        foreach (var action in Actions)
        {
            _action.Items.Add(new ActionChoice(action, AuditPresentation.ActionText(action)));
        }
        _action.SelectedIndex = 0;
        (_from.Value, _to.Value) = HistoryQuery.DefaultUtcPickerRange(TimeProvider.System.GetUtcNow());
        _fromEnabled.CheckedChanged += (_, _) => RenderNow();
        _toEnabled.CheckedChanged += (_, _) => RenderNow();
        _list = NewList(("Time (UTC)", 165), ("Action", 180), ("User", 120), ("Target", 120), ("Details", 480));
        _list.Dock = DockStyle.None;
        _list.Width = 1050;
        _list.Height = 400;
        var left = new PageColumn();
        var filters = left.Add(new Section("Filters"));
        filters.Add(PageKit.Field("Action", _action));
        filters.Add(PageKit.Buttons(_fromEnabled, _from, _toEnabled, _to));
        filters.Add(PageKit.Buttons(_search, _refresh));
        var records = left.Add(new Section("Audit log"));
        records.Add(_message);
        records.Add(_list);
        records.Add(_more);
        left.Finish();
        var right = new PageColumn();
        right.Finish();
        Controls.Add(new PageSplit(left, right, rightLogical: 1));
        Controls.Add(new PageHeader("Audit log", PageKit.Note("Recorded operations for the selected Factory.")));
        _search.Click += async (_, _) => await GuardedAsync(SearchAsync);
        _refresh.Click += async (_, _) => await GuardedAsync(RefreshAsync);
        _more.Click += async (_, _) => await GuardedAsync(MoreAsync);
        _console.Changed += ContextChanged;
        _session.Changed += SessionChanged;
        UseDesignScale();
        RenderNow();
    }

    private static DateTimePicker Picker() => new()
    {
        Format = DateTimePickerFormat.Custom,
        CustomFormat = "yyyy-MM-dd HH:mm:ss",
        ShowCheckBox = false,
        Enabled = false,
        Width = 175,
    };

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
        _action.Enabled = enabled;
        _fromEnabled.Enabled = enabled;
        _toEnabled.Enabled = enabled;
        _from.Enabled = enabled && _fromEnabled.Checked;
        _to.Enabled = enabled && _toEnabled.Checked;
        _search.Enabled = enabled;
        _refresh.Enabled = enabled;
        _list.Enabled = enabled;
        _more.Visible = _next is not null;
        _more.Enabled = enabled && _next is not null;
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
        _next = null;
        _applied = null;
        _list.Items.Clear();
        _message.Text = factory is null ? "Select a Factory in the top bar first." : "";
        RenderNow();
        if (Visible && factory is not null && Permissions.CanEditConfiguration(actor))
        {
            _ = GuardedAsync(SearchAsync);
        }
    }

    private bool Current(long generation, Guid factory, CurrentUser actor) =>
        !IsDisposed && generation == _generation && _console.Factory?.Id == factory && _session.User == actor;

    private Query ReadQuery() => new(
        HistoryQuery.UtcBound(_fromEnabled.Checked, _from.Value),
        HistoryQuery.UtcBound(_toEnabled.Checked, _to.Value),
        (_action.SelectedItem as ActionChoice)?.Key);

    private Task SearchAsync(CancellationToken token) => LoadAsync(ReadQuery(), null, token);
    private Task RefreshAsync(CancellationToken token) => LoadAsync(_applied ?? ReadQuery(), null, token);
    private Task MoreAsync(CancellationToken token) => _applied is not null && _next is not null
        ? LoadAsync(_applied, _next, token) : Task.CompletedTask;

    private async Task LoadAsync(Query query, string? before, CancellationToken token)
    {
        if (_busy || _factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        if (query.From is { } from && query.To is { } to && from >= to)
        {
            _message.Text = "From must be earlier than To.";
            return;
        }
        var generation = ++_generation;
        _busy = true;
        RenderNow();
        try
        {
            var result = await _api.ListAuditAsync(factory, query.From, query.To, query.Action, 200, before, token);
            if (!Current(generation, factory, actor))
            {
                return;
            }
            if (!result.Ok || result.Value is null)
            {
                _message.Text = result.Message;
                return;
            }
            if (before is null)
            {
                _list.Items.Clear();
                _applied = query;
            }
            foreach (var entry in result.Value.Items)
            {
                var item = new ListViewItem(HistoryPresentation.Time(entry.OccurredAt));
                item.SubItems.Add(AuditPresentation.ActionText(entry.Action));
                item.SubItems.Add(AuditPresentation.UserText(entry));
                item.SubItems.Add(AuditPresentation.TargetText(entry));
                item.SubItems.Add(AuditPresentation.Details(entry));
                _list.Items.Add(item);
            }
            _next = result.Value.Next;
            _message.Text = "";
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
}
