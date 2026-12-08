using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Settings › Machine profiles: the profiles of this PC, each a table of rows (what the Machine page shows and may
/// operate, with the PLC addresses). New, Copy, Rename, Delete; rows edited in the table or imported from Excel and
/// exported to Excel. Built-in profiles are shown read only. Saving the profile in use rebuilds the Machine page.
/// Nothing here reads or writes the PLC.
/// </summary>
public sealed class MachineProfilesView : OperatorView
{
    private sealed record ProfileChoice(MachineProfile Profile, bool InUse)
    {
        public override string ToString() => Profile.Name + (InUse ? "   (in use)" : "");
    }

    private readonly MachineMonitor _monitor;
    private readonly MachineProfileStore _store;
    private readonly ProductionConsole? _console;
    private readonly AuditReporter? _audit;
    private readonly ComboBox _profiles = new DarkCombo { Width = 460, DropDownStyle = ComboBoxStyle.DropDownList, Font = Theme.Body(10.5f) };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Top, Height = 520, AllowUserToResizeRows = false, MultiSelect = false, RowHeadersWidth = 36,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
        EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
    };
    private readonly Label _state = new() { AutoSize = true, MaximumSize = new Size(1400, 0), Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false };
    private readonly Label _message = new() { AutoSize = true, MaximumSize = new Size(1400, 0), Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false };
    private readonly DarkButton _save = new("Save profile", ButtonKind.Primary) { AutoSize = true };
    private readonly List<DarkButton> _editing = [];
    private DarkButton _rename = null!;
    private DarkButton _delete = null!;
    private MachineProfile _current = BuiltInProfiles.Fuka;
    // A profile created (New, Copy, Import) but not saved yet.
    private bool _unsaved;
    private bool _dirty;
    private bool _loading;
    private readonly MachineAccess? _access;
    private readonly MachineRecipeStore? _recipes;
    // The profile the unsaved one was copied from: its recipes go with the copy when it is saved.
    private MachineProfile? _copiedFrom;

    // Changing the profiles is a Machine setting: SYSADMIN once SYSADMIN has a password, like the HMI's system screens.
    private bool Allowed(string what) =>
        _access is null || MachineAccessPrompt.RequireSettings(this, _access, what, _console, _audit);

    public MachineProfilesView(MachineMonitor monitor, MachineProfileStore store, ProductionConsole? console = null, AuditReporter? audit = null,
        MachineAccess? access = null, MachineRecipeStore? recipes = null)
    {
        _monitor = monitor;
        _access = access;
        _recipes = recipes;
        _store = store;
        _console = console;
        _audit = audit;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;

        var column = new PageColumn();
        var pick = column.Add(new Section("Profiles"));
        pick.Add(PageKit.Field("Profile", _profiles));
        DarkButton Action(string title, Func<Task> clicked)
        {
            var button = new DarkButton(title, ButtonKind.Neutral) { AutoSize = true };
            button.Click += async (_, _) => await clicked();
            return button;
        }

        _rename = Action("Rename…", () => { Rename(); return Task.CompletedTask; });
        _delete = Action("Delete", () => { Delete(); return Task.CompletedTask; });
        // One row that does not wrap: a wrapping row is measured narrow by the section and leaves empty space below.
        pick.Add(PageKit.Buttons(
            Action("New…", () => { New(); return Task.CompletedTask; }),
            Action("Copy…", () => { Copy(); return Task.CompletedTask; }),
            _rename, _delete,
            Action("Import from Excel…", () => { Import(); return Task.CompletedTask; }),
            Action("Export to Excel…", () => { Export(); return Task.CompletedTask; }))).WrapContents = false;
        pick.Add(_state);

        var rows = column.Add(new Section("Rows"));
        rows.Add(PageKit.Note("One row per thing on the MACHINE page. Kind: Value (shows a D register), Setting (shows it and changes it), "
            + "Reset (shows it, writes 0), Switch (M on/off), Button (M press), Hold (M on while held: a jog), Alarm (red, only while on), Lamp (green), Recipe (the "
            + "machine's recipe number, loaded with Load… and when the console's product changes). Address: D100, D100.3 (bit 3), M12, "
            + "X10, Y5 (X and Y octal), SM400, SD210 (X, Y, SM, SD read only). Type for D: Int16, Int32 (two registers), Float. "
            + "Shown value = PLC value × Scale. Texts: 0=Off;1=On. Min / Max limit a Setting. Confirm: ask before writing. Status: a bit a Button shows (HOMING...). Trigger: an M "
            + "bit pressed after a Setting or Recipe is written. Level: the password level needed to operate it, as on the HMI (passwords in "
            + "Settings › Machine link). Rows with the same Group form one section; Tab / Panel (like Auto axis / Vertical Axis) makes a framed panel inside a tab. The last empty line adds a row."));
        rows.Add(_grid);
        var moveUp = Action("Move up", () => { MoveRow(-1); return Task.CompletedTask; });
        var moveDown = Action("Move down", () => { MoveRow(1); return Task.CompletedTask; });
        var remove = Action("Delete row", () => { RemoveRow(); return Task.CompletedTask; });
        var undo = Action("Undo changes", () => { Undo(); return Task.CompletedTask; });
        _editing.AddRange([moveUp, moveDown, remove, undo, _save]);
        rows.Add(PageKit.Buttons(moveUp, moveDown, remove, undo, _save)).WrapContents = false;
        rows.Add(_message);
        column.Finish();
        Controls.Add(column);
        Controls.Add(new PageHeader("Machine profiles", PageKit.Note("What the MACHINE page shows and may operate, for each kind of machine. Choose the one in use in Settings › Machine link.")));

        StyleGrid();
        _save.Click += (_, _) => Save();
        _profiles.SelectedIndexChanged += (_, _) => Picked();
        _grid.CellValueChanged += (_, _) => Changed();
        _grid.RowsRemoved += (_, _) => Changed();
        _grid.UserAddedRow += (_, _) => Changed();
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty && _grid.CurrentCell is DataGridViewCheckBoxCell or DataGridViewComboBoxCell)
            {
                _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
        _grid.DataError += (_, e) => e.ThrowException = false;
        _monitor.SourceChanged += SourceChanged;
        ShowProfile(_monitor.Profile, unsaved: false);
    }

    protected override void OnClosing() => _monitor.SourceChanged -= SourceChanged;

    private void SourceChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(RenderNow);
        }
    }

    protected override void RenderNow()
    {
        Fill();
        UpdateState();
    }

    // --- the grid ----------------------------------------------------------------------------------------------------

    private void StyleGrid()
    {
        Theme.DoubleBuffer(_grid);
        _grid.BackgroundColor = Theme.Well;
        _grid.GridColor = Theme.Line;
        _grid.EnableHeadersVisualStyles = false;
        _grid.DefaultCellStyle.BackColor = Theme.Well;
        _grid.DefaultCellStyle.ForeColor = Theme.Ink;
        _grid.DefaultCellStyle.SelectionBackColor = Theme.Panel2;
        _grid.DefaultCellStyle.SelectionForeColor = Theme.Ink;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Panel2;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Ink2;
        _grid.RowHeadersDefaultCellStyle.BackColor = Theme.Panel2;
        _grid.RowHeadersDefaultCellStyle.ForeColor = Theme.Ink3;
        DataGridViewColumn Text(string name, float weight) =>
            new DataGridViewTextBoxColumn { Name = name, HeaderText = name, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable };
        DataGridViewColumn Choice(string name, float weight, string[] values)
        {
            var choice = new DataGridViewComboBoxColumn
            {
                Name = name, HeaderText = name, FillWeight = weight, FlatStyle = FlatStyle.Flat,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
            };
            choice.Items.AddRange(values.Cast<object>().ToArray());
            return choice;
        }

        _grid.Columns.AddRange(
            Text("Group", 90), Text("Name", 150), Choice("Kind", 70, Enum.GetNames<MachineItemKind>()), Text("Address", 60),
            Choice("Type", 60, ["", .. Enum.GetNames<MachineDataType>()]), Text("Scale", 45), Text("Decimals", 45), Text("Unit", 40),
            Text("Texts", 160), Text("Minimum", 50), Text("Maximum", 50),
            new DataGridViewCheckBoxColumn { Name = "Confirm", HeaderText = "Confirm", FillWeight = 45 }, Text("Trigger", 50), Text("Status", 50),
            Choice("Level", 70, [.. MachineLevels.Names]), Choice("Top bar", 50, ["", nameof(MachineBarPlace.Left), nameof(MachineBarPlace.Right)]),
            new DataGridViewCheckBoxColumn { Name = "In recipe", HeaderText = "In recipe", FillWeight = 45 });
    }

    private void ShowProfile(MachineProfile profile, bool unsaved)
    {
        _loading = true;
        try
        {
            _current = profile;
            _unsaved = unsaved;
            _grid.Rows.Clear();
            foreach (var item in profile.Items)
            {
                _grid.Rows.Add(item.Group, item.Name, item.Kind.ToString(), item.Address, item.IsBit ? "" : item.Type.ToString(),
                    item.IsBit ? "" : item.Scale.ToString("R", CultureInfo.InvariantCulture),
                    item.IsBit ? "" : item.Decimals.ToString(CultureInfo.InvariantCulture), item.Unit, item.Texts,
                    item.Minimum?.ToString("R", CultureInfo.InvariantCulture) ?? "", item.Maximum?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                    item.Confirm, item.Trigger, item.Status, MachineLevels.Name(item.Level),
                    item.Bar == MachineBarPlace.None ? "" : item.Bar.ToString(), item.InRecipe);
            }

            _grid.ReadOnly = profile.BuiltIn;
            _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = !profile.BuiltIn;
            _dirty = unsaved;
            _message.Text = "";
        }
        finally
        {
            _loading = false;
        }

        Fill();
        UpdateState();
    }

    private void Changed()
    {
        if (_loading)
        {
            return;
        }

        _dirty = true;
        UpdateState();
    }

    // The profile list, with the one shown selected (an unsaved one is listed too).
    private void Fill()
    {
        _loading = true;
        try
        {
            var profiles = _store.List().Where(profile => profile.Id != _current.Id).ToList();
            profiles.Add(_current);
            profiles = [.. profiles.Where(profile => profile.BuiltIn), .. profiles.Where(profile => !profile.BuiltIn)
                .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)];
            _profiles.BeginUpdate();
            _profiles.Items.Clear();
            foreach (var profile in profiles)
            {
                _profiles.Items.Add(new ProfileChoice(profile, profile.Id == _monitor.Profile.Id));
            }

            _profiles.SelectedIndex = profiles.FindIndex(profile => profile.Id == _current.Id);
            _profiles.EndUpdate();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateState()
    {
        _state.Text = _current.BuiltIn
            ? "Built in: shown read only. Copy it to change it."
            : _unsaved ? "New profile: not saved yet."
            : _dirty ? "Changed: not saved yet."
            : $"Saved · {_current.Items.Count} rows" + (_current.Id == _monitor.Profile.Id ? " · in use on the MACHINE page" : "");
        _state.ForeColor = _current.BuiltIn ? Theme.Ink2 : _dirty ? Theme.WarnText : Theme.GoodText;
        foreach (var button in _editing)
        {
            button.Enabled = !_current.BuiltIn;
        }

        _save.Enabled = !_current.BuiltIn && _dirty;
        _rename.Enabled = _delete.Enabled = !_current.BuiltIn;
    }

    // The rows of the grid as items, or null with every problem shown.
    private List<MachineItem>? Items()
    {
        _grid.EndEdit();
        var items = new List<MachineItem>();
        var problems = new List<string>();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (row.IsNewRow)
            {
                continue;
            }

            string Cell(string name) => Convert.ToString(row.Cells[name].Value, CultureInfo.InvariantCulture)?.Trim() ?? "";
            var line = $"Row {row.Index + 1}";
            if (Enumerable.Range(0, _grid.Columns.Count - 1).All(index => string.IsNullOrWhiteSpace(Convert.ToString(row.Cells[index].Value, CultureInfo.InvariantCulture))))
            {
                continue;
            }

            if (!Enum.TryParse<MachineItemKind>(Cell("Kind"), out var kind))
            {
                problems.Add($"{line}: choose a Kind.");
                continue;
            }

            var type = MachineDataType.Int16;
            if (Cell("Type") is { Length: > 0 } typeText)
            {
                Enum.TryParse(typeText, out type);
            }

            double? Number(string name)
            {
                var text = Cell(name);
                if (text.Length == 0)
                {
                    return null;
                }

                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
                {
                    return value;
                }

                problems.Add($"{line}: {name} \"{text}\" is not a number (use a point for decimals).");
                return null;
            }

            var item = new MachineItem
            {
                Group = Cell("Group"), Name = Cell("Name"), Kind = kind, Address = Cell("Address").ToUpperInvariant(), Type = type,
                Scale = Number("Scale") ?? 1, Decimals = (int)Math.Round(Number("Decimals") ?? 0), Unit = Cell("Unit"), Texts = Cell("Texts"),
                Minimum = Number("Minimum"), Maximum = Number("Maximum"), Confirm = row.Cells["Confirm"].Value is true,
                Trigger = Cell("Trigger").ToUpperInvariant(), Status = Cell("Status").ToUpperInvariant(), Level = MachineLevels.Parse(Cell("Level")) ?? MachineLevels.Lowest,
                Bar = Enum.TryParse<MachineBarPlace>(Cell("Top bar"), out var bar) ? bar : MachineBarPlace.None,
                InRecipe = row.Cells["In recipe"].Value is true,
            };
            problems.AddRange(MachineProfile.ItemProblems(item).Select(problem => $"{line}: {problem}"));
            items.Add(item);
        }

        if (problems.Count > 0)
        {
            Say(false, string.Join(Environment.NewLine, problems.Take(10)) + (problems.Count > 10 ? $"{Environment.NewLine}… {problems.Count - 10} more." : ""));
            return null;
        }

        return items;
    }

    private void MoveRow(int by)
    {
        if (_grid.CurrentRow is not { IsNewRow: false } row)
        {
            return;
        }

        var to = row.Index + by;
        if (to < 0 || to >= _grid.Rows.Count - (_grid.AllowUserToAddRows ? 1 : 0))
        {
            return;
        }

        var column = _grid.CurrentCell?.ColumnIndex ?? 0;
        _grid.Rows.RemoveAt(row.Index);
        _grid.Rows.Insert(to, row);
        _grid.CurrentCell = _grid.Rows[to].Cells[column];
        Changed();
    }

    private void RemoveRow()
    {
        if (_grid.CurrentRow is { IsNewRow: false } row)
        {
            _grid.Rows.Remove(row);
        }
    }

    // --- profile actions ---------------------------------------------------------------------------------------------

    private bool MayLeave() =>
        !_dirty || MessageBox.Show(this, $"\"{_current.Name}\" has changes that are not saved. Discard them?", "Machine profiles",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void Picked()
    {
        if (_loading || _profiles.SelectedItem is not ProfileChoice { Profile: var picked } || picked.Id == _current.Id)
        {
            return;
        }

        if (!MayLeave())
        {
            Fill();
            return;
        }

        ShowProfile(_store.Find(picked.Id) is { } found && found.Id == picked.Id ? found : picked, unsaved: false);
    }

    private string? AskName(string title, string current)
    {
        var name = NumberDialog.Ask(this, title, "Profile name (for example the machine or the customer's line):", current, "OK")?.Trim();
        if (name is null)
        {
            return null;
        }

        if (MachineProfile.NameProblem(name) is { } problem)
        {
            Say(false, "Profile name: " + problem);
            return null;
        }

        if (_store.List().Any(profile => string.Equals(profile.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            Say(false, $"Another profile is already named \"{name}\".");
            return null;
        }

        return name;
    }

    private string Unique(string name)
    {
        var names = _store.List().Select(profile => profile.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        name = name.Length > MachineProfile.MaxNameLength - 4 ? name[..(MachineProfile.MaxNameLength - 4)].Trim() : name;
        var candidate = name;
        for (var i = 2; names.Contains(candidate); i++)
        {
            candidate = $"{name} {i}";
        }

        return candidate;
    }

    private void New()
    {
        if (!Allowed("Making a profile"))
        {
            return;
        }

        if (!MayLeave() || AskName("New profile", "") is not { } name)
        {
            return;
        }

        ShowProfile(new MachineProfile { Id = MachineProfileStore.NewId(), Name = name }, unsaved: true);
        Say(null, "Add the rows, then Save profile. Use Settings › Machine link's read test to find the addresses.");
    }

    private void Copy()
    {
        if (!Allowed("Copying a profile"))
        {
            return;
        }

        if (!MayLeave() || AskName("Copy profile", Unique(_current.Name.Replace(" (built in)", "", StringComparison.Ordinal) + " copy")) is not { } name)
        {
            return;
        }

        var from = _current;
        ShowProfile(_current with { Id = MachineProfileStore.NewId(), Name = name, BuiltIn = false }, unsaved: true);
        _copiedFrom = from;
        Say(null, "Copied. Change the rows, then Save profile.");
    }

    private void Rename()
    {
        if (!Allowed("Renaming a profile"))
        {
            return;
        }

        if (_current.BuiltIn || AskName("Rename profile", _current.Name) is not { } name)
        {
            return;
        }

        if (_unsaved)
        {
            _current = _current with { Name = name };
            Fill();
            return;
        }

        var renamed = _current with { Name = name };
        if (_store.Save(renamed) is { } problem)
        {
            Say(false, problem);
            return;
        }

        _current = renamed;
        Reported();
        UseIfInUse(renamed);
        Fill();
        UpdateState();
        Say(true, $"Renamed to \"{name}\".");
    }

    private void Delete()
    {
        if (!Allowed("Deleting a profile"))
        {
            return;
        }

        if (_current.BuiltIn)
        {
            return;
        }

        if (_current.Id == _monitor.Profile.Id)
        {
            Say(false, "This profile is in use. Choose another one in Settings › Machine link first.");
            return;
        }

        if (MessageBox.Show(this, $"Delete the profile \"{_current.Name}\"? This cannot be undone (export it to Excel first to keep a copy).",
                "Delete profile", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        if (!_unsaved && _store.Delete(_current.Id) is { } problem)
        {
            Say(false, problem);
            return;
        }

        if (!_unsaved)
        {
            Reported();
        }

        _dirty = false;
        ShowProfile(_monitor.Profile, unsaved: false);
        Say(true, "Deleted.");
    }

    private void Undo()
    {
        if (_current.BuiltIn || !_dirty)
        {
            return;
        }

        if (_unsaved)
        {
            _dirty = false;
            ShowProfile(_monitor.Profile, unsaved: false);
            return;
        }

        ShowProfile(_store.Find(_current.Id), unsaved: false);
    }

    private void Save()
    {
        if (!Allowed("Saving a profile"))
        {
            return;
        }

        if (_current.BuiltIn || Items() is not { } items)
        {
            return;
        }

        var profile = _current with { Items = items };
        if (_store.Save(profile) is { } problem)
        {
            Say(false, problem);
            return;
        }

        if (_copiedFrom is { } from)
        {
            _recipes?.CopyTo(from, profile);
            _copiedFrom = null;
        }

        _current = profile;
        _unsaved = false;
        _dirty = false;
        Reported();
        var inUse = UseIfInUse(profile);
        Fill();
        UpdateState();
        Say(true, $"Saved \"{profile.Name}\" ({items.Count} rows)."
            + (inUse ? " The MACHINE page shows it now." : " Choose it in Settings › Machine link to use it."));
    }

    // The Machine page follows a saved change of the profile in use.
    private bool UseIfInUse(MachineProfile profile)
    {
        if (profile.Id != _monitor.Profile.Id)
        {
            return false;
        }

        _monitor.Use(_monitor.Options, profile);
        return true;
    }

    private void Reported()
    {
        if (_console?.Factory is { } factory)
        {
            _audit?.ReportSettingsChanged(factory.Id, "machine", ["Profiles"]);
        }
    }

    private void Import()
    {
        if (!Allowed("Importing a profile"))
        {
            return;
        }

        using var dialog = new OpenFileDialog
        {
            Title = "Import a machine profile from Excel", Filter = "Excel workbook (*.xlsx)|*.xlsx", CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var (items, problems) = MachineProfileExcel.Read(dialog.FileName);
        if (items is null)
        {
            Say(false, "Not imported:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Take(10))
                + (problems.Count > 10 ? $"{Environment.NewLine}… {problems.Count - 10} more." : ""));
            return;
        }

        if (_current.BuiltIn)
        {
            if (!MayLeave())
            {
                return;
            }

            var name = Path.GetFileNameWithoutExtension(dialog.FileName).Trim();
            ShowProfile(new MachineProfile
            {
                Id = MachineProfileStore.NewId(), Name = Unique(MachineProfile.NameProblem(name) is null ? name : "Imported profile"), Items = items,
            }, unsaved: true);
            Say(null, $"Imported {items.Count} rows as a new profile. Check them, rename it if needed, then Save profile.");
            return;
        }

        if (MessageBox.Show(this, $"Replace the rows of \"{_current.Name}\" with the {items.Count} rows of the workbook? Nothing is saved until you press Save profile.",
                "Import from Excel", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        var unsaved = _unsaved;
        ShowProfile(_current with { Items = items }, unsaved);
        _dirty = true;
        UpdateState();
        Say(null, $"Imported {items.Count} rows. Check them, then Save profile.");
    }

    private void Export()
    {
        var items = _current.BuiltIn ? [.. _current.Items] : Items();
        if (items is null)
        {
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Title = "Export the machine profile to Excel", Filter = "Excel workbook (*.xlsx)|*.xlsx", DefaultExt = "xlsx", AddExtension = true,
            FileName = string.Concat(_current.Name.Select(letter => Path.GetInvalidFileNameChars().Contains(letter) ? '_' : letter)) + ".xlsx",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            MachineProfileExcel.Write(_current with { Items = items }, dialog.FileName);
            Say(true, $"Exported {items.Count} rows to {dialog.FileName}. Edit them in Excel, then Import from Excel.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Say(false, "The file could not be written. If it is open in Excel, close it and try again.");
        }
    }

    private void Say(bool? ok, string text)
    {
        _message.Text = text;
        _message.ForeColor = ok switch { true => Theme.GoodText, false => Theme.BadText, null => Theme.Ink2 };
    }
}
