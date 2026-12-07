using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>Factory-scoped export presentation settings; never locks production or changes scan configuration.</summary>
public sealed class ExportTemplatesView : OperatorView
{
    private readonly FakeScanApiClient _api;
    private readonly ProductionConsole _console;
    private readonly ListBox _templates = new() { Width = 320, Height = 180 };
    private readonly CheckedListBox _sources = new() { Width = 400, Height = 180, CheckOnClick = true };
    private readonly DataGridView _columns = new()
    {
        Width = 850, Height = 260, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, RowHeadersVisible = false,
    };
    private readonly TextBox _name = new() { Width = 400 };
    private readonly ComboBox _zone = new DarkCombo { Width = 160 };
    private readonly ComboBox _format = new DarkCombo { Width = 180 };
    private readonly ComboBox _fieldKind = new DarkCombo { Width = 100 };
    private readonly TextBox _fieldName = new() { Width = 200 };
    private readonly Label _message = new() { AutoSize = true, MaximumSize = new Size(1000, 0), UseMnemonic = false };
    private readonly Label _preview = new() { AutoSize = true, MaximumSize = new Size(1000, 0), UseMnemonic = false };
    private readonly Section _editor = new("Edit template");
    private readonly Button _save = new DarkButton("Save template", ButtonKind.Primary) { AutoSize = true };
    private Guid? _factory;
    private ExportTemplateDefinition? _selected;
    private object? _previousTemplateSelection;
    private long _generation;
    private bool _loading;
    private bool _busy;
    private bool _standard = true;

    public ExportTemplatesView(FakeScanApiClient api, ProductionConsole console)
    {
        _api = api;
        _console = console;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        var left = new PageColumn();
        var body = left.Add(new Section("Templates"));
        var right = new PageColumn();
        right.Add(_editor);
        Controls.Add(new PageSplit(left, right, even: true));
        Controls.Add(new PageHeader("Export templates", new Label { AutoSize = true, Text = "Factory-specific columns, headers, UTC offset and file format. Changes affect exports only." }));
        foreach (var control in new Control[] { _templates, _sources, _name, _zone, _format, _fieldKind, _fieldName })
        {
            control.BackColor = Theme.Well;
            control.ForeColor = Theme.Ink;
        }
        _columns.BackgroundColor = Theme.Well;
        _columns.GridColor = Theme.Line;
        _columns.EnableHeadersVisualStyles = false;
        _columns.DefaultCellStyle.BackColor = Theme.Well;
        _columns.DefaultCellStyle.ForeColor = Theme.Ink;
        _columns.DefaultCellStyle.SelectionBackColor = Theme.Panel2;
        _columns.DefaultCellStyle.SelectionForeColor = Theme.Ink;
        _columns.ColumnHeadersDefaultCellStyle.BackColor = Theme.Panel2;
        _columns.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Ink2;
        body.Add(_message);
        body.Add(_templates);
        Button Action(string title, EventHandler clicked)
        {
            var button = new DarkButton(title, ButtonKind.Neutral) { AutoSize = true };
            button.Click += clicked;
            return button;
        }
        body.Add(PageKit.Buttons(
            Action("New", (_, _) => NewDraft()),
            Action("Duplicate", (_, _) => Duplicate()),
            Action("Rename", (_, _) => { _name.Focus(); _name.SelectAll(); }),
            Action("Delete", async (_, _) => await GuardedAsync(DeleteAsync)),
            Action("Refresh", async (_, _) => await GuardedAsync(RefreshAsync))));
        void Add(string caption, Control control)
        {
            _editor.Add(PageKit.Field(caption, control));
        }
        Add("Template name", _name);
        for (var offset = -720; offset <= 840; offset += 15)
        {
            _zone.Items.Add(new OffsetChoice(offset));
        }
        _zone.SelectedIndex = (480 + 720) / 15;
        _format.Items.AddRange(["Excel (.xlsx)", "CSV (.csv)"]);
        _format.SelectedIndex = 0;
        _fieldKind.Items.AddRange(["FIXED", "CAMERA"]);
        _fieldKind.SelectedIndex = 0;
        Add("Time zone (fixed UTC offset)", _zone);
        Add("File format", _format);
        Add("Available columns (check, then Add; a source may be added more than once)", _sources);
        _editor.Add(Action("Add checked columns", (_, _) => AddChecked()));
        _editor.Add(PageKit.Buttons(_fieldKind, _fieldName, Action("Add field by name", (_, _) => AddField())));
        Theme.DoubleBuffer(_columns);
        _columns.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Source", ReadOnly = true });
        _columns.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Header" });
        Add("Selected columns (edit headers below)", _columns);
        _editor.Add(PageKit.Buttons(Action("Move up", (_, _) => MoveColumn(-1)), Action("Move down", (_, _) => MoveColumn(1)),
            Action("Remove column", (_, _) =>
            {
                if (_columns.CurrentRow is { } row)
                {
                    _columns.Rows.Remove(row);
                }
            }), Action("Preview headers", (_, _) => _preview.Text = string.Join(" | ", Draft().Columns.Select(c => c.Header)))));
        _editor.Add(_save);
        _editor.Add(_preview);
        left.Finish();
        right.Finish();
        _save.Click += async (_, _) => await GuardedAsync(SaveAsync);
        _templates.SelectedIndexChanged += TemplateSelectionChanged;
        _console.Changed += ContextChanged;
        UseDesignScale();
        RenderNow();
    }

