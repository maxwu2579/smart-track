using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Operator fixed fields in Fake mode (Phase 1.1G-M2): the fields of the selected
/// Factory, its Products and its Batches. Add a field; change its value or name;
/// disable or enable it. Every change is a new version in the backend; scans
/// recorded earlier keep the values they recorded.
///
/// Read-only while production runs in this window (owner decision D9). The list
/// shown is always the backend's answer; after a save of unknown outcome it is
/// cleared and read again, never left looking saved.
/// </summary>
public sealed class FixedFieldsView : OperatorView
{
    private readonly ProductionConsole _console;
    private readonly FixedFieldEditor _editor;
    private readonly bool _enabled;
    private bool _rendering;
    private bool _busy;
    private bool _pickPending;

    private readonly Label _factoryLabel = NewText("", 900, bold: true);
    private readonly Label _stateLabel = NewText("", 900);
    private readonly Label _readOnlyLabel = NewText("", 900, bold: true);
    private readonly Label _feedbackLabel = NewText("", 900, bold: true);
    private readonly ListView _fieldsList;
    private readonly ComboBox _scopeBox = NewCombo();
    private readonly ComboBox _targetBox = NewCombo();
    private readonly TextBox _nameBox = NewBox();
    private readonly TextBox _valueBox = NewBox();
    private readonly Button _addButton = NewButton("Add fixed field", 130);
    private readonly Label _selectedLabel = NewText("Select a fixed field in the list.", 330);
    private readonly TextBox _editNameBox = NewBox();
    private readonly TextBox _editValueBox = NewBox();
    private readonly Button _saveButton = NewButton("Save changes", 120);
    private readonly Button _toggleButton = NewButton("Disable", 100);
    private readonly Button _discardButton = NewButton("Discard draft / use latest", 190);
    private readonly Button _reloadButton = NewButton("Reload fixed fields", 150);
    private readonly Label _effectiveLabel = NewText("", 330);
    private readonly Button _effectiveButton = NewButton("Show effective fields", 160);

    public FixedFieldsView(ProductionConsole console, FixedFieldEditor editor, IOptions<ClientOptions> options)
    {
        _console = console;
        _editor = editor;
        _enabled = options.Value.FakeScanEnabled;
        _fieldsList = NewList(
            ("Scope", 80), ("Target", 140), ("Name", 140), ("Value", 220), ("State", 80), ("Version", 60));

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _scopeBox.Items.AddRange([.. FixedFieldAddRules.Scopes]);
        _scopeBox.SelectedIndex = 0;
        // A Scope change refills the targets (Render); choosing a target or typing only
        // recomputes the Add state. Changes made by Render itself are ignored (no recursion),
        // and none of these sends a request.
        _scopeBox.SelectedIndexChanged += (_, _) =>
        {
            if (!_rendering)
            {
                Render();
            }
        };
        _targetBox.SelectedIndexChanged += (_, _) =>
        {
            if (!_rendering)
            {
                UpdateAddAction();
            }
        };
        _nameBox.TextChanged += (_, _) => UpdateAddAction();
        _valueBox.TextChanged += (_, _) => UpdateAddAction();
        _fieldsList.SelectedIndexChanged += (_, _) => FieldPicked();
        _editNameBox.TextChanged += (_, _) => DraftEdited();
        _editValueBox.TextChanged += (_, _) => DraftEdited();
        _addButton.Click += async (_, _) => await AddAsync();
        _saveButton.Click += async (_, _) => await ChangeAsync(enabledOverride: null);
        _toggleButton.Click += async (_, _) => await ChangeAsync(enabledOverride: !(_editor.SelectedDraft?.Enabled ?? true));
        _discardButton.Click += (_, _) =>
        {
            if (_editor.DiscardSelectedDraft())
            {
                SyncDraftToControls();
                Render();
            }
        };
        _reloadButton.Click += async (_, _) => await RunAsync(_editor.LoadAsync);
        _effectiveButton.Click += async (_, _) => await ShowEffectiveAsync();
        _console.Changed += Changed;
        _editor.Changed += Changed;
        Render();
    }

