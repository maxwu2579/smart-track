using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.Client;

/// <summary>
/// The RECIPE screen for a machine run without its HMI, like the HMI's RECIPE LIST and RECIPE SETTING screens: the
/// recipes on the left (NEW, RENAME, DELETE), the selected recipe's values on the right in yellow boxes, each beside the
/// machine's value now. SAVE keeps the typed values in the recipe (not on the machine); LOAD TO MAIN writes the recipe
/// to the machine (then MOVE ALL); COPY keeps the machine's current values in the recipe. Every change that replaces
/// something asks first; each needs the Recipe row's level.
/// </summary>
internal sealed class MachineRecipesDialog : Form
{
    /// <summary>What the dialog needs from the Machine page.</summary>
    public sealed record Hooks(
        Func<MachineReading?> Reading,
        Func<IWin32Window, string, bool> Require,
        Func<IWin32Window, bool> CanOperate,
        Func<MachineRecipeEntry, Task<(bool Ok, string Message)>> LoadAsync,
        Action<string[]> Audit);

    private readonly MachineProfile _profile;
    private readonly MachineRecipeStore _store;
    private readonly Hooks _hooks;
    private readonly IReadOnlyList<MachineItem> _fields;
    private readonly ListBox _list = new()
    {
        BackColor = Theme.Well, ForeColor = Theme.Ink, BorderStyle = BorderStyle.None, Font = Theme.Body(12f, FontStyle.Bold),
        IntegralHeight = false, Margin = new Padding(0, 0, 0, 8),
    };
    private readonly Label _title = new() { AutoSize = true, Font = Theme.Body(16f, FontStyle.Bold), ForeColor = Theme.InfoText, UseMnemonic = false };
    private readonly Label _message = new()
    {
        AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold), Margin = new Padding(0, 8, 0, 0), UseMnemonic = false,
    };
    private readonly Dictionary<string, (TextBox Box, Label Now)> _boxes = new(StringComparer.Ordinal);
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly DarkButton _load = Button("LOAD TO MAIN", ButtonKind.Primary);
    private readonly DarkButton _copy = Button("COPY FROM MACHINE", ButtonKind.Neutral);
    private readonly DarkButton _save = Button("SAVE", ButtonKind.Neutral);
    private readonly DarkButton _undo = Button("UNDO", ButtonKind.Neutral);
    private List<MachineRecipeEntry> _recipes;
    private int _shown = -1;
    private bool _filling;
    private bool _dirty;
    private bool _busy;

    private MachineRecipesDialog(MachineProfile profile, MachineRecipeStore store, Hooks hooks, int? select)
    {
        _profile = profile;
        _store = store;
        _hooks = hooks;
        _fields = MachineRecipes.Fields(profile);
        _recipes = [.. store.List(profile)];
        Text = "Recipes";
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        Padding = new Padding(Px(16));
        ShowInTaskbar = false;
        Font = Theme.Body(10f);
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(Px(1250), area.Width - Px(40)), Math.Min(Px(900), area.Height - Px(40)));
        MinimumSize = new Size(Px(800), Px(500));

        var newRecipe = Button("NEW", ButtonKind.Neutral);
        var rename = Button("RENAME", ButtonKind.Neutral);
        var delete = Button("DELETE", ButtonKind.Neutral);
        var close = Button("CLOSE", ButtonKind.Neutral);
        close.DialogResult = DialogResult.Cancel;

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Panel, Margin = new Padding(0, 0, Px(16), 0) };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(Caption("RECIPE LIST"), 0, 0);
        _list.Dock = DockStyle.Fill;
        left.Controls.Add(_list, 0, 1);
        var listButtons = PageKit.Buttons(newRecipe, rename, delete);
        left.Controls.Add(listButtons, 0, 2);

        // The values, grouped by the panel they come from (LABEL DISPENSE SETTING, the axes, WEIGHT SETTING).
        var values = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, BackColor = Theme.Panel, Margin = new Padding(0),
        };
        for (var column = 0; column < 3; column++)
        {
            values.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }

        var panel = "";
        foreach (var field in _fields)
        {
            var group = MachineProfile.GroupOf(field);
            var heading = MachineProfile.PanelOf(group) is { Length: > 0 } inTab ? inTab : group;
            if (heading != panel)
            {
                panel = heading;
                var title = Caption(heading.ToUpperInvariant());
                title.Margin = new Padding(0, values.RowCount == 0 ? 0 : Px(14), 0, Px(4));
                values.Controls.Add(title, 0, values.RowCount);
                values.SetColumnSpan(title, 3);
                values.RowCount++;
            }

            var row = values.RowCount++;
            values.Controls.Add(new Label
            {
                AutoSize = true, Text = field.Unit.Length > 0 ? $"{field.Name} ({field.Unit})" : field.Name, Font = Theme.Body(10.5f, FontStyle.Bold),
                ForeColor = Theme.Ink2, Anchor = AnchorStyles.Right, Margin = new Padding(0, Px(3), Px(12), Px(3)), UseMnemonic = false,
            }, 0, row);
            var box = new TextBox
            {
                Width = Px(150), BackColor = Theme.Well, ForeColor = Theme.Hex(0xFDE68A), Font = Theme.Body(11f, FontStyle.Bold),
                TextAlign = HorizontalAlignment.Center, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, Px(3), Px(12), Px(3)),
            };
            box.TextChanged += (_, _) =>
            {
                if (!_filling)
                {
                    _dirty = true;
                    UpdateState();
                }
            };
            values.Controls.Add(box, 1, row);
            var now = new Label { AutoSize = true, ForeColor = Theme.Ink3, Anchor = AnchorStyles.Left, Margin = new Padding(0, Px(3), 0, Px(3)), UseMnemonic = false };
            values.Controls.Add(now, 2, row);
            _boxes[MachineRecipes.Key(field)] = (box, now);
        }

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Panel, Margin = new Padding(0, Px(8), 0, Px(8)) };
        scroll.Controls.Add(values);
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Theme.Panel, Margin = new Padding(0) };
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.Controls.Add(_title, 0, 0);
        right.Controls.Add(new Label
        {
            AutoSize = true, ForeColor = Theme.Ink3, UseMnemonic = false, MaximumSize = new Size(Px(820), 0), Margin = new Padding(0, Px(2), 0, 0),
            Text = "Yellow: the value kept in the recipe (SAVE keeps what you type). Grey: the machine's value now. LOAD TO MAIN sends the recipe to "
                + "the machine; COPY FROM MACHINE keeps the machine's values in the recipe.",
        }, 0, 1);
        right.Controls.Add(scroll, 0, 2);
        right.Controls.Add(PageKit.Buttons(_load, _copy, _save, _undo), 0, 3);
        right.Controls.Add(_message, 0, 4);
        right.Controls.Add(PageKit.Buttons(close), 0, 5);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Panel };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(300)));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(left, 0, 0);
        layout.Controls.Add(right, 1, 0);
        Controls.Add(layout);
        CancelButton = close;

        _list.SelectedIndexChanged += (_, _) => Selected();
        newRecipe.Click += (_, _) => New();
        rename.Click += (_, _) => Rename();
        delete.Click += (_, _) => Delete();
        _save.Click += (_, _) => Save();
        _undo.Click += (_, _) =>
        {
            Fill();
            Say(true, "The changes were undone.");
        };
        _copy.Click += (_, _) => Copy();
        _load.Click += async (_, _) => await LoadAsync();
        _timer.Tick += (_, _) => ShowMachine();
        FormClosing += (_, e) =>
        {
            if (_busy || (_dirty && !Discard()))
            {
                e.Cancel = true;
            }
        };
        FormClosed += (_, _) => _timer.Dispose();

        FillList(select);
        _timer.Start();
        ShowMachine();
    }

    /// <summary>Shows the recipes of <paramref name="profile"/>, on recipe <paramref name="select"/> (the machine's) when there is one.</summary>
    public static void Show(IWin32Window owner, MachineProfile profile, MachineRecipeStore store, Hooks hooks, int? select)
    {
        using var dialog = new MachineRecipesDialog(profile, store, hooks, select);
        dialog.ShowDialog(owner);
    }

    private int Px(int logical) => PageKit.Px(this, logical);

    private static DarkButton Button(string text, ButtonKind kind) => new(text, kind, 10f) { AutoSize = true, TouchHeight = 44, UseMnemonic = false };

    private static Label Caption(string text) => new()
    {
        AutoSize = true, Text = text, Font = Theme.Body(10f, FontStyle.Bold), ForeColor = Theme.Ink3, Margin = new Padding(0, 0, 0, 6), UseMnemonic = false,
    };

    private MachineRecipeEntry? Current => _shown >= 0 && _shown < _recipes.Count ? _recipes[_shown] : null;

    private void FillList(int? select)
    {
        _filling = true;
        try
        {
            _list.Items.Clear();
            foreach (var recipe in _recipes)
            {
                _list.Items.Add(recipe.Title);
            }

            var index = select is { } number ? _recipes.FindIndex(recipe => recipe.Number == number) : -1;
            _shown = _recipes.Count == 0 ? -1 : index >= 0 ? index : Math.Clamp(_shown, 0, _recipes.Count - 1);
            _list.SelectedIndex = _shown;
        }
        finally
        {
            _filling = false;
        }

        Fill();
    }

    private void Selected()
    {
        if (_filling || _list.SelectedIndex == _shown)
        {
            return;
        }

        if (_dirty && !Discard())
        {
            _filling = true;
            _list.SelectedIndex = _shown;
            _filling = false;
            return;
        }

        _shown = _list.SelectedIndex;
        Fill();
        Say(true, "");
    }

    private bool Discard() =>
        MessageBox.Show(this, $"Recipe {Current?.Title} has changes that were not saved. Drop them?", "Recipes", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    // The selected recipe's values in the boxes, as the row shows them (its decimals).
    private void Fill()
    {
        _filling = true;
        try
        {
            var recipe = Current;
            _title.Text = recipe is null ? "No recipe yet: NEW makes one." : $"RECIPE {recipe.Title}";
            foreach (var field in _fields)
            {
                var (box, _) = _boxes[MachineRecipes.Key(field)];
                box.Enabled = recipe is not null;
                box.Text = recipe is not null && recipe.Values.TryGetValue(MachineRecipes.Key(field), out var value)
                    ? value.ToString("F" + Math.Clamp(field.Decimals, 0, 6).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                    : "";
            }
        }
        finally
        {
            _filling = false;
        }

        _dirty = false;
        UpdateState();
        ShowMachine();
    }

    private void UpdateState()
    {
        var any = Current is not null;
        _load.Enabled = any && !_busy;
        _copy.Enabled = any && !_busy;
        _save.Enabled = _undo.Enabled = any && _dirty && !_busy;
    }

    // Beside each box: the machine's value now (orange when it is not the box's).
    private void ShowMachine()
    {
        var reading = _hooks.Reading();
        foreach (var field in _fields)
        {
            var (box, now) = _boxes[MachineRecipes.Key(field)];
            var value = reading?.Values.FirstOrDefault(value => value.Item.InRecipe && MachineRecipes.Key(value.Item) == MachineRecipes.Key(field));
            var text = value?.Number is { } number
                ? "machine: " + number.ToString("F" + Math.Clamp(field.Decimals, 0, 6).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                : reading is null ? "machine: not connected" : "machine: —";
            if (now.Text != text)
            {
                now.Text = text;
            }

            var differs = value?.Number is { } shown && double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed)
                          && Math.Abs(shown - typed) > Math.Max(Math.Abs(field.Scale), 0.5 * Math.Pow(10, -field.Decimals)) * 1.01;
            var colour = differs ? Theme.Amber : Theme.Ink3;
            if (now.ForeColor != colour)
            {
                now.ForeColor = colour;
            }
        }
    }

    private void Say(bool ok, string text)
    {
        _message.Text = text;
        _message.ForeColor = ok ? Theme.GoodText : Theme.BadText;
    }

    // The boxes as a recipe's values, or the problems (not a number, out of the row's range).
    private (Dictionary<string, double>? Values, string? Problem) Typed()
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var field in _fields)
        {
            var text = _boxes[MachineRecipes.Key(field)].Box.Text.Trim();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            {
                problems.Add($"{field.Title}: \"{text}\" is not a number (use a point for decimals: 12.5).");
                continue;
            }

            if (MachineCommand.Set(field, value).Problem is { } problem)
            {
                problems.Add(problem);
                continue;
            }

            values[MachineRecipes.Key(field)] = value;
        }

        return problems.Count > 0 ? (null, string.Join(Environment.NewLine, problems.Take(6))) : (values, null);
    }

    private bool Keep(List<MachineRecipeEntry> recipes, int? select, string done, params string[] audit)
    {
        if (_store.Save(_profile, recipes) is { } problem)
        {
            Say(false, problem);
            return false;
        }

        _recipes = [.. _store.List(_profile)];
        _dirty = false;
        FillList(select);
        _hooks.Audit(audit);
        Say(true, done);
        return true;
    }

    private void Save()
    {
        if (Current is not { } recipe)
        {
            return;
        }

        var (values, problem) = Typed();
        if (values is null)
        {
            Say(false, problem!);
            return;
        }

        if (!_hooks.Require(this, $"Changing recipe {recipe.Title}")
            || MessageBox.Show(this, $"Save the changes to recipe {recipe.Title}?\n\nThe values kept in the recipe now are replaced. The machine "
                    + "keeps its own values until LOAD TO MAIN.", "Save recipe", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        var recipes = _recipes.Select(entry => entry.Number == recipe.Number ? entry with { Values = values } : entry).ToList();
        Keep(recipes, recipe.Number, $"Recipe {recipe.Title} saved.", "RecipeSaved", recipe.Number.ToString(CultureInfo.InvariantCulture));
    }

    private void Copy()
    {
        if (Current is not { } recipe || !_hooks.CanOperate(this))
        {
            return;
        }

        if (_hooks.Reading() is not { } reading || MachineRecipes.Current(_profile, reading) is not { } values)
        {
            Say(false, "The machine's values have not all been read yet. Try again in a moment.");
            return;
        }

        if (!_hooks.Require(this, $"Changing recipe {recipe.Title}")
            || MessageBox.Show(this, $"Overwrite recipe {recipe.Title} with the machine's current values?\n\nThe values kept in the recipe now are "
                    + "replaced. This cannot be undone.", "Copy to recipe", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        var recipes = _recipes.Select(entry => entry.Number == recipe.Number ? entry with { Values = values } : entry).ToList();
        Keep(recipes, recipe.Number, $"The machine's values were copied into recipe {recipe.Title}.", "RecipeCopied",
            recipe.Number.ToString(CultureInfo.InvariantCulture));
    }

    private async Task LoadAsync()
    {
        if (Current is not { } recipe || _busy)
        {
            return;
        }

        if (_dirty)
        {
            Say(false, "The recipe has changes that were not saved: SAVE or UNDO them first, then LOAD TO MAIN.");
            return;
        }

        if (!_hooks.CanOperate(this) || !_hooks.Require(this, $"Loading recipe {recipe.Title}"))
        {
            return;
        }

        var trigger = MachineRecipes.NumberRow(_profile)?.Trigger ?? "";
        var pressed = trigger.Length == 0 ? null
            : _profile.Items.FirstOrDefault(item => item.Kind == MachineItemKind.Button
                                                    && string.Equals(item.Address, trigger, StringComparison.OrdinalIgnoreCase))?.Name ?? trigger;
        if (MessageBox.Show(this, $"Load recipe {recipe.Title} to the machine?\n\nThe machine's current values are replaced by the recipe's."
                + (pressed is null ? "" : $" Then {pressed} is pressed: the axes move to the recipe's positions."),
                "Load to main", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        UpdateState();
        Say(true, $"Loading recipe {recipe.Title}…");
        try
        {
            var (ok, message) = await _hooks.LoadAsync(recipe);
            if (!IsDisposed)
            {
                Say(ok, message);
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateState();
            }
        }
    }

    private void New()
    {
        if (_dirty && !Discard())
        {
            return;
        }

        var free = Enumerable.Range(MachineRecipes.MinNumber, MachineRecipes.MaxNumber).FirstOrDefault(number => _recipes.All(recipe => recipe.Number != number));
        if (free == 0)
        {
            Say(false, $"All {MachineRecipes.MaxNumber} recipe numbers are used.");
            return;
        }

        var typed = NumberDialog.Ask(this, "New recipe", $"Number of the new recipe ({MachineRecipes.MinNumber} to {MachineRecipes.MaxNumber}).",
            free.ToString(CultureInfo.InvariantCulture), "Next");
        if (typed is null)
        {
            return;
        }

        if (!int.TryParse(typed.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || MachineRecipes.NumberProblem(number) is not null)
        {
            Say(false, $"\"{typed}\" is not a recipe number ({MachineRecipes.MinNumber} to {MachineRecipes.MaxNumber}).");
            return;
        }

        if (_recipes.FirstOrDefault(recipe => recipe.Number == number) is { } taken)
        {
            Say(false, $"Recipe {number} already exists ({taken.Title}). Choose another number.");
            return;
        }

        var name = NumberDialog.Ask(this, "New recipe", $"Name of recipe {number} (the product or the customer, at most {MachineRecipes.MaxNameLength} characters).",
            "", "Create");
        if (name is null)
        {
            return;
        }

        if (MachineRecipes.NameProblem(name) is { } problem)
        {
            Say(false, problem);
            return;
        }

        if (!_hooks.Require(this, "Making a recipe"))
        {
            return;
        }

        // It starts with the values of the recipe shown (change them, or COPY FROM MACHINE).
        var values = Current?.Values ?? new Dictionary<string, double>(StringComparer.Ordinal);
        var recipes = _recipes.Append(new MachineRecipeEntry(number, name.Trim(), new Dictionary<string, double>(values, StringComparer.Ordinal))).ToList();
        Keep(recipes, number, $"Recipe {number} · {name.Trim()} made with the values of {Current?.Title ?? "nothing"}. Change them, or COPY FROM MACHINE.",
            "RecipeAdded", number.ToString(CultureInfo.InvariantCulture));
    }

    private void Rename()
    {
        if (Current is not { } recipe)
        {
            return;
        }

        var name = NumberDialog.Ask(this, "Rename recipe", $"New name of recipe {recipe.Number} (at most {MachineRecipes.MaxNameLength} characters).",
            recipe.Name, "Rename");
        if (name is null || name.Trim() == recipe.Name)
        {
            return;
        }

        if (MachineRecipes.NameProblem(name) is { } problem)
        {
            Say(false, problem);
            return;
        }

        if (!_hooks.Require(this, $"Renaming recipe {recipe.Title}"))
        {
            return;
        }

        var recipes = _recipes.Select(entry => entry.Number == recipe.Number ? entry with { Name = name.Trim() } : entry).ToList();
        Keep(recipes, recipe.Number, $"Recipe {recipe.Number} renamed to {name.Trim()}.", "RecipeRenamed", recipe.Number.ToString(CultureInfo.InvariantCulture));
    }

    private void Delete()
    {
        if (Current is not { } recipe)
        {
            return;
        }

        if (!_hooks.Require(this, $"Deleting recipe {recipe.Title}")
            || MessageBox.Show(this, $"Delete recipe {recipe.Title}?\n\nIts values are lost. This cannot be undone.", "Delete recipe",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _dirty = false;
        var recipes = _recipes.Where(entry => entry.Number != recipe.Number).ToList();
        Keep(recipes, null, $"Recipe {recipe.Title} deleted.", "RecipeDeleted", recipe.Number.ToString(CultureInfo.InvariantCulture));
    }
}