    protected override void OnClosing() => _console.Changed -= ContextChanged;
    private void ContextChanged(object? sender, EventArgs e) => OnUi(RenderNow);

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated && _api is not null && !HasUnsavedChanges())
        {
            _ = GuardedAsync(LoadAsync);
        }
    }

    protected override void RenderNow()
    {
        if (_console is null)
        {
            return;
        }
        if (_factory != _console.Factory?.Id)
        {
            _factory = _console.Factory?.Id;
            _loading = true;
            try
            {
                _templates.Items.Clear();
                _previousTemplateSelection = null;
            }
            finally
            {
                _loading = false;
            }
            _sources.Items.Clear();
            _columns.Rows.Clear();
            _selected = null;
            _standard = true;
            _ = GuardedAsync(LoadAsync);
        }
        _editor.Enabled = !_standard && !_busy && _factory is not null;
        _templates.Enabled = !_busy;
    }

    private async Task LoadAsync(CancellationToken token)
    {
        if (_busy)
        {
            return;
        }
        var generation = ++_generation;
        var factory = _console.Factory?.Id;
        _factory = factory;
        if (factory is null)
        {
            _message.Text = "Select a Factory first.";
            return;
        }
        var wanted = _selected?.Id;
        var templates = await _api.GetExportTemplatesAsync(factory.Value, token);
        var sources = await _api.GetExportTemplateSourcesAsync(factory.Value, token);
        if (generation != _generation || factory != _console.Factory?.Id || IsDisposed)
        {
            return;
        }
        _loading = true;
        try
        {
            _templates.Items.Clear();
            _sources.Items.Clear();
            _templates.Items.Add("Standard (built-in; read only)");
            if (templates.IsConfirmed && sources.IsConfirmed)
            {
                _templates.Items.AddRange([.. templates.Value!]);
                _sources.Items.AddRange([.. sources.Value!]);
                _message.Text = $"Factory {_console.Factory?.Code}. Templates can be edited while production runs.";
            }
            else
            {
                _message.Text = "Templates could not be read: " + (!templates.IsConfirmed ? templates.Message : sources.Message);
            }
            var selected = _templates.Items.Cast<object>().OfType<ExportTemplateDefinition>().FirstOrDefault(t => t.Id == wanted);
            _templates.SelectedItem = selected is null ? _templates.Items[0] : selected;
            _previousTemplateSelection = _templates.SelectedItem;
        }
        finally
        {
            _loading = false;
        }
        SelectTemplate();
    }

    private void TemplateSelectionChanged(object? sender, EventArgs e)
    {
        if (_loading || _busy)
        {
            return;
        }
        var nextSelection = _templates.SelectedItem;
        if (Equals(nextSelection, _previousTemplateSelection))
        {
            return;
        }
        if (HasUnsavedChanges() && MessageBox.Show(this,
            "Discard unsaved template changes and switch templates?", "Switch export template",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            _loading = true;
            try
            {
                _templates.SelectedItem = _previousTemplateSelection;
            }
            finally
            {
                _loading = false;
            }
            return;
        }
        _previousTemplateSelection = nextSelection;
        SelectTemplate();
    }

    private bool HasUnsavedChanges()
    {
        if (_standard)
        {
            return false;
        }
        if (_selected is null)
        {
            return true;
        }
        var draft = Draft();
        return draft.Name != _selected.Name
            || draft.UtcOffsetMinutes != _selected.UtcOffsetMinutes
            || draft.FileFormat != _selected.FileFormat
            || !draft.Columns.SequenceEqual(_selected.Columns);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        if (_busy)
        {
            return;
        }
        if (HasUnsavedChanges() && MessageBox.Show(this,
            "Discard unsaved template changes and reload the list?", "Refresh export templates",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            return;
        }
        await LoadAsync(token);
    }

    private void SelectTemplate()
    {
        if (_loading || _busy)
        {
            return;
        }
        _selected = _templates.SelectedItem as ExportTemplateDefinition;
        _standard = _selected is null;
        Fill(_selected?.Name ?? "Standard", _selected?.UtcOffsetMinutes ?? 0, _selected?.FileFormat ?? "xlsx", _selected?.Columns ?? []);
        RenderNow();
        if (_standard)
        {
            _preview.Text = "Standard is the unchanged complete Excel export, including recorded fields and the Export worksheet.";
        }
    }

    private void Fill(string name, int offset, string format, IEnumerable<ExportColumn> columns)
    {
        _name.Text = name;
        _zone.SelectedIndex = (offset + 720) / 15;
        _format.SelectedIndex = format == "csv" ? 1 : 0;
        _columns.Rows.Clear();
        foreach (var column in columns)
        {
            _columns.Rows.Add(column.Source, column.Header);
        }
        _preview.Text = "";
    }

    private void NewDraft()
    {
        if (_busy || _factory is null)
        {
            return;
        }
        ClearSelectionForDraft();
        Fill("New template", 480, "xlsx", [new("barcode", "BARCODE")]);
        RenderNow();
    }

    private void Duplicate()
    {
        if (_busy || _factory is null)
        {
            return;
        }
        var original = _selected;
        ClearSelectionForDraft();
        Fill((original?.Name ?? "Standard") + " copy", original?.UtcOffsetMinutes ?? 480, original?.FileFormat ?? "xlsx",
            original?.Columns ?? ExportTemplateDraft.CoreSources.Select(s => new ExportColumn(s, s)).ToList());
        RenderNow();
        if (original is null)
        {
            _message.Text = "Copied Standard's core columns. Custom templates do not have the field-summary column.";
        }
    }

    private void ClearSelectionForDraft()
    {
        _loading = true;
        try
        {
            _templates.SelectedIndex = -1;
            _previousTemplateSelection = null;
        }
        finally
        {
            _loading = false;
        }
        _selected = null;
        _standard = false;
    }

    private ExportTemplateDraft Draft()
    {
        _columns.EndEdit();
        var draft = new ExportTemplateDraft { Name = _name.Text, UtcOffsetMinutes = (_zone.SelectedItem as OffsetChoice)?.Minutes ?? 480, FileFormat = _format.SelectedIndex == 1 ? "csv" : "xlsx" };
        foreach (DataGridViewRow row in _columns.Rows)
        {
            draft.Columns.Add(new(row.Cells[0].Value?.ToString() ?? "", row.Cells[1].Value?.ToString() ?? ""));
        }
        return draft;
    }

    private void AddColumn(string source, string title)
    {
        var existing = Draft().Columns.Select(c => c.Header).ToHashSet(StringComparer.Ordinal);
        var header = title;
        for (var number = 2; existing.Contains(header); number++)
        {
            header = title + $" ({number})";
        }
        _columns.Rows.Add(source, header);
    }

    private void AddChecked()
    {
        foreach (var source in _sources.CheckedItems.Cast<ExportTemplateSource>())
        {
            AddColumn(source.Source, source.DisplayName);
        }
    }

    private void AddField()
    {
        var name = _fieldName.Text;
        try
        {
            name = name.Normalize();
            var source = (_fieldKind.SelectedIndex == 1 ? "camera:" : "fixed:") + ExportTemplateDraft.NameKey(name);
            if (!ExportTemplateDraft.ValidSource(source))
            {
                _message.Text = _fieldKind.SelectedIndex == 1 ? "相机字段名只能用英文字母开头，后面是英文字母、数字和 _ . -。" : FixedFieldAddRules.NameProblem(name) ?? "字段名不能为空。";
                return;
            }
            AddColumn(source, name);
        }
        catch (ArgumentException)
        {
            _message.Text = "Use a valid field name.";
        }
    }

    private void MoveColumn(int direction)
    {
        if (_columns.CurrentRow is not { } row)
        {
            return;
        }
        var draft = Draft();
        var index = row.Index;
        draft.Move(index, direction);
        Fill(draft.Name, draft.UtcOffsetMinutes, draft.FileFormat, draft.Columns);
        _columns.CurrentCell = _columns.Rows[Math.Clamp(index + direction, 0, draft.Columns.Count - 1)].Cells[1];
    }

    private async Task SaveAsync(CancellationToken token)
    {
        if (_busy || _standard || _factory is not { } factory)
        {
            return;
        }
        var draft = Draft();
        if (draft.Problem() is { } problem)
        {
            _message.Text = problem;
            return;
        }
        _busy = true;
        RenderNow();
        try
        {
            var result = await _api.SaveExportTemplateAsync(factory, _selected?.Id, _selected?.VersionNumber, draft, token);
            if (_factory != factory || IsDisposed)
            {
                return;
            }
            if (result.IsConfirmed)
            {
                _selected = result.Value;
            }
            if (result.IsConfirmed || result.ErrorCode == "stale_version")
            {
                _busy = false;
                await LoadAsync(token);
                _message.Text = result.IsConfirmed ? "Template saved."
                    : "This template was changed elsewhere. Reloaded; your edit was not applied.";
            }
            else
            {
                _message.Text = result.Message;
            }
        }
        finally
        {
            _busy = false;
            RenderNow();
        }
    }

    private async Task DeleteAsync(CancellationToken token)
    {
        if (_busy || _standard || _selected is not { } selected || MessageBox.Show(this, $"Delete template '{selected.Name}'? Recorded scans are unchanged.", "Delete export template", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            return;
        }
        _busy = true;
        RenderNow();
        try
        {
            var result = await _api.DeleteExportTemplateAsync(selected.Id, selected.VersionNumber, token);
            _busy = false;
            await LoadAsync(token);
            _message.Text = result.IsConfirmed ? "Template deleted." : result.ErrorCode == "stale_version"
                ? "This template was changed elsewhere. Reloaded; nothing was deleted." : result.Message;
        }
        finally
        {
            _busy = false;
            RenderNow();
        }
    }

    private sealed record OffsetChoice(int Minutes)
    {
        public override string ToString() => $"UTC{(Minutes >= 0 ? '+' : '-')}{Math.Abs(Minutes) / 60:00}:{Math.Abs(Minutes) % 60:00}";
    }
}
