using System.Globalization;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

/// <summary>An edit draft tied to the exact field version from which it was made.</summary>
public sealed record FixedFieldDraft(
    Guid FieldId,
    int ExpectedVersion,
    string BaseName,
    string BaseValue,
    bool BaseEnabled,
    string Name,
    string Value,
    bool Enabled,
    bool IsStale,
    bool IsMissing,
    long Revision)
{
    public bool IsDirty => Name != BaseName || Value != BaseValue || Enabled != BaseEnabled;
}

/// <summary>
/// The operator's fixed fields of the selected Factory (Phase 1.1G-M2): list,
/// create, change (value, name, enabled). The backend decides what is valid and
/// resolves which fields apply to a scan; this class never computes a value
/// that a scan records.
///
/// Owner decision D9: while production runs in this window, changes are refused
/// here. That is a rule of this window only: another authorised client can change
/// the configuration at any time, and every scan records what applied to it (D10).
///
/// A create or a change is sent once. Its outcome is CONFIRMED (the backend's
/// answer to it), REFUSED (a refusal; nothing was written; a stale version is
/// one), or UNKNOWN. After an UNKNOWN outcome the list is cleared and read again,
/// so a value is never shown as saved when that is not known. A change names the
/// version it was made from, so even a repeated change could not apply twice.
/// Fixed fields take no part in PASS/RED or in a Reject, so an unknown save does
/// not make Start unsafe and Start is not blocked for it.
/// </summary>
public sealed class FixedFieldEditor(FakeScanApiClient api, ProductionConsole console)
{
    public const string RunningRefusal =
        "Fixed fields are read-only while production is running in this window. Stop production to change them."
        + " (Other clients can still change them; every scan records the values that applied to it.)";

    private readonly object _gate = new();
    private IReadOnlyList<CustomFieldResponse> _fields = [];
    private readonly Dictionary<Guid, FixedFieldDraft> _drafts = [];
    private Guid? _factoryId;
    private Guid? _selectedFieldId;
    private bool _confirmed;
    private long _loadGeneration;
    private long _selectionRevision;
    private long _draftRevision;

    /// <summary>Raised after the list or its state changed. Any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>The fields last read from the backend for <see cref="FactoryId"/>; empty when not confirmed.</summary>
    public IReadOnlyList<CustomFieldResponse> Fields
    {
        get { lock (_gate) { return _fields; } }
    }

    public Guid? FactoryId
    {
        get { lock (_gate) { return _factoryId; } }
    }

    /// <summary>True only when <see cref="Fields"/> is the backend's answer and no save of unknown outcome followed.</summary>
    public bool Confirmed
    {
        get { lock (_gate) { return _confirmed; } }
    }

    public Guid? SelectedFieldId
    {
        get { lock (_gate) { return _selectedFieldId; } }
    }

    public CustomFieldResponse? SelectedField
    {
        get
        {
            lock (_gate)
            {
                return _selectedFieldId is { } id ? _fields.FirstOrDefault(candidate => candidate.Id == id) : null;
            }
        }
    }

    public FixedFieldDraft? SelectedDraft
    {
        get
        {
            lock (_gate)
            {
                return _selectedFieldId is { } id && _drafts.TryGetValue(id, out var draft) ? draft : null;
            }
        }
    }

    public bool CanEdit => console.CanEditProfiles && console.Factory is not null;

