using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>Versioned ADMIN and OP permissions for the selected Factory.</summary>
public sealed class PermissionsView : OperatorView
{
    private readonly AdminApiClient _api;
    private readonly ProductionConsole _console;
    private readonly UserSession _session;
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        RowHeadersVisible = false, BackgroundColor = Theme.Panel, BorderStyle = BorderStyle.None,
        AccessibleName = "Factory feature permissions", EnableHeadersVisualStyles = false,
    };
    private readonly DarkButton _reload = new("Reload", ButtonKind.Neutral) { AutoSize = true };
    private readonly DarkButton _saveAdmin = new("Save ADMIN", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _saveOperator = new("Save OP", ButtonKind.Primary) { AutoSize = true };
    private readonly Label _message = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private RoleFeatures? _loaded;
    private Guid? _factory;
    private CurrentUser? _actor;
    private long _generation;
    private bool _busy;

    public PermissionsView(AdminApiClient api, ProductionConsole console, UserSession session)
    {
        _api = api; _console = console; _session = session;
        BackColor = Theme.Bg;
        _grid.DefaultCellStyle.BackColor = Theme.Panel;
        _grid.DefaultCellStyle.ForeColor = Theme.Ink;
        _grid.DefaultCellStyle.SelectionBackColor = Theme.Well;
        _grid.DefaultCellStyle.SelectionForeColor = Theme.Ink;
        _grid.DefaultCellStyle.Font = Theme.Body(10f);
        _grid.DefaultCellStyle.Padding = new Padding(4, 5, 4, 5);
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Top;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Ink;
        _grid.ColumnHeadersDefaultCellStyle.Font = Theme.Head(10f, FontStyle.Bold);
        _grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(4, 5, 4, 5);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "feature", HeaderText = "Feature", ReadOnly = true, FillWeight = 36 });
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "admin", HeaderText = "ADMIN", FillWeight = 12 });
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "operator", HeaderText = "OP", FillWeight = 12 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "availability", HeaderText = "Operator availability", ReadOnly = true, FillWeight = 40 });
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 6, 12, 6) };
        actions.Controls.AddRange([_reload, _saveAdmin, _saveOperator, _message]);
        var note = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12), ForeColor = Theme.Ink2,
            Text = "Changes apply at the next action; signed-in users get the new menus when they switch pages." };
        Controls.Add(_grid); Controls.Add(actions); Controls.Add(note);
        Controls.Add(new PageHeader("Permissions", PageKit.Note("Features for the selected Factory.")));
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _grid.CellPainting += PaintPermissionCheckBox;
        _reload.Click += async (_, _) => await GuardedAsync(LoadAsync);
        _saveAdmin.Click += async (_, _) => await GuardedAsync(token => SaveAsync(UserRole.FactoryAdmin, token));
        _saveOperator.Click += async (_, _) => await GuardedAsync(token => SaveAsync(UserRole.Operator, token));
        _console.Changed += ContextChanged;
        _session.Changed += ContextChanged;
        UseDesignScale();
    }

    protected override void OnClosing()
    {
        _console.Changed -= ContextChanged;
        _session.Changed -= ContextChanged;
        _generation++;
    }

    private void ContextChanged(object? sender, EventArgs e) => OnUi(RenderNow);

    protected override void RenderNow()
    {
        if (IsDisposed || Disposing || _api is null) return;
        if (_factory != _console.Factory?.Id || _actor != _session.User)
        {
            _factory = _console.Factory?.Id; _actor = _session.User;
            _generation++; _loaded = null; _grid.Rows.Clear();
            if (Visible && IsHandleCreated) _ = GuardedAsync(LoadAsync);
        }
        var allowed = Permissions.CanManagePermissions(_session.User);
        _grid.Enabled = allowed && !_busy && _loaded is not null;
        _reload.Enabled = allowed && !_busy && _factory is not null;
        _saveAdmin.Visible = Permissions.CanEditRole(_session.User, UserRole.FactoryAdmin);
        _saveOperator.Visible = Permissions.CanEditRole(_session.User, UserRole.Operator);
        _saveAdmin.Enabled = _saveOperator.Enabled = allowed && !_busy && _loaded is not null;
        if (!allowed) _message.Text = "Permissions are available to SUPER and factory admins.";
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated && _api is not null) _ = GuardedAsync(LoadAsync);
    }

    private void Fill()
    {
        _grid.Rows.Clear();
        if (_loaded is null) return;
        foreach (var feature in Permissions.Features)
        {
            var admin = _loaded.Admin.Contains(feature.Key);
            var index = _grid.Rows.Add(feature.Title, admin, _loaded.Operator.Contains(feature.Key),
                !feature.OperatorAllowed ? "Never available to operators" : !admin ? "Enable ADMIN first" : "Available");
            var row = _grid.Rows[index];
            row.Tag = feature.Key;
            row.Cells[1].ReadOnly = !Permissions.CanEditRole(_session.User, UserRole.FactoryAdmin);
            row.Cells[2].ReadOnly = !Permissions.CanGrantOperator(_session.User, feature.Key, _loaded.Admin);
            foreach (var cell in new[] { row.Cells[1], row.Cells[2] })
                if (cell.ReadOnly) { cell.Style.BackColor = Theme.Well; cell.Style.ForeColor = Theme.Ink3; }
        }
    }

    private void PaintPermissionCheckBox(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex is not (1 or 2) || e.Graphics is not { } graphics) return;

        e.PaintBackground(e.CellBounds, true);
        e.Paint(e.CellBounds, DataGridViewPaintParts.Border);
        var readOnly = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex].ReadOnly;
        var side = Math.Min(e.CellBounds.Height - 8, Math.Max(16, e.CellStyle?.Font?.Height ?? _grid.Font.Height));
        var box = new Rectangle(e.CellBounds.X + (e.CellBounds.Width - side) / 2,
            e.CellBounds.Y + (e.CellBounds.Height - side) / 2, side - 1, side - 1);
        var selected = e.Value is true;
        var border = readOnly ? Theme.Ink3 : Theme.Ink;
        using var background = new SolidBrush(selected ? (readOnly ? Theme.Ink3 : Theme.Cyan) : Theme.Well);
        using var outline = new Pen(border, Math.Max(1, side / 16f));
        graphics.FillRectangle(background, box);
        graphics.DrawRectangle(outline, box);
        if (selected)
        {
            using var tick = new Pen(Theme.Panel, Math.Max(2, side / 7f));
            graphics.DrawLines(tick, [
                new Point(box.Left + side / 5, box.Top + side / 2),
                new Point(box.Left + side * 2 / 5, box.Top + side * 7 / 10),
                new Point(box.Left + side * 4 / 5, box.Top + side / 4),
            ]);
        }
        e.Handled = true;
    }

    private async Task LoadAsync(CancellationToken token)
    {
        if (_busy || !Permissions.CanManagePermissions(_session.User) || _console.Factory is not { } factory) return;
        _factory = factory.Id; _actor = _session.User;
        var generation = ++_generation;
        _busy = true; RenderNow();
        try
        {
            var result = await _api.GetRoleFeaturesAsync(factory.Id, token);
            if (generation != _generation) return;
            _loaded = result.Ok ? result.Value : null;
            _message.Text = result.Ok ? "Select features, then save one column." : result.Message;
            Fill();
        }
        finally
        {
            _busy = false; RenderNow();
            if (generation != _generation && Visible) _ = GuardedAsync(LoadAsync);
        }
    }

    private async Task SaveAsync(UserRole role, CancellationToken token)
    {
        if (_busy || _loaded is null || _factory is not { } factory || !Permissions.CanEditRole(_session.User, role)) return;
        _grid.EndEdit();
        var index = role == UserRole.FactoryAdmin ? 1 : 2;
        var selected = _grid.Rows.Cast<DataGridViewRow>().Where(row => row.Cells[index].Value is true)
            .Select(row => (string)row.Tag!).ToArray();
        var generation = _generation;
        _busy = true; RenderNow();
        try
        {
            var result = await _api.SetRoleFeaturesAsync(factory, role, _loaded.Version, selected, token);
            if (generation != _generation) return;
            if (result.Ok && result.Value is { } saved) { _loaded = saved; Fill(); }
            _message.Text = result.Ok ? "Permissions saved." : result.Message;
        }
        finally
        {
            _busy = false; RenderNow();
            if (generation != _generation && Visible) _ = GuardedAsync(LoadAsync);
        }
    }
}
