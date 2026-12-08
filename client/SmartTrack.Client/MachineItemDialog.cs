using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.Client;

/// <summary>
/// One row of a machine profile, edited from the Machine page's edit mode: the same columns as the MACHINE PROFILES
/// table and the Excel file, checked with <see cref="MachineProfile.ItemProblems"/> before it is accepted. Returns the
/// new row, or null when cancelled.
/// </summary>
internal sealed class MachineItemDialog : Form
{
    private static readonly (MachineItemKind Kind, string Text, string Help)[] Kinds =
    [
        (MachineItemKind.Value, "Value — a number shown", "A number shown in a box (D or SD register, like D12)."),
        (MachineItemKind.Setting, "Setting — a number shown and changed", "A number in a box that is clicked to change it, like an HMI numeric entry (D register)."),
        (MachineItemKind.Reset, "Reset — a number with RESET", "A number with a RESET button that writes 0, like a counter (D register; Int32 for a 32-bit counter)."),
        (MachineItemKind.Switch, "Switch — on / off", "An on/off button, like an HMI maintained button or selector (M bit, like M400)."),
        (MachineItemKind.Button, "Button — a press", "A press: 1, held 0.3 s, then 0, like an HMI momentary button (M bit, like M410)."),
        (MachineItemKind.Hold, "Hold — on while held (jog)", "On only while the button is held, like an HMI jog button (M bit, like M60). "
            + "Released when let go, when the pointer leaves it, when the page is left, and after 10 s at most."),
        (MachineItemKind.Alarm, "Alarm — red, listed while on", "Listed in red while on (M bit, X, Y, SM, or a bit of a register like D100.3)."),
        (MachineItemKind.Lamp, "Lamp — green dot", "A green dot while on (M bit, X, Y, SM, or a bit of a register like D100.3)."),
        (MachineItemKind.Recipe, "Recipe — the machine's recipe number", "The recipe number, written with LOAD… and offered when the console's product changes (D register; set its trigger)."),
    ];

