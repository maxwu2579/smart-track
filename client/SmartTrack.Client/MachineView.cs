using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// The Machine page (moving the HMI into Smart Track): what the labeller's HMI shows, read from the PLC about once a
/// second while the page is visible, and, when Settings › Machine link allows it, the HMI main screen's operations
/// (alarm and buzzer reset, LABEL / REJECT / BTJD, NG function, dispense, counter resets). Each operation is confirmed
/// (except the two resets), sent one at a time, checked on the PLC where it has a visible result, and audited.
/// </summary>
public sealed class MachineView : UserControl
{
    private readonly MachineMonitor _monitor;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Label _subtitle = new();
    private readonly Label _banner = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Padding = new Padding(16, 6, 16, 6), TextAlign = ContentAlignment.MiddleLeft,
        BackColor = Theme.FakeYellow, ForeColor = Color.Black, Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false,
        Text = "SIMULATED DATA — this page is not connected to the machine yet. The values are invented to show the layout.",
    };
    private readonly Label _error = new() { AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold), ForeColor = Theme.BadText };
    private readonly Label _running = Value(14f);
    private readonly Label _machineOk = Value();
    private readonly Label _recipe = Value();
    private readonly Label _speed = Value();
    private readonly Label _weight = Value();
    private readonly Label _axesState = Value();
    private readonly Label[] _counters = [Value(), Value(), Value(), Value(), Value(), Value()];
    private readonly Label[] _axes = [Value(), Value(), Value()];
    private readonly Label _alarmSummary = Value(11f);
    private readonly LampList _alarms = new(Theme.Red, showDevice: false);
    private readonly LampList _inputs = new(Theme.Pass, showDevice: true);
    private readonly LampList _outputs = new(Theme.Cyan, showDevice: true);
    private readonly ProductionConsole? _console;
    private readonly AuditReporter? _audit;
    private readonly Label _controlNote = new() { AutoSize = true, Font = Theme.Body(10f), UseMnemonic = false };
    private readonly Label _commandResult = new() { AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false };
    private readonly DarkButton _alarmReset = Command("ALARM RESET");
    private readonly DarkButton _buzzerReset = Command("BUZZER RESET");
    private readonly DarkButton _dispense = Command("DISPENSE");
    private readonly DarkButton _label = Command("LABEL");
    private readonly DarkButton _reject = Command("REJECT");
    private readonly DarkButton _rejectForced = Command("REJECT FORCED");
    private readonly DarkButton _btjd = Command("BTJD");
    private readonly DarkButton _btjdForced = Command("BTJD FORCED");
    private readonly DarkButton _ng = Command("NG FUNCTION");
    private readonly DarkButton[] _counterResets;
    private CancellationTokenSource? _closing = new();
    private MachineStatus? _last;
    private bool _reading;
    private bool _sending;

    public MachineView(MachineMonitor monitor, IOptions<MachineOptions> options, ProductionConsole? console = null, AuditReporter? audit = null)
    {
        _monitor = monitor;
        _console = console;
        _audit = audit;
        _counterResets = FukaMc3.CounterNames.Select(name => Command("Reset " + name.ToLowerInvariant())).ToArray();
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _timer = new System.Windows.Forms.Timer { Interval = Math.Clamp(options.Value.RefreshMilliseconds, 250, 10_000) };
        _timer.Tick += async (_, _) => await RefreshAsync();

        var left = new PageColumn();
        var operate = left.Add(new Section("Operate"));
        operate.Add(_controlNote);
        operate.Add(PageKit.Buttons(_alarmReset, _buzzerReset, _dispense));
        operate.Add(PageKit.Buttons(_label, _reject, _rejectForced));
        operate.Add(PageKit.Buttons(_btjd, _btjdForced, _ng));
        operate.Add(_commandResult);
        var status = left.Add(new Section("Machine"));
        var statusValues = status.Add(new KeyValues());
        statusValues.Add("State", _running);
        statusValues.Add("Machine OK", _machineOk);
        statusValues.Add("Recipe no.", _recipe);
        statusValues.Add("Speed", _speed);
        statusValues.Add("Weight", _weight);
        status.Add(_error);
        var counters = left.Add(new Section("Counters"));
        var counterValues = counters.Add(new KeyValues());
        string[] counterNames = ["Product counter", "Label counter", "Total products", "Total labels", "System products", "System labels"];
        for (var i = 0; i < _counters.Length; i++)
        {
            counterValues.Add(counterNames[i], _counters[i]);
        }
        counters.Add(PageKit.Buttons(_counterResets));
        var axes = left.Add(new Section("Auto axes"));
        var axisValues = axes.Add(new KeyValues());
        axisValues.Add("All axes", _axesState);
        string[] axisNames = ["Appc vertical", "Appc horizontal", "Centering horizontal"];
        for (var i = 0; i < _axes.Length; i++)
        {
            axisValues.Add(axisNames[i], _axes[i]);
        }
        axes.Add(PageKit.Note("Homing, jogging and moving the axes stay on the machine's HMI."));
        left.Finish();

        var right = new PageColumn();
        var alarms = right.Add(new Section("Alarms"));
        alarms.Add(_alarmSummary);
        alarms.Add(_alarms);
        alarms.Add(PageKit.Note($"Only active alarms are listed ({FukaMc3.AlarmTexts.Count} alarms are watched, as on the HMI)."));
        var inputs = right.Add(new Section("Inputs (X)"));
        inputs.Add(_inputs);
        var outputs = right.Add(new Section("Outputs (Y)"));
        outputs.Add(_outputs);
        right.Finish();

        _alarmReset.Click += async (_, _) => await SendAsync(FukaMc3.AlarmReset, null);
        _buzzerReset.Click += async (_, _) => await SendAsync(FukaMc3.BuzzerReset, null);
        _dispense.Click += async (_, _) => await SendAsync(FukaMc3.Dispense, "Dispense one label now? The label motor turns.");
        _label.Click += async (_, _) => await SwitchAsync(FukaMc3.Label, _last?.Switches.Label);
        _reject.Click += async (_, _) => await SwitchAsync(FukaMc3.Reject, _last?.Switches.Reject);
        _rejectForced.Click += async (_, _) => await SwitchAsync(FukaMc3.RejectForced, _last?.Switches.RejectForced);
        _btjd.Click += async (_, _) => await SwitchAsync(FukaMc3.Btjd, _last?.Switches.Btjd);
        _btjdForced.Click += async (_, _) => await SwitchAsync(FukaMc3.BtjdForced, _last?.Switches.BtjdForced);
        _ng.Click += async (_, _) =>
        {
            if (_last is { } last)
            {
                var stop = !last.Switches.NgStopsMachine;
                await SendAsync(FukaMc3.NgStopsMachine(stop), stop
                    ? "Change the NG function to STOP THE MACHINE? On a camera NG the machine stops and REJECT is turned off."
                    : "Change the NG function to REJECT THE PRODUCT? On a camera NG the product is rejected.");
            }
        };
        for (var i = 0; i < _counterResets.Length; i++)
        {
            var index = i;
            _counterResets[i].Click += async (_, _) => await SendAsync(FukaMc3.ResetCounter(index),
                $"Reset the {FukaMc3.CounterNames[index].ToLowerInvariant()} to 0?"
                + (_last is { } last ? $" It shows {MachineStatus.Count(CounterValue(last, index))} now." : "") + " This cannot be undone.");
        }

        Controls.Add(new PageSplit(left, right, 520));
        Controls.Add(_banner);
        _banner.Visible = monitor.IsSimulated;
        monitor.SourceChanged += SourceChanged;
        Controls.Add(new PageHeader("Machine", _subtitle));
        _subtitle.Text = $"{FukaMc3.MachineName} · {monitor.Source}";
        UpdateControls();
        VisibleChanged += (_, _) => Follow();
        HandleCreated += (_, _) => Follow();
    }

    // The banner spans the page; its height follows its text at the current DPI.
    protected override void OnLayout(LayoutEventArgs e)
    {
        var height = _banner.GetPreferredSize(new Size(Math.Max(1, Width), 0)).Height;
        if (_banner.Height != height)
        {
            _banner.Height = height;
        }

        base.OnLayout(e);
    }

    // Settings > Machine link changed the source: the banner and the subtitle follow at once.
    private void SourceChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(() =>
            {
                _banner.Visible = _monitor.IsSimulated;
                Set(_subtitle, $"{FukaMc3.MachineName} · {_monitor.Source}");
                Set(_error, "");
                _last = null;
                UpdateControls();
                _ = RefreshAsync();
            });
        }
    }

    private static DarkButton Command(string text) => new(text, ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44 };

    private static long CounterValue(MachineStatus status, int index) => index switch
    {
        0 => status.ProductCounter,
        1 => status.LabelCounter,
        2 => status.TotalProductCounter,
        3 => status.TotalLabelCounter,
        4 => status.SystemProductCounter,
        _ => status.SystemLabelCounter,
    };

    private async Task SwitchAsync(Func<bool, MachineCommand> make, bool? now)
    {
        if (now is not { } on)
        {
            return;
        }

        var command = make(!on);
        await SendAsync(command, $"Turn {command.Text}?");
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
        UpdateControls();
        Set(_commandResult, $"{command.Text} — sending…", Theme.Ink2);
        try
        {
            var result = await _monitor.SendAsync(command, closing.Token);
            if (_console?.Factory is { } factory)
            {
                _audit?.ReportMachineCommand(factory.Id, command.Code, result.Ok, _monitor.IsSimulated);
            }

            if (!IsDisposed)
            {
                Set(_commandResult, result.Message, result.Ok ? Theme.GoodText : Theme.BadText);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _sending = false;
            if (!IsDisposed)
            {
                UpdateControls();
                _ = RefreshAsync();
            }
        }
    }

    // Buttons work only when operating is allowed, the last read succeeded and nothing is being sent; switch buttons
    // show the state the PLC holds.
    private void UpdateControls()
    {
        var allowed = _monitor.Options.ControlEnabled;
        var ready = allowed && _last is not null && !_sending;
        Set(_controlNote, !allowed
            ? "View only. To use these buttons, allow operating the machine in Settings › Machine link."
            : _last is null ? "Waiting for the PLC: the buttons work once the machine is read."
            : _monitor.IsSimulated ? "Simulated data: the buttons change only the invented values. Each operation is recorded in the Audit log."
            : "These buttons write to the machine's PLC, like the HMI. Each operation is recorded in the Audit log.",
            allowed && !_monitor.IsSimulated ? Theme.WarnText : Theme.Ink2);
        foreach (var button in new[] { _alarmReset, _buzzerReset, _dispense, _label, _reject, _rejectForced, _btjd, _btjdForced, _ng }.Concat(_counterResets))
        {
            if (button.Enabled != ready)
            {
                button.Enabled = ready;
            }
        }

        var switches = _last?.Switches;
        Toggle(_label, "LABEL", switches?.Label);
        Toggle(_reject, "REJECT", switches?.Reject);
        Toggle(_rejectForced, "REJECT FORCED", switches?.RejectForced);
        Toggle(_btjd, "BTJD", switches?.Btjd);
        Toggle(_btjdForced, "BTJD FORCED", switches?.BtjdForced);
        var ng = switches is null ? "NG FUNCTION" : switches.NgStopsMachine ? "NG: STOP MACHINE" : "NG: REJECT PRODUCT";
        if (_ng.Text != ng)
        {
            _ng.Text = ng;
        }
    }

    private static void Toggle(DarkButton button, string name, bool? on)
    {
        var text = on is { } value ? $"{name}: {(value ? "ON" : "OFF")}" : name;
        if (button.Text != text)
        {
            button.Text = text;
        }

        var kind = on == true ? ButtonKind.Start : ButtonKind.Neutral;
        if (button.Kind != kind)
        {
            button.Kind = kind;
        }
    }

    private static Label Value(float points = 10.5f) => new() { AutoSize = true, Font = Theme.Body(points, FontStyle.Bold), Text = "—" };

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
            var status = await _monitor.ReadAsync(closing.Token);
            if (IsDisposed)
            {
                return;
            }

            Show(status);
            _last = status;
            UpdateControls();
            Set(_error, "");
            Set(_subtitle, $"{FukaMc3.MachineName} · {(_monitor.Options.ControlEnabled ? "operating allowed" : "view only")} · {_monitor.Source} · updated {SiteTime.Text(DateTimeOffset.UtcNow, "HH:mm:ss")}");
        }
        catch (MachineReadException exception)
        {
            if (!IsDisposed)
            {
                Set(_error, exception.Message);
                Set(_running, "NO CONNECTION", Theme.BadText);
                _last = null;
                UpdateControls();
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

    private void Show(MachineStatus status)
    {
        Set(_running, status.Running ? "RUNNING" : "STOPPED", status.Running ? Theme.GoodText : Theme.WarnText);
        Set(_machineOk, status.MachineOk ? "OK" : "NOT OK", status.MachineOk ? Theme.GoodText : Theme.BadText);
        Set(_recipe, status.RecipeNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Set(_speed, $"{status.PartsPerMinute} PPM");
        Set(_weight, status.Weight.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        long[] counts = [status.ProductCounter, status.LabelCounter, status.TotalProductCounter, status.TotalLabelCounter,
            status.SystemProductCounter, status.SystemLabelCounter];
        for (var i = 0; i < counts.Length; i++)
        {
            Set(_counters[i], MachineStatus.Count(counts[i]));
        }

        Set(_axesState, status.AxesHoming ? "Homing" : status.AxesReached ? "Reached" : "Not reached",
            status.AxesReached && !status.AxesHoming ? Theme.GoodText : Theme.WarnText);
        for (var i = 0; i < _axes.Length && i < status.Axes.Count; i++)
        {
            var axis = status.Axes[i];
            Set(_axes[i], $"{axis.PositionMm:0.00} mm · {axis.StateText}");
        }

        var active = status.ActiveAlarms.Count();
        Set(_alarmSummary, active == 0 ? "No active alarms" : active == 1 ? "1 active alarm" : $"{active} active alarms",
            active == 0 ? Theme.GoodText : Theme.BadText);
        _alarms.SetItems(status.ActiveAlarms.ToList());
        _inputs.SetItems(status.Inputs);
        _outputs.SetItems(status.Outputs);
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
            _closing?.Cancel();
            _closing?.Dispose();
            _closing = null;
        }

        base.Dispose(disposing);
    }
}

/// <summary>Rows of lamps (a dot, the device, the name), painted in one pass: cheap to refresh every second.</summary>
internal sealed class LampList : Control
{
    private readonly Color _on;
    private readonly bool _showDevice;
    private IReadOnlyList<MachineLamp> _items = [];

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

    public void SetItems(IReadOnlyList<MachineLamp> items)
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
        var deviceWidth = _showDevice ? PageKit.Px(this, 48) : 0;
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
