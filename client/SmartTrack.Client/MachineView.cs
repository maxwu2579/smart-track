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
/// SETTING, SETTING 2…), and the alarm group, with its reset buttons, is always beside the chosen one. Each group is a
/// section: switches and buttons on top, then values in boxes like the HMI's (a setting's box is clicked to change
/// it, a reset has RESET), then alarms (only the active ones) and lamps. Operating is possible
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
    // The group bar: All and every group but the alarm groups, which are always shown on the right.
    private readonly FlowLayoutPanel _bar = new()
    {
        // Sized in OnLayout: sizing itself, rebuilt while the page was hidden (another profile chosen in Settings), it
        // shrank to its padding and its buttons were gone.
        Dock = DockStyle.Top, AutoSize = false, WrapContents = true, BackColor = Theme.Bg, Padding = new Padding(16, 8, 12, 0),
    };
    private readonly List<(string Group, DarkButton Button, IReadOnlyList<MachineItem> Alarms)> _barButtons = [];
    private PageColumn? _left;
    private PageColumn? _right;
    private Section? _noValues;
    private Section? _noAlarms;
    private Label? _noAlarmsNote;
    private string _choice = MachinePageLayout.All;
    private CancellationTokenSource? _closing = new();
    private MachineReading? _last;
    private string _error = "";
    private string _result = "";
    private bool _resultOk;
    private bool _reading;
    private bool _sending;

    public MachineView(MachineMonitor monitor, IOptions<MachineOptions> options, ProductionConsole? console = null, AuditReporter? audit = null,
        MachinePageChoiceStore? choices = null)
    {
        _monitor = monitor;
        _choices = choices;
        _console = console;
        _audit = audit;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _timer = new System.Windows.Forms.Timer { Interval = Math.Clamp(options.Value.RefreshMilliseconds, 250, 10_000) };
        _timer.Tick += async (_, _) => await RefreshAsync();

        Controls.Add(_bar);
        Controls.Add(_status);
        Controls.Add(_banner);
        Controls.Add(new PageHeader("Machine", _subtitle));
        Build();
        monitor.SourceChanged += SourceChanged;
        VisibleChanged += (_, _) => Follow();
        HandleCreated += (_, _) => Follow();
    }

    // The banner, the status line and the group bar span the page; their height follows their content at the current
    // DPI and width (the bar wraps its buttons onto more rows when they do not fit).
    protected override void OnLayout(LayoutEventArgs e)
    {
        foreach (var control in new Control[] { _banner, _status, _bar })
        {
            var height = control.GetPreferredSize(new Size(Math.Max(1, Width), 0)).Height;
            if (control.Height != height)
            {
                control.Height = height;
            }
        }

        base.OnLayout(e);
    }

    // Settings › Machine link changed the source or the profile: the page is built again for it.
    private void SourceChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(() =>
            {
                _last = null;
                _error = "";
                _result = "";
                Build();
                _ = RefreshAsync();
            });
        }
    }

    // --- building the page from the profile ---------------------------------------------------------------------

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

        var profile = _monitor.Profile;
        foreach (var (name, items) in profile.Groups())
        {
            var section = new Section(name);
            AddGroup(section, items);
            _sections[name] = section;
        }

        _noValues = new Section("Values");
        _noValues.Add(PageKit.Note("This profile has no values, switches or buttons. Add them in Settings › Machine profiles."));
        _noAlarms = new Section("Alarms");
        _noAlarmsNote = _noAlarms.Add(PageKit.Note("This profile lists no alarms."));
        _left = new PageColumn();
        _right = new PageColumn();
        _content = new PageSplit(_left, _right, 520);
        // Every table, shown or not, innermost first; the columns and the split last.
        _tables = [.. _sections.Values.Concat([_noValues, _noAlarms]).SelectMany(Tables), .. Tables(_content)];
        BuildBar(profile);
        _choice = MachinePageLayout.Normalize(profile, _choices?.Load(profile.Id));
        Arrange();
        Controls.Add(_content);
        // Docked below the header, the banner, the status line and the group bar.
        _bar.BringToFront();
        _content.BringToFront();
        _banner.Visible = _monitor.IsSimulated;
        Render();
        ResumeLayout(true);
    }

    // The group bar: each group the profile shows apart from its alarm groups, then All. Hidden with fewer than two.
    private void BuildBar(MachineProfile profile)
    {
        foreach (var (_, button, _) in _barButtons)
        {
            button.Dispose();
        }

        _barButtons.Clear();
        _bar.Controls.Clear();
        var choices = MachinePageLayout.Choices(profile);
        // Not read back from Visible: while the page is hidden (a profile chosen in Settings), it reads false whatever
        // was set, and the bar was left without its buttons.
        var shown = choices.Count >= 2;
        _bar.Visible = shown;
        if (!shown)
        {
            return;
        }

        var groups = profile.Groups().ToDictionary(group => group.Group, group => group.Items, StringComparer.Ordinal);
        foreach (var group in choices.Append(MachinePageLayout.All))
        {
            var button = new DarkButton(group.Length == 0 ? "All" : group, ButtonKind.Neutral, 10f)
            {
                AutoSize = true, TouchHeight = 40, Margin = new Padding(0, 0, 8, 8), UseMnemonic = false,
            };
            button.Click += (_, _) => Choose(group);
            var alarms = group.Length == 0 ? [] : groups[group].Where(item => item.Kind == MachineItemKind.Alarm).ToList();
            _barButtons.Add((group, button, alarms));
            _bar.Controls.Add(button);
        }
    }

    private void Choose(string group)
    {
        if (group == _choice)
        {
            return;
        }

        _choice = group;
        _choices?.Save(_monitor.Profile.Id, group);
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

        var (left, right) = MachinePageLayout.Arrange(_monitor.Profile, _choice);
        _left.Clear();
        _right.Clear();
        foreach (var group in left)
        {
            _left.Add(_sections[group]);
        }

        if (left.Count == 0)
        {
            _left.Add(_noValues);
        }

        foreach (var group in right)
        {
            _right.Add(_sections[group]);
        }

        if (right.Count == 0)
        {
            _noAlarmsNote.Text = _choice == MachinePageLayout.All ? "This profile lists no alarms or lamps." : "This profile lists no alarms.";
            _right.Add(_noAlarms);
        }

        _left.Finish();
        _right.Finish();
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

    // The sections not in a column are not disposed with the page: done here.
    private void DisposeSections()
    {
        foreach (var section in _sections.Values.Concat(new[] { _noValues, _noAlarms }.OfType<Section>()))
        {
            section.Dispose();
        }

        _sections.Clear();
        _noValues = _noAlarms = null;
        _noAlarmsNote = null;
    }

    private void AddGroup(Section section, IReadOnlyList<MachineItem> items)
    {
        var buttons = items.Where(item => item.Kind is MachineItemKind.Button or MachineItemKind.Switch).Select(ActionButton).ToArray();
        // Rows of three that do not wrap: a wrapping row is measured narrow by the section and leaves empty space below.
        foreach (var row in buttons.Chunk(3))
        {
            var panel = PageKit.Buttons(row);
            panel.WrapContents = false;
            section.Add(panel);
        }

        var values = items.Where(item => item.Kind is MachineItemKind.Value or MachineItemKind.Setting or MachineItemKind.Reset or MachineItemKind.Recipe).ToList();
        if (values.Count > 0)
        {
            // Like the HMI: the name (with its unit) right-aligned before its box, a button after it where it has one.
            var table = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 6),
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foreach (var item in values)
            {
                var row = table.RowCount++;
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(new Label
                {
                    AutoSize = true, Text = item.Unit.Length > 0 ? $"{item.Name} ({item.Unit})" : item.Name, Font = Theme.Body(10f, FontStyle.Bold),
                    ForeColor = Theme.Ink2, Anchor = AnchorStyles.Right, Margin = new Padding(0, 4, 12, 4), UseMnemonic = false,
                }, 0, row);
                var entry = item.Kind is MachineItemKind.Setting or MachineItemKind.Recipe;
                var box = new ValueBox(entry) { Margin = new Padding(0, 4, 12, 4) };
                table.Controls.Add(box, 1, row);
                _renderers.Add(reading => box.Value = reading?.Of(item) is { } value ? Plain(value) : "—");
                if (entry)
                {
                    _boxes.Add(box);
                    box.Click += async (_, _) => await ChangeAsync(item);
                }

                if (item.Kind is MachineItemKind.Reset or MachineItemKind.Recipe)
                {
                    var button = Small(item.Kind == MachineItemKind.Recipe ? "LOAD…" : "RESET");
                    button.Click += async (_, _) => await (item.Kind == MachineItemKind.Reset ? ResetAsync(item) : ChangeAsync(item));
                    table.Controls.Add(button, 2, row);
                }
            }

            section.Add(table);
        }

        var alarms = items.Where(item => item.Kind == MachineItemKind.Alarm).ToList();
        if (alarms.Count > 0)
        {
            var summary = new Label { AutoSize = true, Font = Theme.Body(11f, FontStyle.Bold), Margin = new Padding(0, 2, 0, 6), UseMnemonic = false };
            var list = new LampList(Theme.Red, showDevice: false);
            section.Add(summary);
            section.Add(list);
            section.Add(PageKit.Note($"Only active alarms are listed ({alarms.Count} are watched)."));
            _renderers.Add(reading =>
            {
                var active = reading is null ? [] : alarms.Select(reading.Of).Where(value => value?.On == true).Select(value => Lamp(value!)).ToList();
                Set(summary, reading is null ? "—" : active.Count == 0 ? "No active alarms" : active.Count == 1 ? "1 active alarm" : $"{active.Count} active alarms",
                    reading is null ? Theme.Ink3 : active.Count == 0 ? Theme.GoodText : Theme.BadText);
                list.SetItems(active);
            });
        }

        var lamps = items.Where(item => item.Kind == MachineItemKind.Lamp).ToList();
        if (lamps.Count > 0)
        {
            var list = new LampList(Theme.Pass, showDevice: true);
            section.Add(list);
            _renderers.Add(reading => list.SetItems(lamps.Select(item => reading?.Of(item) is { } value ? Lamp(value)
                : new LampItem(item.Address, item.Name, false)).ToList()));
        }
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
        if (item.Kind == MachineItemKind.Button)
        {
            button.Click += async (_, _) => await SendAsync(MachineCommand.Press(item), item.Confirm ? $"Press {item.Name}?" : null);
            return button;
        }

        button.Click += async (_, _) =>
        {
            if (_last?.Of(item)?.On is { } on)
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

    private DarkButton Small(string text)
    {
        var button = new DarkButton(text, ButtonKind.Neutral, 9.5f) { AutoSize = true, TouchHeight = 36, Margin = new Padding(0, 2, 0, 2) };
        _actions.Add(button);
        return button;
    }

    // --- operations -----------------------------------------------------------------------------------------------

    private async Task ChangeAsync(MachineItem item)
    {
        var current = _last?.Of(item);
        var range = item.Minimum is null && item.Maximum is null ? ""
            : $" Allowed: {item.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "…"} to {item.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "…"}.";
        var recipe = item.Kind == MachineItemKind.Recipe;
        var typed = NumberDialog.Ask(this, recipe ? $"Load a recipe ({item.Name})" : $"Change {item.Name}",
            recipe
                ? $"Recipe number to load. The machine loads it from its HMI recipe table and may move its axes to the recipe positions.{range}"
                : $"New value for {item.Name}{(item.Unit.Length > 0 ? $" ({item.Unit})" : "")}. Now: {current?.Text ?? "—"}.{range}",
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
        var (command, problem) = MachineCommand.Set(item, 0);
        if (command is null)
        {
            ShowResult(false, problem ?? "The value cannot be reset.");
            return;
        }

        await SendAsync(command, item.Confirm
            ? $"Reset {item.Name} to 0?{(_last?.Of(item) is { } now ? $" It shows {now.Text} now." : "")} This cannot be undone."
            : null);
    }

    private async Task SendAsync(MachineCommand command, string? question)
    {
        if (_sending || !_monitor.Options.ControlEnabled || _closing is not { } closing)
        {
            return;
        }

        if (question is not null && MessageBox.Show(this, question, command.Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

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
            _resultOk = result.Ok;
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
            foreach (var render in _renderers)
            {
                render(_last);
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

        if (_error.Length > 0)
        {
            Set(_status, "NO CONNECTION — " + _error, Theme.BadText);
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
            Cursor = _entry && value ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    private Size Wanted()
    {
        var text = TextRenderer.MeasureText(_value, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        return new Size(Math.Max(PageKit.Px(this, 150), text.Width + PageKit.Px(this, 24)), PageKit.Px(this, 36));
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
        if (_entry && _ready)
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
        var live = _entry && _ready;
        var border = !_entry ? Theme.Line : !live ? Theme.Disabled : _hover || Focused ? Theme.Cyan : Theme.Ink2;
        var width = Math.Max(1, PageKit.Px(this, _entry ? 2 : 1));
        using (var pen = new Pen(border, width))
        {
            var half = width / 2;
            e.Graphics.DrawRectangle(pen, half, half, Width - width, Height - width);
        }

        var ink = _value == "—" ? Theme.Ink3 : _entry ? (live ? EntryInk : Theme.Ink2) : Theme.InfoText;
        TextRenderer.DrawText(e.Graphics, _value, Font, ClientRectangle, ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    // The HMI's yellow digits of an entry, a little softer on this background.
    private static readonly Color EntryInk = Theme.Hex(0xFDE68A);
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
            Height = items.Count * RowHeight;
            Visible = items.Count > 0;
        }
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = _items.Count * RowHeight;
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
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var top = i * row;
            using (var brush = new SolidBrush(item.On ? _on : Theme.Line))
            {
                graphics.FillEllipse(brush, PageKit.Px(this, 2), top + (row - dot) / 2, dot, dot);
            }

            var x = PageKit.Px(this, 2) + dot + PageKit.Px(this, 10);
            if (_showDevice)
            {
                TextRenderer.DrawText(graphics, item.Device, mono, new Rectangle(x, top, deviceWidth, row), item.On ? Theme.Ink : Theme.Ink3,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
                x += deviceWidth;
            }

            TextRenderer.DrawText(graphics, item.Name, Font, new Rectangle(x, top, Math.Max(0, Width - x), row),
                item.On ? (_showDevice ? Theme.Ink : Theme.BadText) : Theme.Ink3,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }
}