    private readonly DarkCombo _group = new();
    private readonly TextBox _name = Box();
    private readonly DarkCombo _kind = new();
    private readonly Label _kindHelp = Note();
    private readonly TextBox _address = Box();
    private readonly DarkCombo _type = new();
    private readonly TextBox _scale = Box();
    private readonly TextBox _decimals = Box();
    private readonly TextBox _unit = Box();
    private readonly TextBox _minimum = Box();
    private readonly TextBox _maximum = Box();
    private readonly TextBox _texts = Box();
    private readonly TextBox _trigger = Box();
    private readonly TextBox _status = Box();
    private readonly DarkCombo _level = new();
    private readonly DarkCombo _bar = new();
    private readonly CheckBox _confirm = new()
    {
        Text = "Ask before doing it (switch, button, reset, setting)", AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10f),
        Margin = new Padding(0, 6, 0, 6), UseMnemonic = false,
    };
    private readonly CheckBox _inRecipe = new()
    {
        Text = "Kept in Smart Track's recipes (a machine without HMI)", AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10f),
        Margin = new Padding(0, 6, 0, 6), UseMnemonic = false,
    };
    private readonly Label _problems = new()
    {
        AutoSize = true, ForeColor = Theme.BadText, Font = Theme.Body(10f), Margin = new Padding(0, 6, 0, 6), UseMnemonic = false, Visible = false,
    };
    private readonly List<(Control Field, Func<MachineItemKind, bool> Shown)> _fields = [];

    public MachineItem? Result { get; private set; }

    private MachineItemDialog(string title, MachineItem item, IReadOnlyList<string> groups)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        Padding = new Padding(16);
        ShowInTaskbar = false;
        Font = Theme.Body(10f);
        _kindHelp.MaximumSize = new Size(Px(900), 0);

        foreach (var group in groups)
        {
            _group.Items.Add(group);
        }

        var current = MachineProfile.GroupOf(item);
        if (!_group.Items.Contains(current))
        {
            _group.Items.Add(current);
        }

        _group.SelectedItem = current;
        foreach (var (_, text, _) in Kinds)
        {
            _kind.Items.Add(text);
        }

        _kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, kind => kind.Kind == item.Kind));
        foreach (var type in Enum.GetNames<MachineDataType>())
        {
            _type.Items.Add(type);
        }

        _type.SelectedItem = item.Type.ToString();
        _name.Text = item.Name;
        _address.Text = item.Address;
        _scale.Text = item.Scale.ToString("0.##########", CultureInfo.InvariantCulture);
        _decimals.Text = item.Decimals.ToString(CultureInfo.InvariantCulture);
        _unit.Text = item.Unit;
        _minimum.Text = item.Minimum?.ToString("0.##########", CultureInfo.InvariantCulture) ?? "";
        _maximum.Text = item.Maximum?.ToString("0.##########", CultureInfo.InvariantCulture) ?? "";
        _texts.Text = item.Texts;
        _trigger.Text = item.Trigger;
        _status.Text = item.Status;
        _confirm.Checked = item.Confirm;
        _inRecipe.Checked = item.InRecipe;
        foreach (var (name, index) in MachineLevels.Names.Select((name, index) => (name, index)))
        {
            _level.Items.Add($"{index} {name}{(index == 0 ? " (no password)" : "")}");
        }

        _level.SelectedIndex = Math.Clamp(item.Level, MachineLevels.Lowest, MachineLevels.Top);
        _bar.Items.AddRange(["No", "Left", "Right"]);
        _bar.SelectedIndex = (int)item.Bar is var place and >= 0 and <= 2 ? place : 0;

        // Two fields per line (caption, input, caption, input), so the dialog fits a screen whatever the kind.
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, BackColor = Theme.Panel };
        for (var column = 0; column < 4; column++)
        {
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }

        static bool Always(MachineItemKind kind) => true;
        static bool Number(MachineItemKind kind) => kind is not (MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Hold or MachineItemKind.Alarm or MachineItemKind.Lamp);
        static bool Bounded(MachineItemKind kind) => kind is MachineItemKind.Setting or MachineItemKind.Recipe;
        static bool Named(MachineItemKind kind) => kind is MachineItemKind.Value or MachineItemKind.Switch or MachineItemKind.Button;
        static bool Pressed(MachineItemKind kind) => kind == MachineItemKind.Button;
        Field(layout, 0, 0, "Tab", _group, Always);
        Field(layout, 0, 2, "Name", _name, Always);
        Field(layout, 1, 0, "Kind", _kind, Always, span: 3);
        layout.Controls.Add(_kindHelp, 1, 2);
        layout.SetColumnSpan(_kindHelp, 3);
        Field(layout, 3, 0, "Address", _address, Always);
        Field(layout, 3, 2, "Type", _type, Number);
        Field(layout, 4, 0, "Scale", _scale, Number);
        Field(layout, 4, 2, "Decimals", _decimals, Number);
        var scaleHelp = Note();
        scaleHelp.MaximumSize = new Size(Px(900), 0);
        scaleHelp.Text = "Shown value = PLC value × scale. From a Delta HMI: gain ÷ 10^decimals (gain 0.558 with 1 decimal → 0.0558). "
            + "Type: Int16 one register; Int32 two registers, low first (D instructions); Float two registers (E instructions).";
        layout.Controls.Add(scaleHelp, 1, 5);
        layout.SetColumnSpan(scaleHelp, 3);
        _fields.Add((scaleHelp, Number));
        Field(layout, 6, 0, "Unit", _unit, Number);
        Field(layout, 6, 2, "Texts", _texts, Named);
        Field(layout, 7, 0, "Minimum", _minimum, Bounded);
        Field(layout, 7, 2, "Maximum", _maximum, Bounded);
        Field(layout, 8, 0, "Trigger", _trigger, Bounded);
        var triggerHelp = Note();
        triggerHelp.MaximumSize = new Size(Px(420), 0);
        triggerHelp.Text = "M bit pressed after writing (FUKA recipe: M231). Texts: 0=Reject product;1=Stop machine.";
        layout.Controls.Add(triggerHelp, 2, 8);
        layout.SetColumnSpan(triggerHelp, 2);
        _fields.Add((triggerHelp, kind => Bounded(kind) || Named(kind)));
        static bool Operated(MachineItemKind kind) => kind is not (MachineItemKind.Alarm or MachineItemKind.Lamp or MachineItemKind.Value);
        Field(layout, 9, 0, "Status", _status, Pressed);
        var statusHelp = Note();
        statusHelp.MaximumSize = new Size(Px(420), 0);
        statusHelp.Text = "Bit read to show what the press started (FUKA HOME: M50, with Texts 1=HOMING...). Empty: none.";
        layout.Controls.Add(statusHelp, 2, 9);
        layout.SetColumnSpan(statusHelp, 2);
        _fields.Add((statusHelp, Pressed));
        Field(layout, 10, 0, "Level", _level, Operated);
        var levelHelp = Note();
        levelHelp.MaximumSize = new Size(Px(420), 0);
        levelHelp.Text = "Password level needed to operate it, as the HMI element's level. Passwords: Settings › Machine link.";
        layout.Controls.Add(levelHelp, 2, 10);
        layout.SetColumnSpan(levelHelp, 2);
        _fields.Add((levelHelp, Operated));
        Field(layout, 11, 0, "Top bar", _bar, Number);
        var barHelp = Note();
        barHelp.MaximumSize = new Size(Px(420), 0);
        barHelp.Text = "Also shown above the tabs, on every tab: Left (the recipe) or Right (the speed, large).";
        layout.Controls.Add(barHelp, 2, 11);
        layout.SetColumnSpan(barHelp, 2);
        _fields.Add((barHelp, Number));
        layout.Controls.Add(_confirm, 1, 12);
        layout.SetColumnSpan(_confirm, 3);
        _fields.Add((_confirm, Operated));
        layout.Controls.Add(_inRecipe, 1, 13);
        layout.SetColumnSpan(_inRecipe, 3);
        _fields.Add((_inRecipe, kind => kind == MachineItemKind.Setting));
        layout.Controls.Add(_problems, 1, 14);
        layout.SetColumnSpan(_problems, 3);

        var ok = new DarkButton("Apply", ButtonKind.Primary) { AutoSize = true };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) => Apply();
        var buttons = PageKit.Buttons(ok, cancel);
        layout.Controls.Add(buttons, 1, 15);
        layout.SetColumnSpan(buttons, 3);
        var after = new Label
        {
            AutoSize = true, MaximumSize = new Size(Px(900), 0), ForeColor = Theme.Ink3, Font = Theme.Body(9.5f), Margin = new Padding(0, 8, 0, 0),
            Text = "The change is kept on this page until you press SAVE; nothing is written to the PLC while editing.", UseMnemonic = false,
        };
        layout.Controls.Add(after, 1, 16);
        layout.SetColumnSpan(after, 3);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        _kind.SelectedIndexChanged += (_, _) => KindChanged();
        KindChanged();
    }

    public static MachineItem? Ask(IWin32Window owner, string title, MachineItem item, IReadOnlyList<string> groups)
    {
        using var dialog = new MachineItemDialog(title, item, groups);
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.Result : null;
    }

    private static TextBox Box() => new() { Font = Theme.Body(10.5f) };

    // Sizes in 96-dpi pixels, scaled to this screen (fonts scale by themselves).
    private int Px(int logical) => PageKit.Px(this, logical);

    private static Label Note() => new()
    {
        AutoSize = true, ForeColor = Theme.Ink3, Font = Theme.Body(9.5f), Margin = new Padding(0, 0, 0, 6), UseMnemonic = false,
    };

    private void Field(TableLayoutPanel layout, int row, int column, string caption, Control input, Func<MachineItemKind, bool> shown, int span = 1)
    {
        var label = new Label
        {
            AutoSize = true, Text = caption, ForeColor = Theme.Ink2, Font = Theme.Body(10f, FontStyle.Bold), Anchor = AnchorStyles.Right | AnchorStyles.Top,
            Margin = new Padding(column == 0 ? 0 : Px(16), Px(10), Px(10), 0), UseMnemonic = false,
        };
        layout.Controls.Add(label, column, row);
        Control field = input is TextBox box ? new InputFrame(box) : input;
        field.Width = span == 1 ? Px(300) : Px(300) * 2 + Px(110);
        field.Margin = new Padding(0, Px(3), 0, Px(3));
        field.Anchor = AnchorStyles.Left;
        input.AccessibleName = caption;
        layout.Controls.Add(field, column + 1, row);
        if (span > 1)
        {
            layout.SetColumnSpan(field, span);
        }

        _fields.Add((label, shown));
        _fields.Add((field, shown));
    }

    private MachineItemKind Kind => Kinds[Math.Max(0, _kind.SelectedIndex)].Kind;

    private void KindChanged()
    {
        _kindHelp.Text = Kinds[Math.Max(0, _kind.SelectedIndex)].Help;
        SuspendLayout();
        foreach (var (field, shown) in _fields)
        {
            field.Visible = shown(Kind);
        }

        ResumeLayout(true);
    }

    private void Apply()
    {
        var problems = new List<string>();
        double? Read(TextBox box, string caption, bool optional)
        {
            var text = box.Text.Trim();
            if (text.Length == 0 && optional)
            {
                return null;
            }

            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            {
                return value;
            }

            problems.Add($"{caption}: \"{text}\" is not a number (use a point for decimals: 0.5).");
            return null;
        }

        var kind = Kind;
        var number = kind is not (MachineItemKind.Switch or MachineItemKind.Button or MachineItemKind.Hold or MachineItemKind.Alarm or MachineItemKind.Lamp);
        var bounded = kind is MachineItemKind.Setting or MachineItemKind.Recipe;
        var scale = number ? Read(_scale, "Scale", optional: true) ?? 1 : 1;
        var decimals = number ? Read(_decimals, "Decimals", optional: true) ?? 0 : 0;
        if (decimals != Math.Floor(decimals))
        {
            problems.Add("Decimals: a whole number from 0 to 6.");
        }

        var item = new MachineItem
        {
            Group = (_group.SelectedItem as string ?? "").Trim(),
            Name = _name.Text.Trim(),
            Kind = kind,
            Address = _address.Text.Trim().ToUpperInvariant(),
            Type = number && Enum.TryParse<MachineDataType>(_type.SelectedItem as string, out var type) ? type : MachineDataType.Int16,
            Scale = scale,
            Decimals = (int)Math.Clamp(decimals, -1, 7),
            Unit = number ? _unit.Text.Trim() : "",
            Minimum = bounded ? Read(_minimum, "Minimum", optional: true) : null,
            Maximum = bounded ? Read(_maximum, "Maximum", optional: true) : null,
            Texts = kind is MachineItemKind.Value or MachineItemKind.Switch or MachineItemKind.Button ? _texts.Text.Trim() : "",
            Status = kind == MachineItemKind.Button ? _status.Text.Trim().ToUpperInvariant() : "",
            Trigger = bounded ? _trigger.Text.Trim().ToUpperInvariant() : "",
            Confirm = kind is not (MachineItemKind.Alarm or MachineItemKind.Lamp or MachineItemKind.Value) && _confirm.Checked,
            Level = kind is MachineItemKind.Alarm or MachineItemKind.Lamp or MachineItemKind.Value ? 0 : Math.Max(0, _level.SelectedIndex),
            Bar = number ? (MachineBarPlace)Math.Max(0, _bar.SelectedIndex) : MachineBarPlace.None,
            InRecipe = kind == MachineItemKind.Setting && _inRecipe.Checked,
        };
        problems.AddRange(MachineProfile.ItemProblems(item).Select(problem => char.ToUpperInvariant(problem[0]) + problem[1..]));
        if (problems.Count > 0)
        {
            _problems.Text = string.Join(Environment.NewLine, problems);
            _problems.MaximumSize = new Size(Px(900), 0);
            _problems.Visible = true;
            return;
        }

        Result = item;
        DialogResult = DialogResult.OK;
    }
}