    protected override void OnClosing()
    {
        _console.Changed -= Changed;
        _editor.Changed -= Changed;
    }

    private void Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        SyncDraftToControls();
        RenderNow();
    });

    protected override void RenderNow()
    {
        Render();
        // The list follows the selected Factory: read again when it changed.
        if (_enabled && !_busy && _console.Factory is { } factory && _editor.FactoryId != factory.Id)
        {
            _ = RunAsync(_editor.LoadAsync);
        }
    }

    private CustomFieldResponse? Picked => _editor.SelectedField;

    private string TargetText(CustomFieldResponse field) => field.Scope switch
    {
        "FACTORY" => _console.Factory?.Id == field.TargetId ? _console.Factory.Code : field.TargetId.ToString(),
        "PRODUCT" => _console.Products.FirstOrDefault(p => p.Id == field.TargetId)?.Code ?? field.TargetId.ToString(),
        _ => _console.Batches.FirstOrDefault(b => b.Id == field.TargetId)?.Code ?? field.TargetId.ToString(),
    };

    private void Render()
    {
        _rendering = true;
        try
        {
            var factory = _console.Factory;
            _factoryLabel.Text = factory is null
                ? "No Factory is selected. Select one at the top of the window."
                : $"Fixed fields of Factory {factory.Code} - {factory.Name}, its Products and its Batches";
            _factoryLabel.ForeColor = factory is null ? Color.DarkRed : SystemColors.ControlText;
            _stateLabel.Text = _editor.Confirmed
                ? $"{_editor.Fields.Count} fixed field(s), as read from the backend. A scan records the fields in force"
                  + " for its Factory, Product and Batch (Batch over Product over Factory), with History ON only."
                : "The fixed fields are NOT CONFIRMED: not read from the backend yet, or a save had an unknown outcome."
                  + " Reload them.";
            _stateLabel.ForeColor = _editor.Confirmed ? SystemColors.ControlText : Color.DarkRed;
            _readOnlyLabel.Text = _console.CanEditProfiles ? "" : "READ-ONLY: " + FixedFieldEditor.RunningRefusal;

            var picked = _editor.SelectedFieldId;
            var fields = _editor.Fields;
            _fieldsList.BeginUpdate();
            _fieldsList.Items.Clear();
            foreach (var field in fields)
            {
                _fieldsList.Items.Add(new ListViewItem(
                    [field.Scope, TargetText(field), field.Name, field.Value, field.Enabled ? "enabled" : "DISABLED",
                     field.VersionNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)])
                {
                    Tag = field.Id,
                    Selected = field.Id == picked,
                    ForeColor = field.Enabled ? SystemColors.WindowText : SystemColors.GrayText,
                });
            }

            _fieldsList.EndUpdate();

            var scope = _scopeBox.SelectedItem as string ?? "FACTORY";
            var choices = scope switch
            {
                "FACTORY" => factory is null ? [] : [new Choice(factory.Id, $"{factory.Code} - {factory.Name}")],
                "PRODUCT" => _console.Products.Select(p => new Choice(p.Id, $"{p.Code} - {p.Name}")).ToList(),
                _ => _console.Batches.Select(b => new Choice(b.Id, b.Code)).ToList(),
            };
            // Never the previous Scope's target: it is kept only if this Scope's list offers it.
            Fill(_targetBox, choices, FixedFieldAddRules.TargetAfterChange(
                [.. choices.Select(choice => choice.Id)], (_targetBox.SelectedItem as Choice)?.Id));

            var editable = _enabled && _editor.CanEdit && !_busy;
            _scopeBox.Enabled = _targetBox.Enabled = _nameBox.Enabled = _valueBox.Enabled = editable;
            _fieldsList.Enabled = !_busy;
            UpdateAddAction();
            var current = Picked;
            var draft = _editor.SelectedDraft;
            _editNameBox.Enabled = _editValueBox.Enabled = editable && current is not null && draft is not null;
            _saveButton.Enabled = editable && current is not null && draft is not null && _editor.Confirmed;
            _toggleButton.Enabled = editable && current is not null && draft is not null && _editor.Confirmed;
            _discardButton.Enabled = editable && current is not null && draft is not null && _editor.Confirmed
                && (draft.IsDirty || draft.IsStale);
            _toggleButton.Text = draft is { Enabled: false } ? "Enable" : "Disable";
            _reloadButton.Enabled = _enabled && factory is not null && !_busy;
            _effectiveButton.Enabled = _enabled && _console.Product is not null && !_busy;
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>The offered targets of the current Scope (the target box's items).</summary>
    private List<Guid> OfferedTargets() => [.. _targetBox.Items.OfType<Choice>().Select(choice => choice.Id)];

    private void UpdateAddAction() =>
        _addButton.Enabled = FixedFieldAddRules.CanAdd(
            _enabled && _editor.CanEdit && !_busy,
            _scopeBox.SelectedItem as string,
            (_targetBox.SelectedItem as Choice)?.Id,
            OfferedTargets(),
            _nameBox.Text,
            _valueBox.Text);

    private void FieldPicked()
    {
        if (_rendering || _pickPending || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        // The ListView raises SelectedIndexChanged while it is still changing the selection.
        // Rebuilding its rows here (Render) re-entered that change, and the ListView then
        // reported a selected item at index -1 (unhandled ArgumentOutOfRangeException, M3-0).
        // The new selection is applied once the ListView has finished, once per burst of events.
        _pickPending = true;
        OnUi(ApplyPickedField);
    }

    private void ApplyPickedField()
    {
        _pickPending = false;
        if (_rendering)
        {
            return;
        }

        _editor.SelectField(SelectedFieldInList());
        SyncDraftToControls();
        Render();
    }

    /// <summary>The field of the one selected row, read by index with a bounds check; null otherwise.</summary>
    private Guid? SelectedFieldInList()
    {
        var indices = _fieldsList.SelectedIndices;
        if (indices.Count != 1)
        {
            return null;
        }

        var index = indices[0];
        return index >= 0 && index < _fieldsList.Items.Count && _fieldsList.Items[index].Tag is Guid id ? id : null;
    }

    private void DraftEdited()
    {
        if (_rendering || _editor.SelectedDraft is not { } draft)
        {
            return;
        }

        _editor.UpdateSelectedDraft(_editNameBox.Text, _editValueBox.Text, draft.Enabled);
    }

    private void SyncDraftToControls()
    {
        var draft = _editor.SelectedDraft;
        _rendering = true;
        try
        {
            _editNameBox.Text = draft?.Name ?? "";
            _editValueBox.Text = draft?.Value ?? "";
        }
        finally
        {
            _rendering = false;
        }

        var field = Picked;
        _selectedLabel.Text = draft is null
            ? "Select a fixed field in the list."
            : draft.IsMissing
                ? $"{draft.BaseName} (version {draft.ExpectedVersion}) is no longer in the latest backend list. Its draft is retained; saving is disabled."
                : draft.IsStale
                    ? $"STALE DRAFT: backend version {field?.VersionNumber.ToString() ?? "unavailable"}; this draft remains based on version {draft.ExpectedVersion}. Save uses the original version. Use Discard draft to start from the latest version."
                    : $"{field?.Scope ?? "Fixed field"} {(field is null ? "" : TargetText(field) + ": ")}{draft.Name} (based on version {draft.ExpectedVersion}, {(draft.Enabled ? "enabled" : "disabled")})."
                      + " A change is saved as a new version; scans recorded earlier keep their values.";
    }

    private void Show(ConsoleResult result)
    {
        _feedbackLabel.ForeColor = result.Ok ? Color.DarkGreen : Color.DarkRed;
        _feedbackLabel.Text = result.Message;
    }

    private async Task RunAsync(Func<CancellationToken, Task<ConsoleResult>> action)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        Render();
        try
        {
            await GuardedAsync(async token =>
            {
                var result = await action(token);
                if (!IsDisposed)
                {
                    Show(result);
                }
            });
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                Render();
            }
        }
    }

    private async Task AddAsync()
    {
        if (_targetBox.SelectedItem is not Choice target || _scopeBox.SelectedItem is not string scope
            || !FixedFieldAddRules.CanAdd(
                _enabled && _editor.CanEdit && !_busy, scope, target.Id, OfferedTargets(), _nameBox.Text, _valueBox.Text))
        {
            return;
        }

        var name = _nameBox.Text;
        var value = _valueBox.Text;
        await RunAsync(async token =>
        {
            var result = await _editor.CreateAsync(scope, target.Id, name, value, token);
            if (result.Ok && !IsDisposed)
            {
                _nameBox.Text = _valueBox.Text = "";
            }

            return result;
        });
    }

    private async Task ChangeAsync(bool? enabledOverride)
    {
        if (Picked is null || _editor.SelectedDraft is not { } draft)
        {
            return;
        }

        DraftEdited();
        await RunAsync(token => _editor.SaveSelectedAsync(enabledOverride, token));
    }

    private async Task ShowEffectiveAsync()
    {
        if (_console.Product is not { } product)
        {
            return;
        }

        var batch = _console.Batch;
        await RunAsync(async token =>
        {
            var effective = await _editor.EffectiveAsync(product.Id, batch?.Id, token);
            if (!effective.IsConfirmed)
            {
                _effectiveLabel.Text = "";
                return ConsoleResult.Refused($"The effective fields could not be read. {effective.Message}");
            }

            var items = effective.Value!.Items;
            _effectiveLabel.Text = items.Count == 0
                ? $"No fixed field applies to {product.Code}{(batch is null ? "" : $" / {batch.Code}")} now."
                : $"FIXED for {product.Code}{(batch is null ? "" : $" / {batch.Code}")} now: "
                  + string.Join("; ", items.Select(f => $"{f.Name}={f.Value} ({f.Scope})"));
            return ConsoleResult.Done("Effective fixed fields read from the backend (the resolution a scan uses).");
        });
    }

    private void BuildLayout()
    {
        const int groupWidth = 360;

        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = groupWidth + 30, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(6, 4, 0, 4),
        };
        right.Controls.Add(Group(
            "Add a fixed field", groupWidth,
            ("Scope", _scopeBox), ("Target", _targetBox), ("Field name", _nameBox), ("Fixed value", _valueBox),
            ("", Row(_addButton))));
        right.Controls.Add(Group(
            "Selected fixed field", groupWidth,
            ("", _selectedLabel), ("Field name", _editNameBox), ("Fixed value", _editValueBox),
            ("", Row(_saveButton, _toggleButton)), ("", Row(_discardButton))));
        right.Controls.Add(Group(
            "Effective for the Console's Product / Batch", groupWidth, ("", Row(_effectiveButton)), ("", _effectiveLabel)));
        right.Controls.Add(Group("Backend", groupWidth, ("", Row(_reloadButton))));

        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(6, 4, 6, 2),
        };
        top.Controls.AddRange([_factoryLabel, _stateLabel, _readOnlyLabel, _feedbackLabel]);

        var list = new GroupBox
        {
            Text = "Fixed fields of the selected Factory (FIXED values: separate from Camera fields)", Dock = DockStyle.Fill,
        };
        list.Controls.Add(_fieldsList);
        var centre = new Panel { Dock = DockStyle.Fill };
        centre.Controls.Add(list);
        centre.Controls.Add(top);

        Controls.Add(centre);
        Controls.Add(right);

        if (!_enabled)
        {
            _feedbackLabel.Text = "Fake scanning is not enabled in this configuration.";
        }
    }
}
