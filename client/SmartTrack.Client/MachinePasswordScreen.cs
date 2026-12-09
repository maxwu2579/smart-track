using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// The Machine page's Password screen, like the HMI's (screen 211): the level now, LOGIN, CHANGE PASSWORD and
/// LOGOUT (back to USER1), then the levels 0 >> USER1 … 7 >> SYSADMIN, each with whether it has a password and what
/// it unlocks in the profile shown (the rows needing exactly that level; a level also unlocks those below it).
/// </summary>
internal sealed class MachinePasswordScreen : Form
{
    private readonly MachineAccess _access;
    private readonly MachineProfile _profile;
    private readonly ProductionConsole? _console;
    private readonly AuditReporter? _audit;
    private readonly Label _level = new() { AutoSize = true, Font = Theme.Body(20f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 2), UseMnemonic = false };
    private readonly Label _message = new() { AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 0), UseMnemonic = false };
    private readonly TableLayoutPanel _levels = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, BackColor = Theme.Panel, Margin = new Padding(0, 10, 0, 0),
    };

    private MachinePasswordScreen(MachineAccess access, MachineProfile profile, ProductionConsole? console, AuditReporter? audit)
    {
        _access = access;
        _profile = profile;
        _console = console;
        _audit = audit;
        Text = "Password";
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

        var enter = new DarkButton("LOGIN", ButtonKind.Primary) { AutoSize = true, TouchHeight = 44 };
        var change = new DarkButton("CHANGE PASSWORD", ButtonKind.Neutral) { AutoSize = true, TouchHeight = 44 };
        var low = new DarkButton("LOGOUT", ButtonKind.Neutral) { AutoSize = true, TouchHeight = 44 };
        var close = new DarkButton("Close", ButtonKind.Neutral) { AutoSize = true, TouchHeight = 44, DialogResult = DialogResult.Cancel };
        enter.Click += (_, _) => EnterPassword();
        change.Click += (_, _) => Change();
        low.Click += (_, _) =>
        {
            _access.Lock();
            Say(true, "Back to USER1.");
        };

        for (var i = 0; i < 3; i++)
        {
            _levels.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }

        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, BackColor = Theme.Panel };
        layout.Controls.Add(new Label
        {
            AutoSize = true, Text = "LEVEL NOW", Font = Theme.Body(9.5f, FontStyle.Bold), ForeColor = Theme.Ink3, UseMnemonic = false,
        });
        layout.Controls.Add(_level);
        layout.Controls.Add(new Label
        {
            AutoSize = true, ForeColor = Theme.Ink3, UseMnemonic = false, MaximumSize = new Size(Px(1000), 0),
            Text = $"A password unlocks its level and the ones below it. Back to USER1 after {MachineAccess.IdleLimit.TotalMinutes:0} minutes "
                + "without an operation, or with LOGOUT. A function above the level asks for a password when it is used.",
        });
        layout.Controls.Add(PageKit.Buttons(enter, change, low, close));
        layout.Controls.Add(_message);
        // Tall profiles scroll inside the screen rather than past its bottom.
        var list = new Panel { AutoScroll = true, BackColor = Theme.Panel, Margin = new Padding(0) };
        list.Controls.Add(_levels);
        layout.Controls.Add(list);
        Controls.Add(layout);
        CancelButton = close;
        Fill();
        var screen = Screen.FromControl(this).WorkingArea;
        var wanted = _levels.GetPreferredSize(Size.Empty);
        list.Size = new Size(wanted.Width + SystemInformation.VerticalScrollBarWidth, Math.Min(wanted.Height, (int)(screen.Height * 0.55)));
    }

    public static void Show(IWin32Window owner, MachineAccess access, MachineProfile profile, ProductionConsole? console, AuditReporter? audit)
    {
        using var screen = new MachinePasswordScreen(access, profile, console, audit);
        screen.ShowDialog(owner);
    }

    private int Px(int logical) => PageKit.Px(this, logical);

    // The levels, as the HMI lists them (0 >> USER1 …), with their password and what they unlock here.
    private void Fill()
    {
        var now = _access.Level;
        _level.Text = $"{now} >> {MachineLevels.Name(now)}";
        _level.ForeColor = now > MachineLevels.Lowest ? Theme.Cyan : Theme.Ink;
        var set = _access.Passwords.Levels();
        _levels.SuspendLayout();
        foreach (Control control in _levels.Controls.Cast<Control>().ToList())
        {
            control.Dispose();
        }

        _levels.Controls.Clear();
        _levels.RowStyles.Clear();
        _levels.RowCount = 0;
        Row("LEVEL", "PASSWORD", $"WHAT IT UNLOCKS IN \"{_profile.Name}\"", header: true, unlocked: false);
        // Levels 0 to 5; the highest (SYSADMIN) has a fixed password and is not listed.
        for (var level = MachineLevels.Lowest; level <= MachineLevels.Changeable; level++)
        {
            var rows = _profile.Items.Where(item => item.Writes && item.Level == level).ToList();
            var unlocks = rows.Count == 0 ? "—" : string.Join("\n", rows.GroupBy(MachineProfile.GroupOf)
                .Select(group => $"{group.Key}: {string.Join(", ", group.Select(item => item.Name))}"));
            var password = level == MachineLevels.Lowest ? "none needed" : set.Contains(level) ? "set" : "not set";
            Row($"{level} >> {MachineLevels.Name(level)}", password, unlocks, header: false, unlocked: level <= now);
        }

        Row("", "", "The highest password is fixed: it unlocks every row and Settings › Machine link, Machine profiles, editing the "
            + "MACHINE page and the passwords.", header: false, unlocked: false);

        _levels.ResumeLayout(true);
    }

    private void Row(string level, string password, string unlocks, bool header, bool unlocked)
    {
        var row = _levels.RowCount++;
        _levels.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Label Cell(string text, int width, Color colour, bool bold) => new()
        {
            AutoSize = true, Text = text, MaximumSize = new Size(width, 0), ForeColor = colour, UseMnemonic = false,
            Font = header ? Theme.Body(9.5f, FontStyle.Bold) : Theme.Body(10f, bold ? FontStyle.Bold : FontStyle.Regular),
            Margin = new Padding(0, header ? 0 : 6, Px(20), header ? 4 : 6),
        };
        var colour = header ? Theme.Ink3 : unlocked ? Theme.GoodText : Theme.Ink2;
        _levels.Controls.Add(Cell(level, Px(220), colour, bold: true), 0, row);
        _levels.Controls.Add(Cell(password, Px(140), header ? Theme.Ink3 : password == "not set" ? Theme.WarnText : Theme.Ink2, bold: false), 1, row);
        _levels.Controls.Add(Cell(unlocks, Px(760), header ? Theme.Ink3 : Theme.Ink, bold: false), 2, row);
    }

    private void Say(bool ok, string text)
    {
        _message.Text = text;
        _message.ForeColor = ok ? Theme.GoodText : Theme.BadText;
        Fill();
    }

    private void EnterPassword()
    {
        if (_access.Passwords.Levels().Count == 0)
        {
            Say(false, "No password is set yet: CHANGE PASSWORD sets one (SYSADMIN first).");
            return;
        }

        if (MachineAccessPrompt.Unlock(this, _access, "Enter your password to log in. The password decides the level.", _console, _audit))
        {
            Say(true, $"Logged in: {MachineLevels.Name(_access.Level)}.");
        }
    }

    // The level, the new password twice; Set or Remove (SYSADMIN, or anyone while SYSADMIN has no password).
    private void Change()
    {
        using var form = new Form
        {
            Text = "Change password", FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Panel, ForeColor = Theme.Ink, Padding = new Padding(16), ShowInTaskbar = false, Font = Theme.Body(10f),
        };
        var level = new DarkCombo { Width = Px(320), DropDownStyle = ComboBoxStyle.DropDownList };
        for (var i = MachineLevels.Lowest + 1; i <= MachineLevels.Changeable; i++)
        {
            level.Items.Add($"{i} >> {MachineLevels.Name(i)}");
        }

        level.SelectedIndex = Math.Clamp(_access.Level, 1, MachineLevels.Changeable) - 1;
        TextBox Box() => new()
        {
            Width = Px(320), BackColor = Theme.Well, ForeColor = Theme.Ink, UseSystemPasswordChar = true, MaxLength = MachinePasswordStore.MaxLength,
        };
        var first = Box();
        var again = Box();
        var problem = new Label { AutoSize = true, ForeColor = Theme.BadText, Visible = false, UseMnemonic = false, MaximumSize = new Size(Px(560), 0) };
        var set = new DarkButton("Set", ButtonKind.Primary) { AutoSize = true };
        var remove = new DarkButton("Remove", ButtonKind.Neutral) { AutoSize = true };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, BackColor = Theme.Panel };
        Label Caption(string text) => new() { AutoSize = true, Text = text, ForeColor = Theme.Ink2, Margin = new Padding(0, 8, 0, 2), UseMnemonic = false };
        layout.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(Px(560), 0), ForeColor = Theme.Ink3, UseMnemonic = false,
            Text = _access.SettingsProtected
                ? "A password is changed by its level or a higher one: unlocked as SUPERVISOR, you change the SUPERVISOR, USER3 and USER2 "
                  + "passwords; only SYSADMIN changes the SYSADMIN one."
                : "SYSADMIN has no password yet: set it first. From then on, a password is changed by its level or a higher one.",
        });
        layout.Controls.Add(Caption("Level"));
        layout.Controls.Add(level);
        layout.Controls.Add(Caption($"New password ({MachinePasswordStore.MinLength} to {MachinePasswordStore.MaxLength} characters)"));
        layout.Controls.Add(first);
        layout.Controls.Add(Caption("New password again"));
        layout.Controls.Add(again);
        layout.Controls.Add(problem);
        layout.Controls.Add(PageKit.Buttons(set, remove, cancel));
        form.Controls.Add(layout);
        form.AcceptButton = set;
        form.CancelButton = cancel;
        void Apply(bool removing)
        {
            if (MachineAccessPrompt.ChangePassword(form, _access, level.SelectedIndex + 1, first.Text, again.Text, removing, _console, _audit)
                is not var (ok, message))
            {
                return;
            }

            if (ok)
            {
                Say(true, message);
                form.DialogResult = DialogResult.OK;
                return;
            }

            problem.Text = message;
            problem.Visible = true;
        }

        set.Click += (_, _) => Apply(removing: false);
        remove.Click += (_, _) => Apply(removing: true);
        form.ShowDialog(this);
    }
}