    public async Task<ConsoleResult> LoadAsync(CancellationToken cancellationToken)
    {
        if (console.Factory is not { } factory)
        {
            lock (_gate)
            {
                _loadGeneration++;
                _fields = [];
                _factoryId = null;
                _confirmed = false;
            }
            Changed?.Invoke(this, EventArgs.Empty);
            return ConsoleResult.Refused("Select a Factory first.");
        }

        long generation;
        long selectionRevision;
        Dictionary<Guid, long> draftRevisions;
        lock (_gate)
        {
            generation = ++_loadGeneration;
            selectionRevision = _selectionRevision;
            draftRevisions = _drafts.ToDictionary(pair => pair.Key, pair => pair.Value.Revision);
        }

        var listed = await api.GetCustomFieldsAsync(factory.Id, cancellationToken);
        if (!listed.IsConfirmed)
        {
            lock (_gate)
            {
                if (generation != _loadGeneration || console.Factory?.Id != factory.Id)
                {
                    return ConsoleResult.Refused("The Factory selection changed while fixed fields were being read; the old response was ignored.");
                }

                _fields = [];
                _factoryId = factory.Id;
                _confirmed = false;
            }
            Changed?.Invoke(this, EventArgs.Empty);
            return ConsoleResult.Refused($"The fixed fields could not be read. {listed.Message}");
        }

        lock (_gate)
        {
            if (generation != _loadGeneration || console.Factory?.Id != factory.Id)
            {
                return ConsoleResult.Refused("The Factory selection changed while fixed fields were being read; the old response was ignored.");
            }

            _fields = listed.Value!.Items;
            _factoryId = factory.Id;
            _confirmed = true;
            var byId = _fields.ToDictionary(field => field.Id);
            foreach (var (id, draft) in _drafts.ToArray())
            {
                if (!byId.TryGetValue(id, out var current))
                {
                    _drafts[id] = draft with { IsStale = true, IsMissing = true };
                    continue;
                }

                var changedWhileLoading = (id == _selectedFieldId && selectionRevision != _selectionRevision)
                    || !draftRevisions.TryGetValue(id, out var revision)
                    || revision != draft.Revision;
                if (!changedWhileLoading && !draft.IsDirty)
                {
                    _drafts[id] = FromField(current, ++_draftRevision);
                }
                else
                {
                    _drafts[id] = draft with
                    {
                        IsStale = current.VersionNumber != draft.ExpectedVersion,
                        IsMissing = false,
                    };
                }
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return ConsoleResult.Done($"{listed.Value.Items.Count} fixed field(s) of Factory {factory.Code} read from the backend.");
    }

    /// <summary>Selects a field while retaining any draft already made for it.</summary>
    public void SelectField(Guid? fieldId)
    {
        lock (_gate)
        {
            if (_selectedFieldId != fieldId)
            {
                _selectionRevision++;
            }
            _selectedFieldId = fieldId;
            if (fieldId is { } id && !_drafts.ContainsKey(id)
                && _fields.FirstOrDefault(candidate => candidate.Id == id) is { } selected)
            {
                _drafts[id] = FromField(selected, ++_draftRevision);
            }
        }
    }

    /// <summary>Updates the selected draft without changing its source version.</summary>
    public void UpdateSelectedDraft(string name, string value, bool enabled)
    {
        lock (_gate)
        {
            if (_selectedFieldId is not { } id || !_drafts.TryGetValue(id, out var draft))
            {
                return;
            }

            _drafts[id] = draft with
            {
                Name = name,
                Value = value,
                Enabled = enabled,
                Revision = ++_draftRevision,
            };
        }
    }

    /// <summary>Explicitly discards the selected draft and starts from the latest confirmed row.</summary>
    public bool DiscardSelectedDraft()
    {
        lock (_gate)
        {
            if (_selectedFieldId is not { } id || !_confirmed
                || _fields.FirstOrDefault(candidate => candidate.Id == id) is not { } selected)
            {
                return false;
            }

            _drafts[id] = FromField(selected, ++_draftRevision);
            return true;
        }
    }

    /// <summary>Saves only the selected draft and its bound expected version.</summary>
    public async Task<ConsoleResult> SaveSelectedAsync(bool? enabledOverride, CancellationToken cancellationToken)
    {
        FixedFieldDraft draft;
        CustomFieldResponse? field;
        var currentFactoryId = console.Factory?.Id;
        lock (_gate)
        {
            if (_selectedFieldId is not { } id || !_drafts.TryGetValue(id, out var selectedDraft))
            {
                return ConsoleResult.Refused("The selected fixed field is no longer present in the latest backend list. Reload and select it again.");
            }

            draft = selectedDraft;
            field = _fields.FirstOrDefault(candidate => candidate.Id == id);
            if (field is null || _factoryId != field.FactoryId || field.FactoryId != currentFactoryId || draft.IsMissing)
            {
                return ConsoleResult.Refused("The selected fixed field is no longer available in this Factory.");
            }
        }

        if (!console.CanEditProfiles)
        {
            return ConsoleResult.Refused(RunningRefusal);
        }

        var enabled = enabledOverride ?? draft.Enabled;
        var changed = await api.ChangeCustomFieldAsync(
            draft.FieldId, draft.ExpectedVersion, draft.Name, draft.Value, enabled, cancellationToken);
        if (changed.Outcome == ApiOutcome.Refused)
        {
            if (changed.ErrorCode == "stale_version")
            {
                var reloaded = await LoadAsync(cancellationToken);
                return ConsoleResult.Refused(
                    "Not saved: the fixed field was changed elsewhere since this draft's version was read."
                    + " Nothing was changed; the draft remains bound to its original version."
                    + (reloaded.Ok ? " Reload or select the current version before editing again." : $" {reloaded.Message}"));
            }

            return ConsoleResult.Refused($"The fixed field was not changed. {changed.Message}");
        }

        if (!changed.IsConfirmed || changed.Value is not { } saved || saved.Id != draft.FieldId
            || saved.FactoryId != field.FactoryId
            || saved.VersionNumber != (changed.StatusCode == 201 ? draft.ExpectedVersion + 1 : draft.ExpectedVersion))
        {
            return await UnknownAsync("changed", changed.Message, cancellationToken);
        }

        lock (_gate)
        {
            if (_drafts.TryGetValue(draft.FieldId, out var currentDraft)
                && currentDraft.Revision == draft.Revision)
            {
                _drafts[draft.FieldId] = FromField(saved, ++_draftRevision);
            }
        }

        var reread = await LoadAsync(cancellationToken);
        var what = changed.StatusCode == 201
            ? $"Fixed field saved as version {saved.VersionNumber.ToString(CultureInfo.InvariantCulture)}: {saved.Name} = {saved.Value}"
              + (saved.Enabled ? "" : " (disabled)") + ". Scans recorded earlier keep their values."
            : "Nothing changed: these are already the current values.";
        return ConsoleResult.Done(what + (reread.Ok ? "" : $" {reread.Message}"));
    }

    public async Task<ConsoleResult> CreateAsync(
        string scope, Guid targetId, string name, string value, CancellationToken cancellationToken)
    {
        if (!console.CanEditProfiles)
        {
            return ConsoleResult.Refused(RunningRefusal);
        }

        if (console.Factory is not { } factory)
        {
            return ConsoleResult.Refused("Select a Factory first.");
        }

        var created = await api.CreateCustomFieldAsync(factory.Id, scope, targetId, name, value, cancellationToken);
        if (created.Outcome == ApiOutcome.Refused)
        {
            return ConsoleResult.Refused($"The fixed field was not created. {created.Message}");
        }

        if (!created.IsConfirmed || created.Value is not { } field || field.FactoryId != factory.Id || field.VersionNumber != 1)
        {
            return await UnknownAsync("created", created.Message, cancellationToken);
        }

        var reloaded = await LoadAsync(cancellationToken);
        return ConsoleResult.Done(
            $"Fixed field {field.Name} = {field.Value} created for {field.Scope} (version 1)."
            + (reloaded.Ok ? "" : $" {reloaded.Message}"));
    }

    public async Task<ConsoleResult> ChangeAsync(
        CustomFieldResponse field, string name, string value, bool enabled, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!console.CanEditProfiles)
        {
            return ConsoleResult.Refused(RunningRefusal);
        }

        var changed = await api.ChangeCustomFieldAsync(field.Id, field.VersionNumber, name, value, enabled, cancellationToken);
        if (changed.Outcome == ApiOutcome.Refused)
        {
            if (changed.ErrorCode == "stale_version")
            {
                var reloaded = await LoadAsync(cancellationToken);
                return ConsoleResult.Refused(
                    "Not saved: the fixed field was changed elsewhere since it was read. Nothing was changed;"
                    + " the list was read again." + (reloaded.Ok ? "" : $" {reloaded.Message}"));
            }

            return ConsoleResult.Refused($"The fixed field was not changed. {changed.Message}");
        }

        // 201: exactly the next version was written; 200: nothing was written. Anything else is not understood.
        if (!changed.IsConfirmed || changed.Value is not { } saved || saved.Id != field.Id
            || saved.VersionNumber != (changed.StatusCode == 201 ? field.VersionNumber + 1 : field.VersionNumber))
        {
            return await UnknownAsync("changed", changed.Message, cancellationToken);
        }

        var reread = await LoadAsync(cancellationToken);
        var what = changed.StatusCode == 201
            ? $"Fixed field saved as version {saved.VersionNumber.ToString(CultureInfo.InvariantCulture)}: {saved.Name} = {saved.Value}"
              + (saved.Enabled ? "" : " (disabled)") + ". Scans recorded earlier keep their values."
            : "Nothing changed: these are already the current values.";
        return ConsoleResult.Done(what + (reread.Ok ? "" : $" {reread.Message}"));
    }

    /// <summary>The fields a scan of this Product (and Batch) would receive now, as the backend resolves them.</summary>
    public Task<ApiResult<ItemList<EffectiveFieldResponse>>> EffectiveAsync(
        Guid productId, Guid? batchId, CancellationToken cancellationToken) =>
        api.GetEffectiveFieldsAsync(productId, batchId, cancellationToken);

    private async Task<ConsoleResult> UnknownAsync(string what, string message, CancellationToken cancellationToken)
    {
        // Not known: nothing on screen may look saved. The list is cleared, then read again.
        Set([], FactoryId, confirmed: false);
        var reloaded = await LoadAsync(cancellationToken);
        return ConsoleResult.Refused(
            $"It is NOT KNOWN whether the fixed field was {what}. {message} It was not sent a second time."
            + (reloaded.Ok
                ? " The list shown is the backend's current state; check it before trying again."
                : $" The list could not be read again: {reloaded.Message}"));
    }

    private void Set(IReadOnlyList<CustomFieldResponse> fields, Guid? factoryId, bool confirmed)
    {
        lock (_gate)
        {
            _fields = fields;
            _factoryId = factoryId;
            _confirmed = confirmed;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static FixedFieldDraft FromField(CustomFieldResponse field, long revision) => new(
        field.Id, field.VersionNumber, field.Name, field.Value, field.Enabled,
        field.Name, field.Value, field.Enabled, IsStale: false, IsMissing: false, revision);
}
