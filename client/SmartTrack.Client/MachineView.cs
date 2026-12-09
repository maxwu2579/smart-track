using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// The Machine page: the machine profile in use (Settings › Machine link), read from the PLC about once a second while
/// the page is visible, laid out like the machine's HMI: a bar names the profile's groups like the HMI's screens (MAIN,
/// SETTING, SETTING 2, ALARMS…), the chosen one takes the whole width, and a strip under the bar always shows the
/// active alarms with the alarm group's buttons (ALARM RESET, BUZZER RESET). Each group is a
/// section: switches and buttons on top, then values in boxes like the HMI's (a setting's box is clicked to change
/// it, a reset has RESET), then alarms (only the active ones) and lamps. Settings › Machine link turns the page into an editor of
/// its profile: each button, box and lamp is clicked to change it or right-clicked to move or delete it, a tab is
/// right-clicked to rename, move or delete it, + ADD ROW and + TAB add; nothing is read into or written to the PLC from
/// it, and SAVE keeps the result (a built-in profile is saved as a copy, used from then on). Operating is possible
/// only when Settings › Machine link allows it; each operation is confirmed when its row asks for it, sent one at a
/// time, checked on the PLC where it has a visible result, and audited (address and operation, never a typed name).
/// </summary>
public sealed class MachineView : UserControl
{
    private readonly MachineMonitor _monitor;
    private readonly ProductionConsole? _console;
    private readonly AuditReporter? _audit;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Label _subtitle = new();
    private readonly Label _banner = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Padding = new Padding(16, 6, 16, 6), TextAlign = ContentAlignment.MiddleLeft,
        BackColor = Theme.FakeYellow, ForeColor = Color.Black, Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false,
        Text = "SIMULATED DATA — this page is not connected to the machine yet. The values are invented to show the layout.",
    };
    private readonly Label _status = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Padding = new Padding(16, 6, 16, 6), TextAlign = ContentAlignment.MiddleLeft,
        BackColor = Theme.Panel, Font = Theme.Body(10f), UseMnemonic = false,
    };
    private readonly List<Action<MachineReading?>> _renderers = [];
    private readonly List<DarkButton> _actions = [];
    private readonly List<ValueBox> _boxes = [];
    private Control? _content;
    // The page's tables, innermost first: paused while a reading is shown (see Render).
    private List<Control> _tables = [];
    // One section per group of the profile, built once; the group bar only moves them between the two columns.
    private readonly Dictionary<string, Section> _sections = new(StringComparer.Ordinal);
    private readonly MachinePageChoiceStore? _choices;
    private readonly MachineProfileStore? _profiles;
    private readonly MachineSettingsStore? _settings;
    // Edit mode: the rows being edited (null when not editing), and the profile they started from.
    private List<MachineItem>? _draft;
    private string _draftOf = "";
    // The result of SAVE, shown once the page is built again for the saved profile.
    private string? _saved;
    private readonly List<ContextMenuStrip> _menus = [];
    // The group bar: All and every group but the alarm groups, which are always shown on the right.
    private readonly FlowLayoutPanel _bar = new()
    {
        // Sized in OnLayout: sizing itself, rebuilt while the page was hidden (another profile chosen in Settings), it
        // shrank to its padding and its buttons were gone.
        Dock = DockStyle.Top, AutoSize = false, WrapContents = true, BackColor = Theme.Bg, Padding = new Padding(16, 8, 12, 0),
    };
    private readonly List<(string Group, DarkButton Button, IReadOnlyList<MachineItem> Alarms)> _barButtons = [];
    // The bar above the tabs: the rows marked Top bar, on every tab (FUKA: the recipe on the left, the speed in PPM on the
    // right, large, where the HMI's MAIN shows it).
    private readonly TableLayoutPanel _top = new()
    {
        Dock = DockStyle.Top, AutoSize = false, ColumnCount = 2, RowCount = 1, BackColor = Theme.Panel, Padding = new Padding(16, 6, 16, 6),
        Margin = new Padding(0),
    };
    // The alarm strip under the bar: the alarm group's buttons, then the active alarms (green "No active alarms").
    private readonly FlowLayoutPanel _strip = new()
    {
        Dock = DockStyle.Top, AutoSize = false, WrapContents = true, BackColor = Theme.Panel, Padding = new Padding(16, 6, 12, 2),
        Margin = new Padding(0),
    };
    private readonly Label _stripText = new()
    {
        AutoSize = true, Font = Theme.Body(10.5f, FontStyle.Bold), Margin = new Padding(8, 10, 0, 6), UseMnemonic = false,
    };
    private PageColumn? _left;
    // The rows holding two panels side by side (made again at each Arrange; the sections in them are not theirs).
    private readonly List<TableLayoutPanel> _pairs = [];
    private PageColumn? _right;
    private Section? _noValues;
    private Section? _noAlarms;
    private Label? _noAlarmsNote;
    private string _choice = MachinePageLayout.All;
    // The HMI-like password level: a row above it asks for a password; the bar shows it (LOCK goes back to USER1).
    private readonly MachineAccess? _access;
    // The alarm history (HISTORY in the alarm strip), recorded by MachineAlarmWatch.
    private readonly MachineAlarmHistory? _history;
    private DarkButton? _levelButton;
    // Smart Track's recipes (a machine without its HMI): the store, and its recipes as last read (names on the page).
    private readonly MachineRecipeStore? _recipeStore;
    // The licence (machine lock): its reminder or lock bar under the page header, with ENTER CODE.
    private readonly MachineLockWatch? _lock;
    private readonly TableLayoutPanel _lockBar = new()
    {
        Dock = DockStyle.Top, AutoSize = false, ColumnCount = 2, RowCount = 1, Padding = new Padding(16, 6, 16, 6), Visible = false,
    };
    private readonly Label _lockText = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Font = Theme.Body(13f, FontStyle.Bold), UseMnemonic = false, Margin = new Padding(0, 4, 16, 4),
    };
    private IReadOnlyList<MachineRecipeEntry> _recipeList = [];
    // The recipe shown on the Recipe tab (the HMI's RCPNO): at first the machine's (D250), then the one chosen in the list.
    private int? _rcp;
    // The width the values, buttons and lamps were laid out for (see Available).
    private int _width = 1;
    private bool _relayout;
    private CancellationTokenSource? _closing = new();
    private MachineReading? _last;
    private string _error = "";
    private string _result = "";
    private bool _resultOk;
    private bool _reading;
    private bool _sending;
    // A jog (Hold row) in progress: its button, and whether it is still held (let go while the 1 was being written).
    private MachineHold? _hold;
    private DarkButton? _holdButton;
    private bool _holdWanted;
    private Form? _holdForm;
    private readonly System.Windows.Forms.Timer _holdLimit = new() { Interval = (int)MachineMonitor.MaxHold.TotalMilliseconds };
    // Jogging is armed by a question first (the axis moves while held); it stays armed for a while on this page.
    private DateTimeOffset _jogArmedUntil;
    private static readonly TimeSpan JogArmed = TimeSpan.FromMinutes(5);

    public MachineView(MachineMonitor monitor, IOptions<MachineOptions> options, ProductionConsole? console = null, AuditReporter? audit = null,
        MachinePageChoiceStore? choices = null, MachineProfileStore? profiles = null, MachineSettingsStore? settings = null,
        MachineAccess? access = null, MachineAlarmHistory? history = null, MachineRecipeStore? recipes = null, MachineLockWatch? lockWatch = null)
    {
        _monitor = monitor;
        _lock = lockWatch;
        _recipeStore = recipes;
        _access = access;
        _history = history;
        _choices = choices;
        _profiles = profiles;
        _settings = settings;
        _console = console;
        _audit = audit;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _timer = new System.Windows.Forms.Timer { Interval = Math.Clamp(options.Value.RefreshMilliseconds, 250, 10_000) };
        _timer.Tick += async (_, _) => await RefreshAsync();

        Controls.Add(_strip);
        Controls.Add(_bar);
        Controls.Add(_top);
        Controls.Add(_status);
        Controls.Add(_banner);
        Controls.Add(_lockBar);
        Controls.Add(new PageHeader("Machine", _subtitle));
        BuildLockBar();
        Build();
        monitor.SourceChanged += SourceChanged;
        if (access is not null)
        {
            access.Changed += AccessChanged;
        }

        VisibleChanged += (_, _) =>
        {
            if (!Visible)
            {
                _jogArmedUntil = default;
                _ = ReleaseHoldAsync("The page was left");
            }

            Follow();
        };
        HandleCreated += (_, _) => Follow();
        _holdLimit.Tick += (_, _) => _ = ReleaseHoldAsync($"Held {MachineMonitor.MaxHold.TotalSeconds:0} s, the most at once");
    }

    // The banner, the status line and the group bar span the page; their height follows their content at the current
    // DPI and width (the bar wraps its buttons onto more rows when they do not fit).
    protected override void OnLayout(LayoutEventArgs e)
    {
        // The alarm text wraps beside the buttons rather than past the page's edge.
        var buttons = _strip.Controls.OfType<DarkButton>().Sum(button => button.Width + button.Margin.Horizontal);
        var text = new Size(Math.Max(PageKit.Px(this, 200), Width - _strip.Padding.Horizontal - buttons - PageKit.Px(this, 24)), 0);
        if (_stripText.MaximumSize != text)
        {
            _stripText.MaximumSize = text;
        }

        foreach (var control in new Control[] { _lockBar, _banner, _status, _top, _bar, _strip })
        {
            var height = control.GetPreferredSize(new Size(Math.Max(1, Width), 0)).Height;
            if (control.Height != height)
            {
                control.Height = height;
            }
        }

        base.OnLayout(e);
        // Wider or narrower: the page is built again with as many columns as fit (once the layout is done).
        if (!_relayout && IsHandleCreated && _content is not null && Resized())
        {
            _relayout = true;
            BeginInvoke(() =>
            {
                _relayout = false;
                if (!IsDisposed && Resized())
                {
                    Rebuild();
                }
            });
        }
    }

    // Panels side by side, as on the HMI's screens: one tab shown (not All, not while editing) on a wide enough page.
    private bool TwoColumns => !Editing && _choice != MachinePageLayout.All && _width >= PageKit.Px(this, 1000);

    private int PairGap => PageKit.Px(this, 10);

    // The width a group's rows have: the page's, or half of it beside another panel (less the panel's padding).
    private int GroupWidth(MachineProfile profile, string group) =>
        MachinePageLayout.Paired(profile, group, TwoColumns) ? (_width - PairGap) / 2 - PageKit.Px(this, 28) : _width;

    private bool Resized() => Math.Abs(Available(_choice) - _width) > PageKit.Px(this, 48);

    // The width the values of a tab have: like the HMI, a tab fills the page's width rather than one narrow column.
    // All has the alarms and lamps on the right; one tab has the whole width.
    private int Available(string choice) =>
        Math.Max(PageKit.Px(this, 300), Width - PageKit.Px(this, 70) - (choice == MachinePageLayout.All ? PageKit.Px(this, 532) : 0));

    // Settings › Machine link changed the source or the profile: the page is built again for it.
    private void SourceChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(() =>
            {
                _ = ReleaseHoldAsync("The machine link changed");
                _last = null;
                _error = "";
                _result = _saved ?? "";
                _resultOk = _saved is not null;
                _saved = null;
                if (_draft is not null && _monitor.Profile.Id != _draftOf)
                {
                    _draft = null;
                    _result = "Another machine profile was chosen in Settings › Machine link: the unsaved page changes were dropped.";
                }

                Build();
                _ = RefreshAsync();
            });
        }
    }

    // --- building the page from the profile ---------------------------------------------------------------------

    private bool Editable => _profiles is not null && _settings is not null;

    private bool Editing => _draft is not null;

    // The profile the page shows: the one in use, or the rows being edited.
    private MachineProfile Shown => _draft is { } draft ? _monitor.Profile with { Items = draft } : _monitor.Profile;

    private void Build()
    {
        SuspendLayout();
        _renderers.Clear();
        _actions.Clear();
        _boxes.Clear();
        DisposeSections();
        if (_content is not null)
        {
            Controls.Remove(_content);
            _content.Dispose();
        }

        foreach (var menu in _menus)
        {
            menu.Dispose();
        }

        _menus.Clear();
        var profile = Shown;
        _recipeList = _recipeStore?.List(_monitor.Profile) ?? [];
        _choice = MachinePageLayout.Normalize(profile, Editing ? _choice : _choices?.Load(profile.Id), Editing);
        _width = Available(_choice);
        foreach (var (name, items) in profile.Groups())
        {
            // A panel ("Auto axis / Vertical Axis") is titled by its own name, like a framed box on the HMI screen.
            var section = new Section(!Editing && MachineProfile.PanelOf(name) is { Length: > 0 } panel ? panel : name);
            if (Editing)
            {
                AddEditableGroup(section, name, items);
            }
            else
            {
                AddGroup(section, items, GroupWidth(profile, name));
                if (TwoColumns && MachinePageLayout.Paired(profile, name, twoColumns: true))
                {
                    // Beside another panel it is as high as the taller one: the space left goes under its rows.
                    section.Add(new Panel { Height = 0, Margin = Padding.Empty, BackColor = Color.Transparent });
                    section.RowStyles[^1] = new RowStyle(SizeType.Percent, 100);
                }
            }

            _sections[name] = section;
        }

        _noValues = new Section("Values");
        _noValues.Add(PageKit.Note(Editing ? "No rows here yet: + TAB adds a tab with its first row."
            : "This profile has no values, switches or buttons. Add them in Settings › Machine link (Edit the MACHINE page) or Settings › Machine profiles."));
        _noAlarms = new Section("Alarms");
        _noAlarmsNote = _noAlarms.Add(PageKit.Note("This profile lists no alarms."));
        _left = new PageColumn();
        _right = new PageColumn();
        _content = new PageSplit(_left, _right, 520);
        // Every table, shown or not, innermost first; the columns and the split last.
        _tables = [.. _sections.Values.Concat([_noValues, _noAlarms]).SelectMany(Tables), .. Tables(_content)];
        BuildTop(profile);
        BuildBar(profile);
        Arrange();
        Controls.Add(_content);
        BuildStrip(profile);
        // Docked below the header, the banner, the status line, the top bar, the group bar and the alarm strip.
        _top.BringToFront();
        _bar.BringToFront();
        _strip.BringToFront();
        _content.BringToFront();
        _banner.Visible = _monitor.IsSimulated;
        Render();
        ResumeLayout(true);
    }

    // The licence bar: hidden while the licence runs; amber with the reminder 30 days before its last day, red once the
    // machine is locked. ENTER CODE opens the licence window (the Machine ID for the supplier, and the code box).
    private void BuildLockBar()
    {
        if (_lock is null)
        {
            return;
        }

        _lockBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _lockBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var enter = new DarkButton("ENTER CODE", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 36, Anchor = AnchorStyles.Right };
        enter.Click += (_, _) => MachineLockDialog.Open(FindForm() ?? (IWin32Window)this, _lock);
        _lockBar.Controls.Add(_lockText, 0, 0);
        _lockBar.Controls.Add(enter, 1, 0);
        _lock.Changed += LockChanged;
        ShowLock();
    }

    private void LockChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated && !IsDisposed)
        {
            BeginInvoke(ShowLock);
        }
    }

    private void ShowLock()
    {
        if (_lock is null || IsDisposed)
        {
            return;
        }

        var status = _lock.Status;
        _lockText.Text = status.Message;
        _lockText.ForeColor = status.Locked ? Theme.BadText : Theme.WarnText;
        _lockBar.BackColor = status.Locked ? Theme.Hex(0x450A0A) : Theme.Hex(0x3A2A08);
        if (_lockBar.Visible != status.Shown)
        {
            _lockBar.Visible = status.Shown;
            PerformLayout();
        }
    }

    // The top bar: the profile's Top bar rows, Left ones on the left, Right ones on the right in large digits. Hidden
    // while editing and for a profile without such rows.
    private void BuildTop(MachineProfile profile)
    {
        foreach (var control in _top.Controls.Cast<Control>().ToList())
        {
            control.Dispose();
        }

        _top.Controls.Clear();
        _top.ColumnStyles.Clear();
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _top.RowStyles.Clear();
        _top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var left = profile.Items.Where(item => item.Bar == MachineBarPlace.Left && !item.IsBit).ToList();
        var right = profile.Items.Where(item => item.Bar == MachineBarPlace.Right && !item.IsBit).ToList();
        _top.Visible = !Editing && (left.Count > 0 || right.Count > 0);
        if (!Editing)
        {
            _top.Controls.Add(TopValues(left, large: false), 0, 0);
            _top.Controls.Add(TopValues(right, large: true), 1, 0);
        }
    }

    private FlowLayoutPanel TopValues(IReadOnlyList<MachineItem> items, bool large)
    {
        var flow = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Theme.Panel, Margin = new Padding(0),
            Anchor = large ? AnchorStyles.Right : AnchorStyles.Left,
        };
        foreach (var item in items)
        {
            flow.Controls.Add(new Label
            {
                AutoSize = true, Text = item.Name.ToUpperInvariant(), Font = Theme.Body(large ? 12f : 11f, FontStyle.Bold), ForeColor = Theme.Ink2,
                Anchor = AnchorStyles.Left, Margin = new Padding(large ? PageKit.Px(this, 24) : 0, 0, PageKit.Px(this, 8), 0), UseMnemonic = false,
            });
            var value = new Label
            {
                AutoSize = true, Text = "—", Font = Theme.Body(large ? 24f : 16f, FontStyle.Bold), ForeColor = Theme.InfoText,
                Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, PageKit.Px(this, 20), 0), UseMnemonic = false,
            };
            flow.Controls.Add(value);
            _renderers.Add(reading =>
            {
                var shown = reading?.Of(item);
                var changed = false;
                var text = shown is null ? "—" : item.Kind == MachineItemKind.Recipe && RecipesKept ? RecipeText(shown, reading!, out changed) : shown.Text;
                if (value.Text != text)
                {
                    value.Text = text;
                }

                // A recipe changed on the machine since it was loaded or copied: orange, as not saved.
                var colour = changed ? Theme.Amber : Theme.InfoText;
                if (value.ForeColor != colour)
                {
                    value.ForeColor = colour;
                }
            });
        }

        return flow;
    }

    // The group bar: each group the profile shows apart from its alarm groups, then All (with fewer than two groups,
    // none), then LOGIN / LOGOUT, or while editing + TAB, + PANEL, SAVE and CANCEL (editing is started from Settings ›
    // Machine link: this page is the one shown to customers). Hidden when there is nothing to show.
    private void BuildBar(MachineProfile profile)
    {
        foreach (var control in _bar.Controls.Cast<Control>().ToList())
        {
            control.Dispose();
        }

        _barButtons.Clear();
        _bar.Controls.Clear();
        var choices = MachinePageLayout.Choices(profile, Editing);
        var tabs = choices.Count >= 2 || (Editing && choices.Count > 0);
        // Not read back from Visible: while the page is hidden (a profile chosen in Settings), it reads false whatever
        // was set, and the bar was left without its buttons.
        var shown = tabs || Editable || _access is not null;
        _bar.Visible = shown;
        if (!shown)
        {
            return;
        }

        foreach (var group in tabs ? choices.Append(MachinePageLayout.All) : Enumerable.Empty<string>())
        {
            var button = BarButton(group.Length == 0 ? "All" : group, ButtonKind.Neutral);
            button.Click += (_, _) => Choose(group);
            if (Editing && group.Length > 0)
            {
                button.ContextMenuStrip = GroupMenu(group);
            }

            var alarms = group.Length == 0 ? [] : MachinePageLayout.GroupsOf(profile, group, Editing)
                .SelectMany(name => profile.Items.Where(item => MachineProfile.GroupOf(item) == name && item.Kind == MachineItemKind.Alarm)).ToList();
            _barButtons.Add((group, button, alarms));
            _bar.Controls.Add(button);
        }

        // SAVE TO RECIPE: every value on the page (the machine's, or the preset and the changes typed) into a recipe.
        var saveRecipe = !Editing && RecipesKept ? BarButton("SAVE TO RECIPE", ButtonKind.Warn) : null;
        if (saveRecipe is not null)
        {
            saveRecipe.Margin = new Padding(tabs ? PageKit.Px(this, 24) : 0, 0, 8, 8);
            saveRecipe.Click += (_, _) => SaveToRecipe();
            _bar.Controls.Add(saveRecipe);
        }

        _levelButton = null;
        if (_access is not null)
        {
            _levelButton = BarButton(LevelText(), ButtonKind.Neutral);
            _levelButton.Margin = new Padding(tabs && saveRecipe is null ? PageKit.Px(this, 24) : 0, 0, 8, 8);
            _levelButton.Click += (_, _) => LevelClicked();
            _bar.Controls.Add(_levelButton);
        }

        if (!Editable || !Editing)
        {
            return;
        }

        var tab = BarButton("+ TAB", ButtonKind.Neutral);
        tab.Margin = new Padding(tabs && _levelButton is null ? PageKit.Px(this, 24) : 0, 0, 8, 8);
        tab.Click += (_, _) => NewTab();
        // A framed panel inside the tab shown, like a box on the HMI screen (the group "Tab / Panel").
        var panel = BarButton("+ PANEL", ButtonKind.Neutral);
        panel.Click += (_, _) => NewPanel(MachineProfile.TabOf(_choice));
        var save = BarButton("SAVE", ButtonKind.Primary);
        save.Click += (_, _) => SaveEdits();
        var cancel = BarButton("CANCEL", ButtonKind.Neutral);
        cancel.Click += (_, _) => CancelEdits();
        _bar.Controls.AddRange([tab, panel, save, cancel]);
    }

    private static DarkButton BarButton(string text, ButtonKind kind) => new(text, kind, 10f)
    {
        AutoSize = true, TouchHeight = 40, Margin = new Padding(0, 0, 8, 8), UseMnemonic = false,
    };

    private string LevelText() => _access is null ? ""
        : _access.Level > MachineLevels.Lowest ? $"{MachineLevels.Name(_access.Level)} · LOGOUT" : "LOGIN";

    // LOGIN asks for a password (the level is the one the password belongs to); LOGOUT goes back to USER1 at once.
    // With no password set yet, the Password screen (levels, CHANGE PASSWORD) opens instead.
    private void LevelClicked()
    {
        if (_access is null)
        {
            return;
        }

        if (_access.Level > MachineLevels.Lowest)
        {
            _access.Lock();
            ShowResult(true, "Logged out: back to USER1.");
            return;
        }

        if (_access.Passwords.Levels().Count == 0)
        {
            MachinePasswordScreen.Show(this, _access, Shown, _console, _audit);
        }
        else if (MachineAccessPrompt.Unlock(this, _access, "Enter your password to log in. The password decides the level.", _console, _audit))
        {
            ShowResult(true, $"Logged in: {MachineLevels.Name(_access.Level)}. Logged out after {MachineAccess.IdleLimit.TotalMinutes:0} minutes "
                + "without an operation, or with LOGOUT.");
        }

        Render();
    }

    // In edit mode: the level a row needs, when it needs a password.
    private static string LevelMark(MachineItem item) => item.Level > MachineLevels.Lowest ? $" · {MachineLevels.Name(item.Level)}" : "";

    // A row needing a level above the unlocked one asks for a password first, like the HMI.
    private bool Allowed(MachineItem item) =>
        _access is null || MachineAccessPrompt.Require(this, _access, item.Level, item.Title, _console, _audit);

    private void AccessChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(Render);
        }
    }

    // The alarm strip: the alarm group's buttons (ALARM RESET, BUZZER RESET) and the active alarms, whatever tab is shown.
    // Hidden while editing (the alarm group is then edited on its tab) and for a profile without alarms or such buttons.
    private void BuildStrip(MachineProfile profile)
    {
        foreach (var control in _strip.Controls.OfType<DarkButton>().ToList())
        {
            control.Dispose();
        }

        _strip.Controls.Clear();
        var alarms = profile.Items.Where(item => item.Kind == MachineItemKind.Alarm).ToList();
        var buttons = MachinePageLayout.AlarmButtons(profile);
        var shown = !Editing && (alarms.Count > 0 || buttons.Count > 0);
        _strip.Visible = shown;
        if (!shown)
        {
            return;
        }

        foreach (var item in buttons)
        {
            var button = ActionButton(item);
            button.TouchHeight = 36;
            button.Margin = new Padding(0, 0, 8, 4);
            _strip.Controls.Add(button);
        }

        if (alarms.Count > 0 && _history is { } history)
        {
            var button = new DarkButton("HISTORY", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 36, Margin = new Padding(0, 0, 8, 4) };
            button.Click += (_, _) => MachineAlarmHistoryDialog.Show(this, history, _monitor.IsSimulated);
            _strip.Controls.Add(button);
        }

        _strip.Controls.Add(_stripText);
        if (alarms.Count == 0)
        {
            _stripText.Text = "";
            return;
        }

        _renderers.Add(reading =>
        {
            var active = reading is null ? [] : alarms.Where(item => reading.Of(item)?.On == true).Select(item => item.Name).ToList();
            Set(_stripText, reading is null ? "Alarms: —"
                : active.Count == 0 ? "● No active alarms"
                : $"● {(active.Count == 1 ? "ALARM" : $"{active.Count} ALARMS")}: {string.Join("  ·  ", active)}",
                reading is null ? Theme.Ink3 : active.Count == 0 ? Theme.GoodText : Theme.BadText);
            var back = active.Count > 0 ? AlarmBack : Theme.Panel;
            if (_strip.BackColor != back)
            {
                _strip.BackColor = back;
            }
        });
    }

    private static readonly Color AlarmBack = Theme.Hex(0x3A1218);

    private void Choose(string group)
    {
        if (group == _choice)
        {
            return;
        }

        _choice = group;
        if (!Editing)
        {
            _choices?.Save(_monitor.Profile.Id, group);
        }

        if (Available(group) != _width)
        {
            Rebuild();
            return;
        }

        SuspendLayout();
        Arrange();
        ResumeLayout(true);
    }

    // The sections of the chosen group (or all of them) into the two columns; the alarm groups always on the right.
    private void Arrange()
    {
        if (_left is null || _right is null || _noValues is null || _noAlarms is null || _noAlarmsNote is null)
        {
            return;
        }

        var (left, right) = MachinePageLayout.Arrange(Shown, _choice, Editing);
        // The right column (the alarms) is the same on every tab: laid out again only when it changes.
        var rightNow = right.Select(group => (Control)_sections[group]).ToList();
        var sameRight = _right.Controls.Cast<Control>().Take(rightNow.Count).SequenceEqual(rightNow) && _right.Controls.Count == rightNow.Count;
        if (!sameRight)
        {
            _right.Clear();
        }

        // Each tab's rows stay in the column, hidden while another tab is shown (taking them out and putting them back
        // laid every section out again: up to a second).
        _left.SuspendLayout();
        var rows = left.Count == 0 ? [_noValues] : TabRows(left);
        foreach (var row in rows.Where(row => row.Parent != _left))
        {
            _left.Add(row);
        }

        foreach (Control control in _left.Controls)
        {
            var visible = rows.Contains(control);
            if (control.Visible != visible)
            {
                control.Visible = visible;
            }
        }

        _left.Finish();
        _left.ResumeLayout(true);
        _left.AutoScrollPosition = Point.Empty;
        if (!sameRight)
        {
            foreach (var section in rightNow)
            {
                _right.Add(section);
            }
        }

        if (!sameRight)
        {
            _right.Finish();
        }
        // Paused while the values change: the shown tables innermost first (the sections, their rows, the columns), and
        // the sections not shown.
        var shown = Tables(_content!).ToList();
        _tables = [.. _sections.Values.Concat([_noValues, _noAlarms]).SelectMany(Tables).Except(shown), .. shown];
        // One group, or nothing to put on the right: the left column takes the whole width.
        (_content as PageSplit)?.ShowRight(right.Count > 0);
        UpdateBar();
    }

    // The chosen group stands out; a group with an active alarm is red, chosen or not.
    private void UpdateBar()
    {
        foreach (var (group, button, alarms) in _barButtons)
        {
            var alarm = _last is { } reading && alarms.Any(item => reading.Of(item)?.On == true);
            var kind = alarm ? ButtonKind.Stop : group == _choice ? ButtonKind.Primary : ButtonKind.Neutral;
            if (button.Kind != kind)
            {
                button.Kind = kind;
            }
        }
    }

    // The rows of two panels, without the panels (they are put elsewhere at the next Arrange).
    // The rows of each tab (its sections, two side by side in a pair), made once and kept in the left column.
    private readonly Dictionary<string, List<Control>> _tabRows = new(StringComparer.Ordinal);

    private List<Control> TabRows(IReadOnlyList<string> left)
    {
        var key = $"{_choice}|{TwoColumns}|{_width}";
        if (_tabRows.TryGetValue(key, out var kept)
            && left.All(group => _sections[group].Parent is { } parent && (parent == _left ? kept.Contains(parent) || kept.Contains(_sections[group]) : kept.Contains(parent))))
        {
            return kept;
        }

        // Made again (its sections went to another tab, All): the old rows go.
        if (kept is not null)
        {
            foreach (var row in kept)
            {
                if (row is TableLayoutPanel pair && _pairs.Contains(pair))
                {
                    foreach (var section in pair.Controls.OfType<Section>().ToList())
                    {
                        Detach(section);
                    }

                    _pairs.Remove(pair);
                    pair.Parent?.Controls.Remove(pair);
                    pair.Dispose();
                }
            }
        }

        var rows = new List<Control>();
        foreach (var row in MachinePageLayout.Rows(left, TwoColumns))
        {
            if (row.Count == 1)
            {
                rows.Add(Detach(_sections[row[0]]));
                continue;
            }

            // Two framed panels beside each other, as high as the taller one.
            var pair = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 10), Padding = new Padding(0),
            };
            pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            pair.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            for (var column = 0; column < 2; column++)
            {
                var section = Detach(_sections[row[column]]);
                section.Dock = DockStyle.Fill;
                section.Margin = new Padding(column == 0 ? 0 : PairGap / 2, 0, column == 0 ? PairGap / 2 : 0, 0);
                pair.Controls.Add(section, column, 0);
            }

            _pairs.Add(pair);
            rows.Add(pair);
        }

        // Rows of other tabs that lost a section to this one are made again when chosen.
        foreach (var other in _tabRows.Where(entry => entry.Key != key).ToList())
        {
            if (other.Value.Any(row => row.Parent != _left && row is Section || row is TableLayoutPanel pair && _pairs.Contains(pair) && pair.Controls.Count < 2))
            {
                _tabRows.Remove(other.Key);
            }
        }

        _tabRows[key] = rows;
        return rows;
    }

    // A section out of the pair or column it is in, ready for another.
    private Section Detach(Section section)
    {
        if (section.Parent is TableLayoutPanel pair && _pairs.Contains(pair))
        {
            pair.Controls.Remove(section);
            section.Dock = DockStyle.None;
            section.Margin = new Padding(0, 0, 0, 10);
        }
        else
        {
            section.Parent?.Controls.Remove(section);
        }

        section.Visible = true;
        return section;
    }

    private void ClearPairs()
    {
        _tabRows.Clear();
        foreach (var pair in _pairs)
        {
            foreach (var section in pair.Controls.OfType<Section>().ToList())
            {
                pair.Controls.Remove(section);
                section.Dock = DockStyle.None;
                section.Margin = new Padding(0, 0, 0, 10);
            }

            pair.Parent?.Controls.Remove(pair);
            pair.Dispose();
        }

        _pairs.Clear();
    }

    // The sections not in a column are not disposed with the page: done here.
    private void DisposeSections()
    {
        _ = ReleaseHoldAsync("The page was rebuilt");
        ClearPairs();
        foreach (var section in _sections.Values.Concat(new[] { _noValues, _noAlarms }.OfType<Section>()))
        {
            section.Dispose();
        }

        _sections.Clear();
        _noValues = _noAlarms = null;
        _noAlarmsNote = null;
    }

    private void AddGroup(Section section, IReadOnlyList<MachineItem> items, int width)
    {
        // The recipe page's head (the HMI's RECIPE, RECIPE LIST, LOAD TO MAIN and COPY PARAMETER) above its values.
        foreach (var head in items.Where(item => item.Kind == MachineItemKind.Recipe && item.RecipeValue))
        {
            section.Add(RecipeHead(head));
        }

        // A value in the top bar (the recipe, the speed) is shown there only (its row is seen while editing the page).
        var values = items.Where(item => item.Kind is MachineItemKind.Value or MachineItemKind.Setting or MachineItemKind.Reset or MachineItemKind.Recipe
                                         && !(item.Kind == MachineItemKind.Recipe && item.RecipeValue)
                                         && (Editing || item.Bar == MachineBarPlace.None || item.IsBit)).ToList();
        if (values.Count > 0)
        {
            // Like the HMI: the name (with its unit) right-aligned before its box, a button after it where it has one; in
            // as many columns as the page's width holds, filled top to bottom.
            // A column is as wide as the longest name, its box and its button.
            using var font = Theme.Body(10f, FontStyle.Bold);
            var name = values.Max(item => TextRenderer.MeasureText(item.Unit.Length > 0 ? $"{item.Name} ({item.Unit})" : item.Name, font).Width);
            var cell = name + PageKit.Px(this, 12 + 150 + 12 + 28)
                + (values.Any(item => item.Kind is MachineItemKind.Reset or MachineItemKind.Recipe) ? PageKit.Px(this, 100) : 0);
            // At most five columns (the HMI's MECHANICAL SETTINGS: 1A..1F to 5A..5F).
            var columns = Math.Clamp(width / Math.Max(1, cell), 1, Math.Min(5, values.Count));
            var rows = (values.Count + columns - 1) / columns;
            var table = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = columns * 3, RowCount = rows,
                BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 6),
            };
            for (var i = 0; i < columns * 3; i++)
            {
                table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            }

            for (var i = 0; i < rows; i++)
            {
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            }

            for (var index = 0; index < values.Count; index++)
            {
                var item = values[index];
                var (row, first) = (index % rows, index / rows * 3);
                table.Controls.Add(new Label
                {
                    AutoSize = true, Text = item.Unit.Length > 0 ? $"{item.Name} ({item.Unit})" : item.Name, Font = Theme.Body(10f, FontStyle.Bold),
                    ForeColor = Theme.Ink2, Anchor = AnchorStyles.Right, Margin = new Padding(first == 0 ? 0 : PageKit.Px(this, 28), 4, 12, 4),
                    UseMnemonic = false,
                }, first, row);
                var entry = item.Kind is MachineItemKind.Setting or MachineItemKind.Recipe;
                var box = new ValueBox(entry) { Margin = new Padding(0, 4, 12, 4) };
                table.Controls.Add(box, first + 1, row);
                var kept = item.Kind == MachineItemKind.Recipe && RecipesKept;
                if (item.RecipeValue)
                {
                    // The value kept in the recipe shown: changed here whatever the connection, sent by LOAD TO MAIN.
                    box.Ready = true;
                    _renderers.Add(_ => box.Value = RecipeValueText(item));
                    box.Click += (_, _) => EditRecipeValue(item, box);
                }
                else if (MachineMemory.Holds(item.Address))
                {
                    // Smart Track's own memory (Setting 3), like the HMI's: changed whatever the connection.
                    box.Ready = true;
                    _renderers.Add(reading => box.Value = reading?.Of(item) is { } value ? Plain(value) : "—");
                    box.Click += (_, _) => Edit(item, box);
                }
                else
                {
                    _renderers.Add(reading =>
                    {
                        box.Value = reading?.Of(item) is { } value ? kept ? RecipeText(value, reading, out _) : Plain(value) : "—";
                        box.Pending = item.Kind == MachineItemKind.Setting && IsPending(item);
                    });
                    if (item.Kind == MachineItemKind.Setting)
                    {
                        // Typed whatever the connection: without the PLC it is written as soon as it is connected.
                        box.Ready = true;
                    }
                    else if (entry)
                    {
                        _boxes.Add(box);
                    }

                    if (entry)
                    {
                        box.Click += async (_, _) =>
                        {
                            if (kept)
                            {
                                ShowRecipePage();
                            }
                            else if (item.Kind == MachineItemKind.Recipe)
                            {
                                await ChangeAsync(item);
                            }
                            else
                            {
                                Edit(item, box);
                            }
                        };
                    }
                }

                if (kept)
                {
                    var button = new DarkButton("RECIPE", ButtonKind.Neutral, 9.5f) { AutoSize = true, TouchHeight = 36, Margin = new Padding(0, 2, 0, 2) };
                    button.Click += (_, _) => ShowRecipePage();
                    table.Controls.Add(button, first + 2, row);
                }
                else if (item.Kind is MachineItemKind.Reset or MachineItemKind.Recipe)
                {
                    var button = Small(item.Kind == MachineItemKind.Recipe ? "LOAD…" : "RESET");
                    button.Click += async (_, _) => await (item.Kind == MachineItemKind.Reset ? ResetAsync(item) : ChangeAsync(item));
                    table.Controls.Add(button, first + 2, row);
                }
            }

            section.Add(table);
        }

        // Then the switches and buttons, under the values as on the HMI screens (FUKA Main: the counters, then NG Function).
        // An alarm tab's buttons (ALARM RESET…) are already in the alarm strip above it.
        var buttons = MachinePageLayout.AlarmPanel(items) ? []
            : items.Where(item => item.Kind is MachineItemKind.Button or MachineItemKind.Switch or MachineItemKind.Hold).Select(ActionButton).ToArray();
        // Rows that do not wrap (a wrapping row is measured narrow by the section and leaves empty space below), each
        // as full as the width allows.
        var line = new List<Control>();
        var used = 0;
        foreach (var button in buttons)
        {
            var buttonWidth = button.GetPreferredSize(Size.Empty).Width + PageKit.Px(this, 8);
            if (line.Count > 0 && used + buttonWidth > width)
            {
                AddButtons(section, line);
                (line, used) = ([], 0);
            }

            line.Add(button);
            used += buttonWidth;
        }

        if (line.Count > 0)
        {
            AddButtons(section, line);
        }

        var alarms = items.Where(item => item.Kind == MachineItemKind.Alarm).ToList();
        if (alarms.Count > 0)
        {
            // An alarm tab lists every alarm, red while on, like the HMI's alarm screen; alarms among other rows only
            // the active ones.
            var every = MachinePageLayout.AlarmPanel(items);
            var summary = new Label { AutoSize = true, Font = Theme.Body(11f, FontStyle.Bold), Margin = new Padding(0, 2, 0, 6), UseMnemonic = false };
            var list = new LampList(Theme.Red, showDevice: every) { Columns = every ? LampColumns(width, 420) : 1 };
            section.Add(summary);
            section.Add(list);
            if (!every)
            {
                section.Add(PageKit.Note($"Only active alarms are listed ({alarms.Count} are watched)."));
            }

            _renderers.Add(reading =>
            {
                var active = reading is null ? [] : alarms.Select(reading.Of).Where(value => value?.On == true).Select(value => Lamp(value!)).ToList();
                Set(summary, reading is null ? "—" : active.Count == 0 ? "No active alarms" : active.Count == 1 ? "1 active alarm" : $"{active.Count} active alarms",
                    reading is null ? Theme.Ink3 : active.Count == 0 ? Theme.GoodText : Theme.BadText);
                list.SetItems(every
                    ? alarms.Select(item => reading?.Of(item) is { } value ? Lamp(value) : new LampItem(item.Address, item.Name, false)).ToList()
                    : active);
            });
        }

        var lamps = items.Where(item => item.Kind == MachineItemKind.Lamp).ToList();
        if (lamps.Count > 0)
        {
            var list = new LampList(Theme.Pass, showDevice: true) { Columns = LampColumns(width, 340) };
            section.Add(list);
            _renderers.Add(reading => list.SetItems(lamps.Select(item => reading?.Of(item) is { } value ? Lamp(value)
                : new LampItem(item.Address, item.Name, false)).ToList()));
        }
    }

    private int LampColumns(int width, int logical) => Math.Clamp(width / Math.Max(1, PageKit.Px(this, logical)), 1, 4);

    private static void AddButtons(Section section, List<Control> row)
    {
        var panel = PageKit.Buttons([.. row]);
        panel.WrapContents = false;
        section.Add(panel);
    }

    // --- edit mode ---------------------------------------------------------------------------------------------------

    // A group while editing: the same places as AddGroup, each showing its address; a click edits the row, a right-click
    // offers moving, copying and deleting it, and + ADD ROW adds one. Nothing here reads or writes the PLC.
    private void AddEditableGroup(Section section, string group, IReadOnlyList<MachineItem> items)
    {
        section.ContextMenuStrip = GroupMenu(group);
        var values = items.Where(item => MachinePageEdit.Place(item.Kind) == 1).ToList();
        if (values.Count > 0)
        {
            var table = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 6),
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foreach (var item in values)
            {
                var row = table.RowCount++;
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                var menu = RowMenu(item);
                var label = new Label
                {
                    AutoSize = true, Text = item.Unit.Length > 0 ? $"{item.Name} ({item.Unit})" : item.Name, Font = Theme.Body(10f, FontStyle.Bold),
                    ForeColor = Theme.Ink2, Anchor = AnchorStyles.Right, Margin = new Padding(0, 4, 12, 4), UseMnemonic = false,
                    Cursor = Cursors.Hand, ContextMenuStrip = menu,
                };
                label.Click += (_, _) => EditRow(item);
                table.Controls.Add(label, 0, row);
                var box = new ValueBox(entry: item.Kind is MachineItemKind.Setting or MachineItemKind.Recipe)
                {
                    Margin = new Padding(0, 4, 12, 4), Ready = true, AlwaysClickable = true, ContextMenuStrip = menu,
                    Value = $"{item.Kind} · {item.Address}{(item.Type == MachineDataType.Int16 ? "" : " · " + item.Type)}{LevelMark(item)}",
                };
                box.Click += (_, _) => EditRow(item);
                table.Controls.Add(box, 1, row);
            }

            section.Add(table);
        }

        var buttons = items.Where(item => item.Kind is MachineItemKind.Button or MachineItemKind.Switch or MachineItemKind.Hold).Select(item =>
        {
            var button = new DarkButton($"{item.Name} · {item.Address}{LevelMark(item)}", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44, UseMnemonic = false };
            button.Click += (_, _) => EditRow(item);
            button.ContextMenuStrip = RowMenu(item);
            return button;
        }).ToArray();
        foreach (var row in buttons.Chunk(3))
        {
            var panel = PageKit.Buttons(row);
            panel.WrapContents = false;
            section.Add(panel);
        }

        foreach (var (kind, colour) in new[] { (MachineItemKind.Alarm, Theme.Red), (MachineItemKind.Lamp, Theme.Pass) })
        {
            var rows = items.Where(item => item.Kind == kind).ToList();
            if (rows.Count == 0)
            {
                continue;
            }

            if (kind == MachineItemKind.Alarm)
            {
                section.Add(PageKit.Note($"Alarms ({rows.Count}): in red while on (grey here: editing). Click one to change it."));
            }

            var list = new LampList(colour, showDevice: true) { Cursor = Cursors.Hand };
            list.SetItems(rows.Select(item => new LampItem(item.Address, item.Name, false)).ToList());
            list.MouseUp += (_, e) =>
            {
                if (list.IndexAt(e.Location) is not { } index || index >= rows.Count)
                {
                    return;
                }

                if (e.Button == MouseButtons.Right)
                {
                    RowMenu(rows[index]).Show(list, e.Location);
                }
                else if (e.Button == MouseButtons.Left)
                {
                    EditRow(rows[index]);
                }
            };
            section.Add(list);
        }

        var add = new DarkButton("+ ADD ROW", ButtonKind.Neutral, 9.5f) { AutoSize = true, TouchHeight = 36, Margin = new Padding(0, 6, 0, 2) };
        add.Click += (_, _) => AddRow(group);
        section.Add(add);
    }

    private ContextMenuStrip Menu()
    {
        var menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new MainForm.DarkMenuColours()), ShowImageMargin = false };
        menu.ForeColor = Theme.Ink;
        menu.Font = Theme.Body(10f);
        _menus.Add(menu);
        return menu;
    }

    private static ToolStripMenuItem Entry(string text, Action action, bool enabled = true)
    {
        var entry = new ToolStripMenuItem(text) { Enabled = enabled, ForeColor = enabled ? Theme.Ink : Theme.Disabled };
        entry.Click += (_, _) => action();
        return entry;
    }

    private ContextMenuStrip RowMenu(MachineItem item)
    {
        var menu = Menu();
        var draft = _draft ?? [];
        var group = MachineProfile.GroupOf(item);
        var moveTo = new ToolStripMenuItem("Move to tab") { ForeColor = Theme.Ink };
        foreach (var other in MachinePageEdit.Groups(draft).Where(other => other != group))
        {
            moveTo.DropDownItems.Add(Entry(other, () => Change(rows => MachinePageEdit.MoveTo(rows, item, other))));
        }

        moveTo.DropDownItems.Add(Entry("New tab…", () =>
        {
            if (AskTabName("Move to a new tab", "") is { } name)
            {
                Change(rows => MachinePageEdit.MoveTo(rows, item, name));
                _choice = name;
                Arrange();
            }
        }));
        if (moveTo.DropDown is ToolStripDropDownMenu dropDown)
        {
            dropDown.Renderer = menu.Renderer;
            dropDown.ShowImageMargin = false;
        }

        menu.Items.AddRange(
        [
            Entry("Change…", () => EditRow(item)),
            Entry("Duplicate", () => Change(rows => MachinePageEdit.Duplicate(rows, item,
                item with { Name = MachinePageEdit.Unique(item.Name, rows.Select(row => row.Name)) }))),
            new ToolStripSeparator(),
            Entry("Move up", () => Change(rows => MachinePageEdit.Move(rows, item, -1)), MachinePageEdit.CanMove(draft, item, -1)),
            Entry("Move down", () => Change(rows => MachinePageEdit.Move(rows, item, +1)), MachinePageEdit.CanMove(draft, item, +1)),
            moveTo,
            new ToolStripSeparator(),
            Entry("Delete", () => Change(rows => MachinePageEdit.Remove(rows, item))),
        ]);
        return menu;
    }

    private ContextMenuStrip GroupMenu(string group)
    {
        var menu = Menu();
        var groups = MachinePageEdit.Groups(_draft ?? []);
        var index = groups.ToList().IndexOf(group);
        menu.Items.AddRange(
        [
            Entry($"Add a row to {group}…", () => AddRow(group)),
            Entry($"Add a panel to {MachineProfile.TabOf(group)}…", () => NewPanel(MachineProfile.TabOf(group))),
            Entry("Rename tab…", () => RenameTab(group)),
            Entry("Move tab left", () => Change(rows => MachinePageEdit.MoveGroup(rows, group, -1)), index > 0),
            Entry("Move tab right", () => Change(rows => MachinePageEdit.MoveGroup(rows, group, +1)), index >= 0 && index < groups.Count - 1),
            new ToolStripSeparator(),
            Entry("Delete tab…", () => DeleteTab(group)),
        ]);
        return menu;
    }

    /// <summary>Settings › Machine link's "Edit the MACHINE page": the page becomes its profile's editor (SYSADMIN).</summary>
    public void StartEditing()
    {
        if (Editing)
        {
            return;
        }

        // Changing the page is a Machine setting: SYSADMIN, like the HMI's system screens.
        if (_access is not null && !MachineAccessPrompt.RequireSettings(this, _access, "Changing the page", _console, _audit))
        {
            return;
        }

        _draft = [.. _monitor.Profile.Items];
        _draftOf = _monitor.Profile.Id;
        _result = "";
        Rebuild();
    }

    // The rows changed: the page is built again from them, at the same scroll position.
    private void Change(Func<IReadOnlyList<MachineItem>, List<MachineItem>> change)
    {
        if (_draft is null)
        {
            return;
        }

        _draft = change(_draft);
        _result = "";
        Rebuild();
    }

    private void Rebuild()
    {
        var left = _left?.AutoScrollPosition ?? Point.Empty;
        Build();
        if (_left is { } column && left != Point.Empty)
        {
            BeginInvoke(() =>
            {
                if (!column.IsDisposed)
                {
                    column.AutoScrollPosition = new Point(-left.X, -left.Y);
                }
            });
        }
    }

    private void EditRow(MachineItem item)
    {
        if (_draft is null || MachineItemDialog.Ask(this, $"Change {item.Name}", item, MachinePageEdit.Groups(_draft)) is not { } changed)
        {
            return;
        }

        Change(rows => MachinePageEdit.Replace(rows, item, changed));
    }

    private void AddRow(string group)
    {
        if (_draft is null)
        {
            return;
        }

        var blank = new MachineItem { Group = group, Name = "New row", Kind = MachineItemKind.Setting, Address = "" };
        var groups = MachinePageEdit.Groups(_draft).Append(group).Distinct(StringComparer.Ordinal).ToList();
        if (MachineItemDialog.Ask(this, $"Add a row to {group}", blank, groups) is { } added)
        {
            Change(rows => MachinePageEdit.Add(rows, added));
            _choice = MachinePageLayout.Normalize(Shown, MachineProfile.GroupOf(added), editing: true);
            Arrange();
        }
    }

    private void NewTab()
    {
        if (AskTabName("New tab", "Setting 2") is { } name)
        {
            AddRow(name);
        }
    }

    // A panel: the group "Tab / Name", started with its first row (a panel exists while it has rows).
    private void NewPanel(string tab)
    {
        if (tab.Length == 0)
        {
            ShowResult(false, "Choose a tab first (not All): the panel is added to the tab shown.");
            return;
        }

        var typed = NumberDialog.Ask(this, $"New panel in {tab}", $"Name of the panel: a framed box inside the tab {tab}, like a box on the "
            + "HMI screen (Vertical Axis, Weight check…). It is added with its first row.", "", "OK");
        if (typed is null)
        {
            return;
        }

        var name = typed.Trim();
        if (name.Length == 0 || name.Contains(MachineProfile.PanelSeparator.Trim(), StringComparison.Ordinal))
        {
            ShowResult(false, "The panel needs a name without \"/\".");
            return;
        }

        var group = tab + MachineProfile.PanelSeparator + name;
        if (MachinePageEdit.GroupNameProblem(_draft ?? [], group) is { } problem)
        {
            ShowResult(false, problem.Replace("tab", "panel", StringComparison.Ordinal));
            return;
        }

        AddRow(group);
    }

    private string? AskTabName(string title, string current, string? renaming = null)
    {
        var draft = _draft ?? [];
        var typed = NumberDialog.Ask(this, title, "Name of the tab, like the HMI screen (Main, Setting, Setting 2…). "
            + "A tab exists while it has rows. For a framed box inside a tab, use + PANEL.", current, "OK");
        if (typed is null)
        {
            return null;
        }

        if (MachinePageEdit.GroupNameProblem(draft, typed, renaming) is { } problem)
        {
            ShowResult(false, problem);
            return null;
        }

        return typed.Trim();
    }

    private void RenameTab(string group)
    {
        if (AskTabName($"Rename {group}", group, renaming: group) is not { } name || name == group)
        {
            return;
        }

        var chosen = _choice == group;
        Change(rows => MachinePageEdit.RenameGroup(rows, group, name));
        if (chosen)
        {
            _choice = name;
            Arrange();
        }
    }

    private void DeleteTab(string group)
    {
        var count = _draft?.Count(item => MachineProfile.GroupOf(item) == group) ?? 0;
        if (MessageBox.Show(this, $"Delete the tab {group} and its {count} row(s)? Nothing is saved until you press SAVE.", "Delete tab",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
        {
            Change(rows => MachinePageEdit.RemoveGroup(rows, group));
        }
    }

    private void CancelEdits()
    {
        if (_draft is null)
        {
            return;
        }

        if (!_draft.SequenceEqual(_monitor.Profile.Items) && MessageBox.Show(this, "Drop the changes made to this page?", "Cancel editing",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _draft = null;
        _result = "";
        Rebuild();
    }

    // SAVE: the profile in use with the edited rows; a built-in one is saved as a copy under a name of the user's, and
    // Settings › Machine link uses the copy from then on. Audited as a change of the machine profiles.
    private void SaveEdits()
    {
        if (_access is not null && !MachineAccessPrompt.RequireSettings(this, _access, "Saving the page", _console, _audit))
        {
            return;
        }

        if (_draft is not { } draft || _profiles is not { } store || _settings is not { } settings)
        {
            return;
        }

        var current = _monitor.Profile;
        var profile = current with { Items = draft };
        if (profile.Problems() is { Count: > 0 } problems)
        {
            ShowResult(false, "Not saved: " + string.Join(" ", problems.Take(3)));
            return;
        }

        var copy = current.BuiltIn;
        if (copy)
        {
            var taken = store.List().Select(other => other.Name).ToList();
            var suggested = MachinePageEdit.Unique(current.Name.Replace(" (built in)", "", StringComparison.Ordinal) + " (edited)", taken);
            if (NumberDialog.Ask(this, "Save as your own profile", "The built-in profile itself cannot be changed: the page is saved as a "
                    + "profile of your own, which the MACHINE page uses from now on (Settings › Machine link). Its name:", suggested, "Save") is not { } name)
            {
                return;
            }

            profile = new MachineProfile { Id = MachineProfileStore.NewId(), Name = name.Trim(), Items = draft };
        }

        if (store.Save(profile) is { } problem)
        {
            ShowResult(false, "Not saved: " + problem.ReplaceLineEndings(" "));
            return;
        }

        // The recipes go with the page to the profile of your own.
        if (copy)
        {
            _recipeStore?.CopyTo(current, profile);
        }

        var options = _monitor.Options;
        if (copy)
        {
            var next = new MachineOptions
            {
                Source = options.Source, LogicalStationNumber = options.LogicalStationNumber, RefreshMilliseconds = options.RefreshMilliseconds,
                ControlEnabled = options.ControlEnabled, ProfileId = profile.Id, RecipeFollowsProduct = options.RecipeFollowsProduct,
                RecipeDetail = options.RecipeDetail,
            };
            if (settings.Save(next) is { } settingsProblem)
            {
                ShowResult(false, $"The profile \"{profile.Name}\" was saved, but it could not be chosen in Machine link: {settingsProblem}");
                return;
            }

            options = next;
        }

        // The page opens again on the tab being edited.
        _choices?.Save(profile.Id, MachineProfile.TabOf(_choice));

        if (_console?.Factory is { } factory)
        {
            _audit?.ReportSettingsChanged(factory.Id, "machine", copy ? ["Profiles", "ProfileId"] : ["Profiles"]);
        }

        _draft = null;
        _saved = copy
            ? $"Saved as \"{profile.Name}\" ({draft.Count} rows); the MACHINE page uses it now. The built-in profile is unchanged."
            : $"Saved \"{profile.Name}\" ({draft.Count} rows).";
        _monitor.Use(options, profile);
    }

    // The value without its unit: the unit is in the name, as on the HMI ("Product offset (mm)  10.0").
    private static string Plain(MachineItemValue value) =>
        value.Item.Unit.Length > 0 && value.Text.EndsWith(" " + value.Item.Unit, StringComparison.Ordinal)
            ? value.Text[..^(value.Item.Unit.Length + 1)]
            : value.Text;

    private static LampItem Lamp(MachineItemValue value) =>
        new(value.Item.Address, value.Item.TextMap.Count > 0 ? $"{value.Item.Name}: {value.Text}" : value.Item.Name, value.On == true);

    private DarkButton ActionButton(MachineItem item)
    {
        var button = new DarkButton(item.Name, ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44 };
        _actions.Add(button);
        if (item.Kind == MachineItemKind.Hold)
        {
            HoldButton(item, button);
            return button;
        }

        if (item.Kind == MachineItemKind.Button)
        {
            button.Click += async (_, _) =>
            {
                if (Allowed(item))
                {
                    await SendAsync(MachineCommand.Press(item), item.Confirm ? $"Press {item.Title}?" : null);
                }
            };
            if (item.Status.Length > 0)
            {
                // As on the HMI: HOME turns into HOMING... (green) while the PLC does it.
                _renderers.Add(reading =>
                {
                    var on = reading?.Of(item)?.On == true;
                    var text = on ? item.TextMap.GetValueOrDefault(1, item.Name) : item.TextMap.GetValueOrDefault(0, item.Name);
                    if (button.Text != text)
                    {
                        button.Text = text;
                    }

                    var kind = on ? ButtonKind.Start : ButtonKind.Neutral;
                    if (button.Kind != kind)
                    {
                        button.Kind = kind;
                    }
                });
            }

            return button;
        }

        button.Click += async (_, _) =>
        {
            if (_last?.Of(item)?.On is { } on && Allowed(item))
            {
                var command = MachineCommand.Switch(item, !on);
                await SendAsync(command, item.Confirm ? $"{command.Text}?" : null);
            }
        };
        _renderers.Add(reading =>
        {
            var value = reading?.Of(item);
            var text = value is null ? item.Name : $"{item.Name}: {value.Text}";
            if (button.Text != text)
            {
                button.Text = text;
            }

            var kind = value?.On == true ? ButtonKind.Start : ButtonKind.Neutral;
            if (button.Kind != kind)
            {
                button.Kind = kind;
            }
        });
        return button;
    }

    // A jog: on while the mouse button or the finger stays down on it; let go, moved off it, the window left or the
    // page hidden, it is released (and after MachineMonitor.MaxHold at the latest).
    private void HoldButton(MachineItem item, DarkButton button)
    {
        button.MouseDown += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                await HoldAsync(item, button);
            }
        };
        button.MouseUp += (_, _) => _ = ReleaseHoldAsync(null);
        button.MouseMove += (_, e) =>
        {
            if (_holdButton == button && !button.ClientRectangle.Contains(e.Location))
            {
                _ = ReleaseHoldAsync("The pointer left the button");
            }
        };
        button.MouseCaptureChanged += (_, _) =>
        {
            if (_holdButton == button && !button.Capture)
            {
                _ = ReleaseHoldAsync(null);
            }
        };
        // A finger held on a touch screen would otherwise wait for Windows' press-and-hold (right-click) gesture.
        button.HandleCreated += (_, _) => SetProp(button.Handle, "MicrosoftTabletPenServiceProperty", 0x00010001);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool SetProp(IntPtr window, string name, nint value);

    private async Task HoldAsync(MachineItem item, DarkButton button)
    {
        if (_hold is not null || _holdButton is not null || _sending || _closing is not { } closing || !_monitor.Options.ControlEnabled)
        {
            return;
        }

        // A question or a password box takes the press: the operator presses again once it is answered.
        if (!Allowed(item))
        {
            return;
        }

        if (DateTimeOffset.UtcNow >= _jogArmedUntil)
        {
            if (MessageBox.Show(this, $"{item.Title} moves the machine while the button is held, and stops when it is let go (after "
                    + $"{MachineMonitor.MaxHold.TotalSeconds:0} s at most: press again to go on).\n\nMake sure nobody is at the machine. "
                    + $"Jogging stays ready on this page for {JogArmed.TotalMinutes:0} minutes.", "Jog", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            _jogArmedUntil = DateTimeOffset.UtcNow + JogArmed;
            ShowResult(true, "Jogging is ready: press and hold a jog button.");
            return;
        }

        _jogArmedUntil = DateTimeOffset.UtcNow + JogArmed;
        _holdButton = button;
        _holdWanted = true;
        button.Kind = ButtonKind.Start;
        var (hold, result) = await _monitor.HoldAsync(item, closing.Token);
        Audit(result.Command, "hold", result.Ok);
        if (hold is null)
        {
            _holdButton = null;
            button.Kind = ButtonKind.Neutral;
            ShowResult(false, result.Message);
            return;
        }

        _hold = hold;
        if (!_holdWanted || IsDisposed || !Visible)
        {
            await ReleaseHoldAsync(null);
            return;
        }

        _holdForm = FindForm();
        if (_holdForm is not null)
        {
            _holdForm.Deactivate += HoldFormLeft;
        }

        _holdLimit.Stop();
        _holdLimit.Start();
        ShowResult(true, $"{item.Title} — moving while held. Let go to stop.");
    }

    private void HoldFormLeft(object? sender, EventArgs e) => _ = ReleaseHoldAsync("The window was left");

    // Releases the jog in progress (none: nothing), saying why when it was not the operator letting go.
    private async Task ReleaseHoldAsync(string? why)
    {
        _holdWanted = false;
        if (_hold is not { } hold)
        {
            return;
        }

        _hold = null;
        _holdLimit.Stop();
        if (_holdForm is not null)
        {
            _holdForm.Deactivate -= HoldFormLeft;
            _holdForm = null;
        }

        if (_holdButton is { IsDisposed: false } button)
        {
            button.Kind = ButtonKind.Neutral;
        }

        _holdButton = null;
        var result = await hold.ReleaseAsync();
        Audit(result.Command, "release", result.Ok);
        if (!IsDisposed)
        {
            ShowResult(result.Ok, why is null || !result.Ok ? result.Message : $"{why}: {result.Message}");
            if (!result.Ok)
            {
                MessageBox.Show(this, result.Message, "Jog not released", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    private void Audit(MachineCommand command, string operation, bool ok)
    {
        if (_console?.Factory is { } factory)
        {
            _audit?.ReportMachineWrite(factory.Id, command.Address, operation, null, ok, _monitor.IsSimulated);
        }
    }

    private DarkButton Small(string text)
    {
        var button = new DarkButton(text, ButtonKind.Neutral, 9.5f) { AutoSize = true, TouchHeight = 36, Margin = new Padding(0, 2, 0, 2) };
        _actions.Add(button);
        return button;
    }

    // --- operations -----------------------------------------------------------------------------------------------

    // Recipes kept by Smart Track (the profile has a Recipe row and settings In recipe), not by the machine's HMI.
    private bool RecipesKept => _recipeStore is not null && MachineRecipes.Kept(_monitor.Profile);

    // "3 · FUKA", "3 · FUKA · MODIFIED" when the machine's values are no longer the recipe's, "3 · not in the list".
    private string RecipeText(MachineItemValue value, MachineReading reading, out bool changed)
    {
        changed = false;
        if (value.Number is not { } number || Math.Abs(number - Math.Round(number)) > 1e-9)
        {
            return value.Text;
        }

        var shown = ((long)Math.Round(number)).ToString(CultureInfo.InvariantCulture);
        if (_recipeList.FirstOrDefault(recipe => recipe.Number == number) is not { } entry)
        {
            return number == 0 ? $"{shown} · none loaded" : $"{shown} · not in the list";
        }

        changed = MachineRecipes.Changed(_monitor.Profile, entry, reading).Count > 0;
        return changed ? $"{entry.Title} · MODIFIED" : entry.Title;
    }

    // --- the recipe page (the HMI's RECIPE screens) ---------------------------------------------------------------

    // The recipe shown on the Recipe tab: the one chosen, else the machine's (D250), else the first.
    private MachineRecipeEntry? Selected
    {
        get
        {
            if (_rcp is { } chosen && _recipeList.FirstOrDefault(recipe => recipe.Number == chosen) is { } entry)
            {
                return entry;
            }

            var loaded = MachineRecipes.NumberRow(_monitor.Profile) is { } row && _last?.Of(row)?.Number is { } number ? (int)Math.Round(number) : 0;
            var shown = _recipeList.FirstOrDefault(recipe => recipe.Number == loaded) ?? _recipeList.FirstOrDefault();
            _rcp = shown?.Number;
            return shown;
        }
    }

    private void ShowRecipePage()
    {
        if (_monitor.Profile.Items.FirstOrDefault(item => item.Kind == MachineItemKind.Recipe && item.RecipeValue) is { } head)
        {
            Choose(MachineProfile.TabOf(head.Group));
        }
    }

    private string RecipeValueText(MachineItem item) =>
        Selected is { } recipe && recipe.Values.TryGetValue(MachineRecipes.Key(item), out var value) ? Plain(new MachineItemValue(item, value, null)) : "—";

    private bool Require(MachineItem item, string what) =>
        _access is null || MachineAccessPrompt.Require(this, _access, item.Level, what, _console, _audit);

    private void AuditRecipe(params string[] fields)
    {
        if (_console?.Factory is { } factory)
        {
            _audit?.ReportSettingsChanged(factory.Id, "machine", fields);
        }
    }

    // Keeps the recipes; the page then shows them. False (and why, on the status line) when they could not be kept.
    private bool KeepRecipes(IReadOnlyList<MachineRecipeEntry> recipes, int? show, string done, params string[] audit)
    {
        if (_recipeStore is null)
        {
            return false;
        }

        if (_recipeStore.Save(_monitor.Profile, recipes) is { } problem)
        {
            ShowResult(false, problem);
            return false;
        }

        _recipeList = _recipeStore.List(_monitor.Profile);
        _rcp = show;
        AuditRecipe(audit);
        ShowResult(true, done);
        return true;
    }

    // A value of the recipe shown, typed in its box: kept in the recipe at once (the machine keeps its own until LOAD TO MAIN).
    private void EditRecipeValue(MachineItem item, ValueBox box)
    {
        if (Selected is not { } recipe)
        {
            ShowResult(false, "There is no recipe yet: NEW on the Recipe tab makes one.");
            return;
        }

        if (!Require(item, $"Changing recipe {recipe.Title}"))
        {
            return;
        }

        var now = recipe.Values.TryGetValue(MachineRecipes.Key(item), out var kept)
            ? kept.ToString("F" + Math.Clamp(item.Decimals, 0, 6).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : "";
        box.Edit(now, typed =>
        {
            if (Number(typed) is not { } value)
            {
                return Task.CompletedTask;
            }

            if (MachineCommand.Set(item, value).Problem is { } problem)
            {
                ShowResult(false, problem);
                return Task.CompletedTask;
            }

            // The recipe as it is now (another box may have changed it meanwhile).
            if (_recipeList.FirstOrDefault(entry => entry.Number == recipe.Number) is not { } current)
            {
                return Task.CompletedTask;
            }

            var values = new Dictionary<string, double>(current.Values, StringComparer.Ordinal) { [MachineRecipes.Key(item)] = value };
            KeepRecipes([.. _recipeList.Select(entry => entry.Number == current.Number ? entry with { Values = values } : entry)], current.Number,
                $"Recipe {current.Title}: {item.Name} = {Plain(new MachineItemValue(item, value, null))}. LOAD TO MAIN sends it to the machine.",
                "RecipeSaved", current.Number.ToString(CultureInfo.InvariantCulture));
            return Task.CompletedTask;
        });
    }

    private double? Number(string typed)
    {
        if (double.TryParse(typed.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
        {
            return value;
        }

        ShowResult(false, $"\"{typed.Trim()}\" is not a number. Use a point for decimals (12.5).");
        return null;
    }

    // The head of the recipe page: RECIPE (the recipe shown), the recipe list, and the HMI's buttons.
    private Control RecipeHead(MachineItem head)
    {
        var layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 2, BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, PageKit.Px(this, 10)),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, PageKit.Px(this, 8)) };
        title.Controls.Add(new Label
        {
            AutoSize = true, Text = "RECIPE", Font = Theme.Body(12f, FontStyle.Bold), ForeColor = Theme.Ink2, Anchor = AnchorStyles.Left,
            Margin = new Padding(0, PageKit.Px(this, 6), PageKit.Px(this, 12), 0), UseMnemonic = false,
        });
        var shown = new Label { AutoSize = true, Font = Theme.Body(18f, FontStyle.Bold), ForeColor = Theme.Hex(0xFDE68A), UseMnemonic = false };
        title.Controls.Add(shown);
        layout.Controls.Add(title, 0, 0);
        layout.SetColumnSpan(title, 2);

        var list = new ListBox
        {
            BackColor = Theme.Well, ForeColor = Theme.Ink, BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body(12f, FontStyle.Bold),
            IntegralHeight = false, Width = PageKit.Px(this, 380), Height = PageKit.Px(this, 230), Margin = new Padding(0, 0, PageKit.Px(this, 16), 0),
        };
        layout.Controls.Add(list, 0, 1);
        var load = new DarkButton("LOAD TO MAIN", ButtonKind.Primary, 10f) { AutoSize = true, TouchHeight = 44, Margin = new Padding(0, 0, 0, 8) };
        var copy = new DarkButton("COPY PARAMETER", ButtonKind.Warn, 10f) { AutoSize = true, TouchHeight = 44, Margin = new Padding(0, 0, 0, 16) };
        var add = new DarkButton("NEW", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 40, Margin = new Padding(0, 0, 0, 8) };
        var rename = new DarkButton("RENAME", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 40, Margin = new Padding(0, 0, 0, 8) };
        var delete = new DarkButton("DELETE", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 40, Margin = new Padding(0, 0, 0, 8) };
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent, Margin = Padding.Empty,
        };
        buttons.Controls.AddRange([load, copy, add, rename, delete]);
        // All as wide as the widest (COPY PARAMETER): a flow from top to bottom stretches anchored buttons to it.
        foreach (var button in buttons.Controls.Cast<Control>())
        {
            button.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            button.Padding = new Padding(PageKit.Px(this, 18), 0, PageKit.Px(this, 18), 0);
        }

        layout.Controls.Add(buttons, 1, 1);

        var filling = false;
        list.SelectedIndexChanged += (_, _) =>
        {
            if (filling || list.SelectedIndex < 0 || list.SelectedIndex >= _recipeList.Count)
            {
                return;
            }

            var chosen = _recipeList[list.SelectedIndex];
            if (chosen.Number == _rcp)
            {
                return;
            }

            // Asked first, so a click by mistake does not go on changing another recipe.
            var from = _recipeList.FirstOrDefault(recipe => recipe.Number == _rcp);
            if (from is not null && MessageBox.Show(this, $"Switch from recipe {from.Title} to recipe {chosen.Title}?\n\nThe boxes below then show "
                    + $"and change recipe {chosen.Title}.", "Switch recipe", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                filling = true;
                try
                {
                    list.SelectedIndex = _recipeList.ToList().FindIndex(recipe => recipe.Number == from.Number);
                }
                finally
                {
                    filling = false;
                }

                return;
            }

            _rcp = chosen.Number;
            _result = "";
            Render();
        };
        _renderers.Add(reading =>
        {
            var recipe = Selected;
            var text = recipe?.Title ?? "none: NEW makes one";
            if (shown.Text != text)
            {
                shown.Text = text;
            }

            // The list, the machine's recipe marked.
            // Only a reading of the machine says which recipe it has (not the preset shown without it).
            var loaded = MachineRecipes.NumberRow(_monitor.Profile) is { } row && _last?.Of(row)?.Number is { } number ? (int)Math.Round(number) : 0;
            var titles = _recipeList.Select(entry => entry.Number == loaded ? $"{entry.Title}   ◀ on the machine" : entry.Title).ToList();
            filling = true;
            try
            {
                if (!list.Items.Cast<string>().SequenceEqual(titles))
                {
                    list.Items.Clear();
                    list.Items.AddRange([.. titles]);
                }

                var index = recipe is null ? -1 : _recipeList.ToList().FindIndex(entry => entry.Number == recipe.Number);
                if (list.SelectedIndex != index)
                {
                    list.SelectedIndex = index;
                }
            }
            finally
            {
                filling = false;
            }

            load.Enabled = copy.Enabled = rename.Enabled = delete.Enabled = recipe is not null && !_sending;
        });

        load.Click += async (_, _) => await LoadRecipeAsync(head);
        copy.Click += (_, _) => CopyParameter(head);
        add.Click += (_, _) => NewRecipe(head);
        rename.Click += (_, _) => RenameRecipe(head);
        delete.Click += (_, _) => DeleteRecipe(head);
        return layout;
    }

    // LOAD TO MAIN: the recipe's settings (and Setting 3) to the machine, its number to D250, then MOVE ALL, as the HMI.
    private async Task LoadRecipeAsync(MachineItem head)
    {
        if (Selected is not { } recipe || !CanOperate())
        {
            return;
        }

        if (!Require(head, $"Loading recipe {recipe.Title}"))
        {
            return;
        }

        var (command, problem) = MachineRecipes.Load(_monitor.Profile, recipe);
        if (command is null)
        {
            ShowResult(false, problem ?? "The recipe cannot be loaded.");
            return;
        }

        var trigger = MachineRecipes.NumberRow(_monitor.Profile)?.Trigger ?? "";
        var pressed = trigger.Length == 0 ? null
            : _monitor.Profile.Items.FirstOrDefault(item => item.Kind == MachineItemKind.Button
                                                            && string.Equals(item.Address, trigger, StringComparison.OrdinalIgnoreCase))?.Name ?? trigger;
        await SendAsync(command, $"Load recipe {recipe.Title} to the machine?\n\nThe machine's settings and Setting 3 are replaced by the recipe's."
            + (pressed is null ? "" : $" Then {pressed} is pressed: the axes move to the recipe's positions."));
    }

    // COPY PARAMETER: the machine's settings (and Setting 3) into the recipe shown, as the HMI.
    private void CopyParameter(MachineItem head)
    {
        if (Selected is not { } recipe)
        {
            return;
        }

        // The values shown on the page: the machine's, or (not connected) the preset with the changes typed.
        var values = new Dictionary<string, double>(recipe.Values, StringComparer.Ordinal);
        foreach (var (key, value) in ShownValues(out _))
        {
            values[key] = value;
        }

        if (!Require(head, $"Changing recipe {recipe.Title}")
            || MessageBox.Show(this, $"Overwrite recipe {recipe.Title} with the values shown on the page?\n\nThe values kept in the "
                    + "recipe now are replaced. This cannot be undone.", "Copy parameter", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        KeepRecipes([.. _recipeList.Select(entry => entry.Number == recipe.Number ? entry with { Values = new Dictionary<string, double>(values, StringComparer.Ordinal) } : entry)],
            recipe.Number, $"The values on the page were copied into recipe {recipe.Title}.", "RecipeCopied", recipe.Number.ToString(CultureInfo.InvariantCulture));
    }

    private void NewRecipe(MachineItem head)
    {
        var free = Enumerable.Range(MachineRecipes.MinNumber, MachineRecipes.MaxNumber).FirstOrDefault(number => _recipeList.All(recipe => recipe.Number != number));
        if (free == 0)
        {
            ShowResult(false, $"All {MachineRecipes.MaxNumber} recipe numbers are used.");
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
            ShowResult(false, $"\"{typed}\" is not a recipe number ({MachineRecipes.MinNumber} to {MachineRecipes.MaxNumber}).");
            return;
        }

        if (_recipeList.FirstOrDefault(recipe => recipe.Number == number) is { } taken)
        {
            ShowResult(false, $"Recipe {number} already exists ({taken.Title}). Choose another number.");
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
            ShowResult(false, problem);
            return;
        }

        if (!Require(head, "Making a recipe"))
        {
            return;
        }

        // It starts from the template: the profile's default values (change them here, or COPY PARAMETER at the machine).
        // A profile of one's own has no template values: the recipe shown is copied then.
        var values = new Dictionary<string, double>(BuiltInProfiles.Recipes(_monitor.Profile).FirstOrDefault()?.Values
            ?? Selected?.Values ?? new Dictionary<string, double>(), StringComparer.Ordinal);
        KeepRecipes([.. _recipeList, new MachineRecipeEntry(number, name.Trim(), values)], number,
            $"Recipe {number} · {name.Trim()} made from the template {_monitor.Profile.Name}. Change its values here, or COPY PARAMETER at the machine.",
            "RecipeAdded", number.ToString(CultureInfo.InvariantCulture));
    }

    private void RenameRecipe(MachineItem head)
    {
        if (Selected is not { } recipe)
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
            ShowResult(false, problem);
            return;
        }

        if (!Require(head, $"Renaming recipe {recipe.Title}"))
        {
            return;
        }

        KeepRecipes([.. _recipeList.Select(entry => entry.Number == recipe.Number ? entry with { Name = name.Trim() } : entry)], recipe.Number,
            $"Recipe {recipe.Number} renamed to {name.Trim()}.", "RecipeRenamed", recipe.Number.ToString(CultureInfo.InvariantCulture));
    }

    private void DeleteRecipe(MachineItem head)
    {
        if (Selected is not { } recipe)
        {
            return;
        }

        if (!Require(head, $"Deleting recipe {recipe.Title}")
            || MessageBox.Show(this, $"Delete recipe {recipe.Title}?\n\nIts values are lost. This cannot be undone.", "Delete recipe",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        KeepRecipes([.. _recipeList.Where(entry => entry.Number != recipe.Number)], null, $"Recipe {recipe.Title} deleted.", "RecipeDeleted",
            recipe.Number.ToString(CultureInfo.InvariantCulture));
    }

    // Why the machine cannot be changed now (operating off, not connected, sending), or null.
    private string? Why() =>
        _sending ? "Another operation is still being sent. Try again in a moment."
        : !_monitor.Options.ControlEnabled ? "Operating the machine is off: turn on \"Allow operating the machine\" in Settings › Machine link."
        : _last is null ? "Not connected to the machine: LOAD TO MAIN needs the PLC." + (_error.Length > 0 ? " (" + _error + ")" : "")
        : null;

    // Whether the machine can be changed now; when not, the status line says why (no window to close).
    private bool CanOperate()
    {
        if (Why() is { } why)
        {
            ShowResult(false, why);
            return false;
        }

        return true;
    }

    // A yellow box typed in place, as on the HMI. Connected (and operating allowed): written to the machine when Enter
    // is pressed. Not connected: kept, shown with an orange frame, and written as soon as the PLC is connected.
    private void Edit(MachineItem item, ValueBox box)
    {
        if (!Allowed(item))
        {
            return;
        }

        var now = Displayed()?.Of(item)?.Number;
        box.Edit(now?.ToString("F" + Math.Clamp(item.Decimals, 0, 6).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) ?? "", async typed =>
        {
            if (Number(typed) is not { } value)
            {
                return;
            }

            var (command, problem) = MachineCommand.Set(item, value);
            if (command is null)
            {
                ShowResult(false, problem ?? "That value cannot be written.");
                return;
            }

            if (MachineMemory.Holds(item.Address) || (_last is not null && _monitor.Options.ControlEnabled && !_sending))
            {
                await SendAsync(command, null);
                return;
            }

            if (command.Writes.Any(write => MachineLock.Protected(write.Device)))
            {
                ShowResult(false, MachineLock.ProtectedProblem);
                return;
            }

            _monitor.Memory.AddPending(_monitor.Profile.Id, command.Writes);
            var when = _last is null ? "as soon as the PLC is connected" : "as soon as operating is allowed (Settings › Machine link)";
            ShowResult(true, $"{item.Title} = {Plain(new MachineItemValue(item, value, null))}: written to the machine {when}.");
        });
    }

    // What the page shows. Connected: the machine. Not connected: the preset (the recipe the machine had, else the one
    // chosen on the Recipe tab), Setting 3, and the numbers last read that no recipe keeps. Either way the changes typed
    // and not yet written to the machine are shown instead of its values.
    private MachineReading? Displayed()
    {
        var profile = _monitor.Profile;
        _pendingNow = _monitor.Memory.Pending(profile.Id);
        var basis = _last;
        _knownAt = null;
        _preset = null;
        if (basis is null)
        {
            (basis, _knownAt) = _monitor.ReadKnown();
            var number = MachineRecipes.NumberRow(profile) is { } row && basis.Of(row)?.Number is { } read ? (int?)(int)Math.Round(read) : null;
            _preset = _recipeList.FirstOrDefault(recipe => recipe.Number == number) ?? Selected;
        }

        var values = new List<MachineItemValue>(profile.Items.Count);
        foreach (var item in profile.Items)
        {
            var value = basis.Of(item);
            if (item.Kind == MachineItemKind.Setting && !item.RecipeValue && !MachineMemory.Holds(item.Address))
            {
                if (PendingNumber(item) is { } typed)
                {
                    value = new MachineItemValue(item, typed, null);
                }
                else if (_preset is not null && item.InRecipe && _preset.Values.TryGetValue(MachineRecipes.Key(item), out var kept))
                {
                    value = new MachineItemValue(item, kept, null);
                }
            }
            else if (value is null && _preset is not null && ReferenceEquals(item, MachineRecipes.NumberRow(profile)))
            {
                // The top bar: the preset's recipe.
                value = new MachineItemValue(item, _preset.Number, null);
            }

            if (value is not null)
            {
                values.Add(value);
            }
        }

        return values.Count == 0 ? null : new MachineReading(profile, values);
    }

    private IReadOnlyDictionary<string, short> _pendingNow = new Dictionary<string, short>();
    private MachineRecipeEntry? _preset;
    private DateTimeOffset? _knownAt;

    // The value typed for a row and not yet written, or null.
    private double? PendingNumber(MachineItem item)
    {
        if (_pendingNow.Count == 0)
        {
            return null;
        }

        var one = _monitor.Profile with { Items = [item] };
        var words = one.Words();
        return words.Count > 0 && words.All(_pendingNow.ContainsKey) ? MachineReading.Decode(one, _pendingNow).Values[0].Number : null;
    }

    private bool IsPending(MachineItem item) => PendingNumber(item) is not null;

    private string OfflineNote()
    {
        var shown = _preset is { } preset ? $"The yellow boxes show the preset, recipe {preset.Title}"
            : _knownAt is { } at ? $"The numbers shown are those last read, {at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}"
            : "No values yet";
        var waiting = _monitor.Profile.Items.Where(item => item.Kind == MachineItemKind.Setting && IsPending(item))
            .Select(MachineRecipes.Key).Distinct(StringComparer.Ordinal).Count();
        return waiting > 0
            ? $"{shown}; {(waiting == 1 ? "1 change (orange frame) is" : $"{waiting} changes (orange frame) are")} written to the machine as soon as the PLC is connected."
            : $"{shown}. Change any yellow box: it is written to the machine as soon as the PLC is connected.";
    }

    // The changes typed while not connected, written once the machine is read (as if typed now on the HMI).
    private DateTimeOffset _flushWait;

    private async Task FlushPendingAsync()
    {
        if (_sending || _last is null || !_monitor.Options.ControlEnabled || DateTimeOffset.UtcNow < _flushWait)
        {
            return;
        }

        var profile = _monitor.Profile;
        var pending = _monitor.Memory.Pending(profile.Id);
        if (pending.Count == 0)
        {
            return;
        }

        var writes = pending.Select(pair => (Device: pair.Key, Value: pair.Value)).ToList();
        var names = profile.Items.Where(item => item.Kind == MachineItemKind.Setting && !item.RecipeValue
                                                && (profile with { Items = [item] }).Words() is { Count: > 0 } words && words.All(pending.ContainsKey))
            .DistinctBy(MachineRecipes.Key).Select(item => item.Name).ToList();
        var command = new MachineCommand($"Changes made while not connected: {string.Join(", ", names)}", writes[0].Device, "set", null, null, writes,
            words => writes.All(write => words.TryGetValue(write.Device, out var read) && read == write.Value), writes.Select(write => write.Device).ToList());
        if (await SendAsync(command, null))
        {
            _monitor.Memory.ClearPending(profile.Id, writes);
            ShowResult(true, $"Written to the machine: {string.Join(", ", names)} (changed while not connected).");
        }
        else
        {
            _flushWait = DateTimeOffset.UtcNow.AddSeconds(30);
        }
    }

    // Every value on the page now, as a recipe keeps it; the count of the recipe's fields with no value shown.
    private Dictionary<string, double> ShownValues(out int missing)
    {
        var reading = Displayed();
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        missing = 0;
        foreach (var field in MachineRecipes.Fields(_monitor.Profile))
        {
            if (reading?.Of(field)?.Number is { } number)
            {
                values[MachineRecipes.Key(field)] = number;
            }
            else
            {
                missing++;
            }
        }

        return values;
    }

    // SAVE TO RECIPE: the whole setting shown on the page into a recipe, a new one or one to overwrite.
    private void SaveToRecipe()
    {
        if (_recipeStore is null || MachineRecipes.NumberRow(_monitor.Profile) is not { } head)
        {
            return;
        }

        var values = ShownValues(out var missing);
        if (values.Count == 0)
        {
            ShowResult(false, "There are no values on the page yet to keep in a recipe.");
            return;
        }

        var free = Enumerable.Range(MachineRecipes.MinNumber, MachineRecipes.MaxNumber).FirstOrDefault(number => _recipeList.All(recipe => recipe.Number != number));
        var typed = NumberDialog.Ask(this, "Save to recipe",
            $"Keep the {values.Count} values shown on the page in recipe number ({MachineRecipes.MinNumber} to {MachineRecipes.MaxNumber}). "
            + $"A number in use overwrites that recipe; a new number makes a new recipe."
            + (missing > 0 ? $"\n\n{missing} values have no number on the page yet: an existing recipe keeps its own for them." : ""),
            (Selected?.Number ?? free).ToString(CultureInfo.InvariantCulture), "Next");
        if (typed is null)
        {
            return;
        }

        if (!int.TryParse(typed.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || MachineRecipes.NumberProblem(number) is not null)
        {
            ShowResult(false, $"\"{typed}\" is not a recipe number ({MachineRecipes.MinNumber} to {MachineRecipes.MaxNumber}).");
            return;
        }

        if (_recipeList.FirstOrDefault(recipe => recipe.Number == number) is { } existing)
        {
            if (!Require(head, $"Changing recipe {existing.Title}")
                || MessageBox.Show(this, $"Overwrite recipe {existing.Title} with the {values.Count} values shown on the page?", "Save to recipe",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            var merged = new Dictionary<string, double>(existing.Values, StringComparer.Ordinal);
            foreach (var (key, value) in values)
            {
                merged[key] = value;
            }

            KeepRecipes([.. _recipeList.Select(entry => entry.Number == number ? entry with { Values = merged } : entry)], number,
                $"Recipe {existing.Title} keeps the {values.Count} values shown on the page.", "RecipeSaved", number.ToString(CultureInfo.InvariantCulture));
            return;
        }

        var name = NumberDialog.Ask(this, "Save to recipe", $"Name of the new recipe {number} (the product or the customer, at most {MachineRecipes.MaxNameLength} characters).",
            "", "Create");
        if (name is null)
        {
            return;
        }

        if (MachineRecipes.NameProblem(name) is { } problem)
        {
            ShowResult(false, problem);
            return;
        }

        if (!Require(head, "Making a recipe"))
        {
            return;
        }

        KeepRecipes([.. _recipeList, new MachineRecipeEntry(number, name.Trim(), values)], number,
            $"Recipe {number} · {name.Trim()} made with the {values.Count} values shown on the page.", "RecipeAdded", number.ToString(CultureInfo.InvariantCulture));
    }

    // A recipe number for the machine's own recipes (a profile with the HMI): asked, confirmed, then loaded.
    private async Task ChangeAsync(MachineItem item)
    {
        if (item.Kind == MachineItemKind.Recipe && RecipesKept)
        {
            ShowRecipePage();
            return;
        }

        if (!CanOperate() || !Allowed(item))
        {
            return;
        }

        var current = _last?.Of(item);
        var range = item.Minimum is null && item.Maximum is null ? ""
            : $" Allowed: {item.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "…"} to {item.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "…"}.";
        var recipe = item.Kind == MachineItemKind.Recipe;
        var typed = NumberDialog.Ask(this, recipe ? $"Load a recipe ({item.Title})" : $"Change {item.Title}",
            recipe
                ? $"Recipe number to load. The machine loads it from its HMI recipe table and may move its axes to the recipe positions.{range}"
                : $"New value for {item.Title}{(item.Unit.Length > 0 ? $" ({item.Unit})" : "")}. Now: {current?.Text ?? "—"}.{range}",
            current?.Number?.ToString("0.######", CultureInfo.InvariantCulture) ?? "", recipe ? "Load the recipe" : "Write to the PLC");
        if (typed is null)
        {
            return;
        }

        if (!double.TryParse(typed.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var shown) || !double.IsFinite(shown))
        {
            ShowResult(false, $"\"{typed}\" is not a number. Use a point for decimals (12.5).");
            return;
        }

        var (command, problem) = MachineCommand.Set(item, shown);
        if (command is null)
        {
            ShowResult(false, problem ?? "That value cannot be written.");
            return;
        }

        await SendAsync(command, null);
    }

    private async Task ResetAsync(MachineItem item)
    {
        if (!Allowed(item))
        {
            return;
        }

        var (command, problem) = MachineCommand.Set(item, 0);
        if (command is null)
        {
            ShowResult(false, problem ?? "The value cannot be reset.");
            return;
        }

        await SendAsync(command, item.Confirm
            ? $"Reset {item.Title} to 0?{(_last?.Of(item) is { } now ? $" It shows {now.Text} now." : "")} This cannot be undone."
            : null);
    }

    // True when the machine took it.
    private async Task<bool> SendAsync(MachineCommand command, string? question)
    {
        var local = command.PressDevice is null && command.Trigger is null && command.Writes.Count > 0
                    && command.Writes.All(write => MachineMemory.Holds(write.Device));
        if (_sending || (!_monitor.Options.ControlEnabled && !local) || _closing is not { } closing)
        {
            return false;
        }

        if (question is not null && MessageBox.Show(this, question, command.Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return false;
        }

        var ok = false;
        _sending = true;
        _result = "";
        Render();
        Set(_status, $"{command.Text} — sending…", Theme.Ink2);
        try
        {
            var result = await _monitor.SendAsync(command, closing.Token);
            if (_console?.Factory is { } factory)
            {
                _audit?.ReportMachineWrite(factory.Id, command.Address, command.Operation, command.Value, result.Ok, _monitor.IsSimulated);
            }

            _result = result.Message;
            _resultOk = ok = result.Ok;
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _sending = false;
            if (!IsDisposed)
            {
                Render();
                _ = RefreshAsync();
            }
        }

        return ok;
    }

    private void ShowResult(bool ok, string text)
    {
        _result = text;
        _resultOk = ok;
        Render();
    }

    // --- reading -------------------------------------------------------------------------------------------------

    // Reads only while the page is shown.
    private void Follow()
    {
        if (IsDisposed)
        {
            return;
        }

        _timer.Enabled = Visible && IsHandleCreated;
        if (_timer.Enabled)
        {
            _ = RefreshAsync();
        }
    }

    private async Task RefreshAsync()
    {
        if (_reading || _closing is not { } closing || !Visible)
        {
            return;
        }

        _reading = true;
        try
        {
            var profile = _monitor.Profile;
            var reading = await _monitor.ReadAsync(closing.Token);
            // A reading of a profile that was replaced meanwhile is not shown.
            if (IsDisposed || !ReferenceEquals(reading.Profile, _monitor.Profile) || !ReferenceEquals(profile, _monitor.Profile))
            {
                return;
            }

            _last = reading;
            _error = "";
            Render();
            _ = FlushPendingAsync();
            Set(_subtitle, $"{profile.Name} · {(_monitor.Options.ControlEnabled ? "operating allowed" : "view only")} · "
                + $"{_monitor.Source} · updated {SiteTime.Text(DateTimeOffset.UtcNow, "HH:mm:ss")}");
        }
        catch (MachineReadException exception)
        {
            if (!IsDisposed)
            {
                _last = null;
                _error = exception.Message;
                Render();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _reading = false;
        }
    }

    // Values, lamps and buttons follow the last reading; buttons work only when operating is allowed, the last read
    // succeeded and nothing is being sent.
    private void Render()
    {
        if (IsDisposed)
        {
            return;
        }

        // Each value whose text changes would lay out its section and the whole column again: on a 4K screen hundreds
        // of milliseconds per reading. Paused, each table lays out once, innermost first.
        foreach (var table in _tables)
        {
            table.SuspendLayout();
        }

        try
        {
            // Not connected: the preset (the recipe) with the changes typed, and Setting 3; connected: the machine.
            var reading = Displayed();
            foreach (var render in _renderers)
            {
                render(reading);
            }
        }
        finally
        {
            foreach (var table in _tables)
            {
                table.ResumeLayout(true);
            }
        }

        UpdateBar();
        if (_levelButton is { } level)
        {
            var text = LevelText();
            if (level.Text != text)
            {
                level.Text = text;
            }

            var kind = _access?.Level > MachineLevels.Lowest ? ButtonKind.Start : ButtonKind.Primary;
            if (level.Kind != kind)
            {
                level.Kind = kind;
            }
        }

        var allowed = _monitor.Options.ControlEnabled;
        var ready = allowed && _last is not null && !_sending;
        foreach (var button in _actions)
        {
            if (button.Enabled != ready)
            {
                button.Enabled = ready;
            }
        }

        foreach (var box in _boxes)
        {
            box.Ready = ready;
        }

        if (_last is null)
        {
            Set(_subtitle, $"{_monitor.Profile.Name} · {(allowed ? "operating allowed" : "view only")} · {_monitor.Source}");
        }

        if (_sending)
        {
            return;
        }

        if (Editing)
        {
            Set(_status, _result.Length > 0 ? _result
                : "EDITING THE PAGE — click a button, box or lamp to change it; right-click it to move, copy or delete it; right-click a tab "
                  + "to rename, move or delete it. + ADD ROW, + TAB and + PANEL (a framed box in the tab shown) add. Nothing is sent to the PLC. SAVE keeps the changes, CANCEL drops them.",
                _result.Length > 0 && !_resultOk ? Theme.BadText : Theme.InfoText);
        }
        else if (_error.Length > 0 && _result.Length > 0)
        {
            Set(_status, _result + "  ·  NOT CONNECTED: " + _error, _resultOk ? Theme.WarnText : Theme.BadText);
        }
        else if (_error.Length > 0)
        {
            Set(_status, "NOT CONNECTED — " + _error + " " + OfflineNote(), Theme.BadText);
        }
        else if (_result.Length > 0)
        {
            Set(_status, _result, _resultOk ? Theme.GoodText : Theme.BadText);
        }
        else
        {
            Set(_status, !allowed
                ? "View only. To use the buttons, allow operating the machine in Settings › Machine link."
                : _last is null ? "Waiting for the PLC: the buttons work once the machine is read."
                : _monitor.IsSimulated ? "Simulated data: the buttons change only the invented values. Each operation is recorded in the Audit log."
                : "The buttons and the boxes with a light frame write to the machine's PLC, like the HMI. Each operation is recorded in the Audit log.",
                allowed && !_monitor.IsSimulated && _last is not null ? Theme.WarnText : Theme.Ink2);
        }
    }

    // The containers under a control, the deepest first.
    private static IEnumerable<Control> Tables(Control root)
    {
        foreach (Control child in root.Controls)
        {
            foreach (var inner in Tables(child))
            {
                yield return inner;
            }
        }

        if (root is TableLayoutPanel or FlowLayoutPanel)
        {
            yield return root;
        }
    }

    private static void Set(Label label, string text, Color? colour = null)
    {
        if (label.Text != text)
        {
            label.Text = text;
        }

        if (colour is { } wanted && label.ForeColor != wanted)
        {
            label.ForeColor = wanted;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _monitor.SourceChanged -= SourceChanged;
            if (_lock is not null)
            {
                _lock.Changed -= LockChanged;
            }

            if (_access is not null)
            {
                _access.Changed -= AccessChanged;
            }

            _ = ReleaseHoldAsync(null);
            _holdLimit.Dispose();
            _timer.Dispose();
            DisposeSections();
            _closing?.Cancel();
            _closing?.Dispose();
            _closing = null;
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// A value in a box, like an HMI numeric display (cyan) or entry (yellow, light frame: clicked to change it while
/// operating is possible). Its width only grows, so a changing value does not move the page every second.
/// </summary>
internal sealed class ValueBox : Control
{
    private readonly bool _entry;
    private string _value = "—";
    private bool _ready;
    private bool _hover;
    private bool _always;

    public ValueBox(bool entry)
    {
        _entry = entry;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        SetStyle(ControlStyles.Selectable, entry);
        TabStop = entry;
        Font = Theme.Body(11f, FontStyle.Bold);
        BackColor = Theme.Well;
        AccessibleRole = entry ? AccessibleRole.PushButton : AccessibleRole.StaticText;
        // Sized now: a box whose value never changes from "—" (no reading yet) would otherwise stay 0 wide and unseen.
        Size = Wanted();
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Value
    {
        get => _value;
        set
        {
            if (_value == value)
            {
                return;
            }

            _value = value;
            AccessibleName = value;
            Fit();
            Invalidate();
        }
    }

    /// <summary>Clicked whatever it shows (the page's edit mode: a click changes the row).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AlwaysClickable
    {
        get => _always;
        set
        {
            _always = value;
            Cursor = value || _entry ? Cursors.Hand : Cursors.Default;
        }
    }

    /// <summary>Operating is possible: an entry box can be clicked.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Ready
    {
        get => _ready;
        set
        {
            if (_ready == value)
            {
                return;
            }

            _ready = value;
            Cursor = _always || _entry ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    // Measured once per text (a layout asks many times: nested auto-sized tables).
    private (string Text, Font Font, int Dpi, Size Size) _wanted;

    private Size Wanted()
    {
        var dpi = DeviceDpi;
        if (_wanted.Font == Font && _wanted.Text == _value && _wanted.Dpi == dpi)
        {
            return _wanted.Size;
        }

        var text = TextRenderer.MeasureText(_value, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        var size = new Size(Math.Max(PageKit.Px(this, 150), text.Width + PageKit.Px(this, 24)), PageKit.Px(this, 36));
        _wanted = (_value, Font, dpi, size);
        return size;
    }

    public override Size GetPreferredSize(Size proposedSize) => Wanted();

    private void Fit()
    {
        var wanted = Wanted();
        if (wanted.Width > Width || wanted.Height != Height)
        {
            Size = new Size(Math.Max(wanted.Width, Width), wanted.Height);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Fit();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Size = Wanted();
    }

    protected override void OnClick(EventArgs e)
    {
        // An entry is clicked even when it cannot be changed now: the page then says why (not connected, operating off).
        if (_always || _entry)
        {
            base.OnClick(e);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Enter or Keys.Space)
        {
            OnClick(EventArgs.Empty);
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        // As the HMI, whatever the connection: an entry keeps its thick frame and yellow digits, a value its blue ones.
        var live = _entry && _ready;
        var border = _always && _hover ? Theme.Cyan : !_entry ? Theme.Line : live && (_hover || Focused) ? Theme.Cyan : _pending ? Theme.Hex(0xF97316) : Theme.Ink2;
        var width = Math.Max(1, PageKit.Px(this, _entry ? 2 : 1));
        using (var pen = new Pen(border, width))
        {
            var half = width / 2;
            e.Graphics.DrawRectangle(pen, half, half, Width - width, Height - width);
        }

        // As the HMI: yellow digits can be changed, blue ones are only shown.
        var ink = _entry ? EntryInk : Theme.InfoText;
        TextRenderer.DrawText(e.Graphics, _value, Font, ClientRectangle, ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    // The HMI's yellow digits of an entry, a little softer on this background.
    private static readonly Color EntryInk = Theme.Hex(0xFDE68A);

    private TextBox? _editor;
    private bool _pending;

    public bool Editing => _editor is not null;

    /// <summary>Typed while not connected, not yet written to the machine: an orange frame.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Pending
    {
        get => _pending;
        set
        {
            if (_pending != value)
            {
                _pending = value;
                Invalidate();
            }
        }
    }

    /// <summary>
    /// Typing in the box itself, like the HMI's keypad over its entry: Enter keeps the number (<paramref name="commit"/>),
    /// Escape or clicking elsewhere drops it.
    /// </summary>
    public void Edit(string text, Func<string, Task> commit)
    {
        if (_editor is not null || IsDisposed)
        {
            return;
        }

        var editor = new TextBox
        {
            BorderStyle = BorderStyle.None, BackColor = Theme.Hex(0xFDE68A), ForeColor = Color.Black, Font = Font, TextAlign = HorizontalAlignment.Center,
            Text = text, MaxLength = 24,
        };
        var inset = PageKit.Px(this, 4);
        editor.Bounds = new Rectangle(inset, Math.Max(0, (Height - editor.PreferredHeight) / 2), Math.Max(1, Width - 2 * inset), editor.PreferredHeight);
        _editor = editor;
        Controls.Add(editor);
        editor.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                var typed = editor.Text;
                StopEditing();
                await commit(typed);
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                StopEditing();
            }
        };
        editor.LostFocus += (_, _) => StopEditing();
        editor.Focus();
        editor.SelectAll();
    }

    private void StopEditing()
    {
        if (_editor is not { } editor)
        {
            return;
        }

        _editor = null;
        BeginInvoke(() =>
        {
            Controls.Remove(editor);
            editor.Dispose();
            Invalidate();
        });
    }
}

/// <summary>One lamp: the address, its name, on or off.</summary>
internal sealed record LampItem(string Device, string Name, bool On);

/// <summary>A small modal question with one text box; returns the typed text, or null when cancelled.</summary>
internal static class NumberDialog
{
    public static string? Ask(IWin32Window owner, string title, string question, string current, string okText = "Write to the PLC")
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Panel, ForeColor = Theme.Ink, Padding = new Padding(16), ShowInTaskbar = false,
        };
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, BackColor = Theme.Panel };
        var text = new Label { Text = question, AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 10), UseMnemonic = false };
        var box = new TextBox { Width = 320, BackColor = Theme.Well, ForeColor = Theme.Ink, Text = current };
        var ok = new DarkButton(okText, ButtonKind.Primary) { AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(text);
        layout.Controls.Add(box);
        layout.Controls.Add(PageKit.Buttons(ok, cancel));
        form.Controls.Add(layout);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }
}

/// <summary>Rows of lamps (a dot, the device, the name), painted in one pass: cheap to refresh every second.</summary>
internal sealed class LampList : Control
{
    private readonly Color _on;
    private readonly bool _showDevice;
    private IReadOnlyList<LampItem> _items = [];

    public LampList(Color on, bool showDevice)
    {
        _on = on;
        _showDevice = showDevice;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Panel;
        Font = Theme.Body(10f);
        Margin = new Padding(0, 0, 0, 4);
    }

    private int RowHeight => PageKit.Px(this, 26);

    private int _columns = 1;

    /// <summary>The lamps in this many columns, filled top to bottom (on a wide page).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Columns
    {
        get => _columns;
        set
        {
            _columns = Math.Max(1, value);
            Fit();
        }
    }

    private int Rows => (_items.Count + _columns - 1) / _columns;

    private void Fit()
    {
        Height = Rows * RowHeight;
        Invalidate();
    }

    /// <summary>The row under a point, or null.</summary>
    public int? IndexAt(Point point)
    {
        if (point.Y < 0 || point.X < 0 || Rows == 0)
        {
            return null;
        }

        var index = point.X / Math.Max(1, Width / _columns) * Rows + point.Y / RowHeight;
        return point.Y / RowHeight < Rows && index < _items.Count ? index : null;
    }

    public void SetItems(IReadOnlyList<LampItem> items)
    {
        if (items.SequenceEqual(_items))
        {
            return;
        }

        var resized = items.Count != _items.Count;
        _items = items;
        if (resized)
        {
            Height = Rows * RowHeight;
            Visible = items.Count > 0;
        }
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = Rows * RowHeight;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var row = RowHeight;
        var dot = PageKit.Px(this, 12);
        var deviceWidth = _showDevice ? PageKit.Px(this, 64) : 0;
        using var mono = Theme.Mono(9.5f);
        var rows = Math.Max(1, Rows);
        var columnWidth = Width / _columns;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var top = i % rows * row;
            var left = i / rows * columnWidth;
            using (var brush = new SolidBrush(item.On ? _on : Theme.Line))
            {
                graphics.FillEllipse(brush, left + PageKit.Px(this, 2), top + (row - dot) / 2, dot, dot);
            }

            var x = left + PageKit.Px(this, 2) + dot + PageKit.Px(this, 10);
            if (_showDevice)
            {
                TextRenderer.DrawText(graphics, item.Device, mono, new Rectangle(x, top, deviceWidth, row), item.On ? Theme.Ink : Theme.Ink3,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
                x += deviceWidth;
            }

            TextRenderer.DrawText(graphics, item.Name, Font, new Rectangle(x, top, Math.Max(0, left + columnWidth - x - PageKit.Px(this, 8)), row),
                item.On ? (_showDevice ? Theme.Ink : Theme.BadText) : Theme.Ink3,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }
}
