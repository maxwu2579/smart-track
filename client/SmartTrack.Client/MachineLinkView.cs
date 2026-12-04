using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Settings > Machine link: where the Machine page reads from (simulated values or the PLC through MX Component),
/// a connection test, whether the Machine page may operate the machine, and saving. Nothing here writes to the PLC;
/// the connection test reads only.
/// </summary>
public sealed class MachineLinkView : OperatorView
{
    private const string SimulatedChoice = "Simulated — invented values, no machine connected";
    private const string MxChoice = "MX Component — read the machine's PLC (read only)";

    private readonly MachineMonitor _monitor;
    private readonly MachineSettingsStore _store;
    private readonly ProductionConsole? _console;
    private readonly AuditReporter? _audit;
    private readonly CheckBox _control = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10.5f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 2),
        Text = "Allow operating the machine from the MACHINE page", UseMnemonic = false,
    };
    private readonly ComboBox _source = NewCombo();
    private readonly TextBox _station = NewBox();
    private readonly Label _current = NewText("", 900, bold: true);
    private readonly Label _mxStatus = NewText("", 900);
    private readonly Label _result = NewText("", 900, bold: true);
    private readonly Button _test = NewButton("Test connection");
    private readonly Button _save = NewButton("Save and use");
    private bool _busy;

    public MachineLinkView(MachineMonitor monitor, MachineSettingsStore store, ProductionConsole? console = null, AuditReporter? audit = null)
    {
        _monitor = monitor;
        _store = store;
        _console = console;
        _audit = audit;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _source.DropDownStyle = ComboBoxStyle.DropDownList;
        _source.Items.AddRange([SimulatedChoice, MxChoice]);
        ((DarkButton)_save).Kind = ButtonKind.Primary;

        var column = new PageColumn();
        var link = column.Add(new Section("Data source of the Machine page"));
        link.Add(_current);
        link.Add(PageKit.Field("Source", _source));
        link.Add(PageKit.Field("MX Component logical station", _station));
        link.Add(_mxStatus);
        link.Add(_control);
        link.Add(PageKit.Note("Off: the MACHINE page only shows the machine. On: its buttons write to the PLC, like the HMI's main "
            + "screen: alarm and buzzer reset, LABEL / REJECT / BTJD, NG function, dispense one label, counter resets. Each operation "
            + "is recorded in the Audit log. Axes, parameters and recipes stay on the HMI."));
        link.Add(PageKit.Buttons(_test, _save));
        link.Add(_result);
        link.Add(PageKit.Note("Test connection only reads. Nothing on this page writes to the PLC."));
        var steps = column.Add(new Section("How to connect at the machine"));
        steps.Add(PageKit.Note("1. Connect this PC with a network cable to the machine's network (the switch of the PLC and the HMI)."));
        steps.Add(PageKit.Note("2. In MX Component's Communication Setup Utility, add a logical station for the FX5U (Ethernet, the PLC's IP address) and test it there."));
        steps.Add(PageKit.Note("3. Choose MX Component here, enter that station number, press Test connection, then Save and use."));
        steps.Add(PageKit.Note("4. Open the MACHINE page and compare it with the HMI: recipe number, counters, alarms."));
        column.Finish();
        Controls.Add(column);
        Controls.Add(new PageHeader("Machine link", PageKit.Note("Where the MACHINE page reads the labeller's values from.")));

        _source.SelectedIndexChanged += (_, _) => UpdateActions();
        _control.CheckedChanged += (_, _) => UpdateActions();
        _station.TextChanged += (_, _) => UpdateActions();
        _test.Click += async (_, _) => await TestAsync();
        _save.Click += (_, _) => Save();
        _monitor.SourceChanged += SourceChanged;
        ShowOptions(_monitor.Options);
    }

    protected override void OnClosing() => _monitor.SourceChanged -= SourceChanged;

    protected override void RenderNow()
    {
        _current.Text = $"In use: {_monitor.Source}" + (_monitor.Options.ControlEnabled ? " · operating the machine allowed" : " · view only");
        _current.ForeColor = _monitor.IsSimulated ? Theme.WarnText : Theme.GoodText;
        var unavailable = MxComponentMachineReader.Unavailable();
        _mxStatus.Text = unavailable ?? $"MX Component is installed on this PC ({(Environment.Is64BitProcess ? "64" : "32")}-bit control).";
        _mxStatus.ForeColor = unavailable is null ? Theme.Ink2 : Theme.WarnText;
        UpdateActions();
    }

    private void SourceChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(RenderNow);
        }
    }

    private void ShowOptions(MachineOptions options)
    {
        _source.SelectedIndex = options.UsesMxComponent ? 1 : 0;
        _station.Text = options.UsesMxComponent ? options.LogicalStationNumber.ToString(CultureInfo.InvariantCulture) : "";
        _control.Checked = options.ControlEnabled;
        RenderNow();
    }

    // The options typed, or null with the reason shown.
    private MachineOptions? Typed(bool show)
    {
        var mx = _source.SelectedIndex == 1;
        var station = 0;
        if (mx && !int.TryParse(_station.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out station))
        {
            if (show)
            {
                Say(false, "Enter the logical station number (a whole number, as set in the Communication Setup Utility).");
            }
            return null;
        }

        var source = mx ? MachineOptions.MxComponent : MachineOptions.Simulated;
        if (MachineSettingsStore.Problem(source, station) is { } problem)
        {
            if (show)
            {
                Say(false, problem);
            }
            return null;
        }

        return new MachineOptions
        {
            Source = source, LogicalStationNumber = station, RefreshMilliseconds = _monitor.Options.RefreshMilliseconds, ControlEnabled = _control.Checked,
        };
    }

    private void UpdateActions()
    {
        _station.Enabled = !_busy && _source.SelectedIndex == 1;
        _source.Enabled = !_busy;
        _control.Enabled = !_busy;
        _test.Enabled = _save.Enabled = !_busy && Typed(show: false) is not null;
    }

    private async Task TestAsync()
    {
        if (Typed(show: true) is not { } options)
        {
            return;
        }

        _busy = true;
        UpdateActions();
        Say(null, options.UsesMxComponent ? "Connecting to the PLC… (if it does not answer, this waits for the Time out set for the station in the Communication Setup Utility)" : "Testing…");
        try
        {
            var (ok, message) = await _monitor.TestAsync(options, CancellationToken.None);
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
                UpdateActions();
            }
        }
    }

    private void Save()
    {
        if (Typed(show: true) is not { } options)
        {
            return;
        }

        var previous = _monitor.Options;
        if (options.ControlEnabled && !previous.ControlEnabled && MessageBox.Show(this,
                "The MACHINE page will be able to operate the machine: reset alarms, turn LABEL / REJECT / BTJD on and off, change "
                + "the NG function, dispense a label and reset counters.\n\nUse it only when you can see the machine, or know "
                + "that nobody is working on it. Allow it?",
                "Allow operating the machine", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        if (_store.Save(options) is { } problem)
        {
            Say(false, problem);
            return;
        }

        _monitor.Use(options);
        var fields = new List<string>();
        if (previous.Source != options.Source) fields.Add("Source");
        if (previous.LogicalStationNumber != options.LogicalStationNumber) fields.Add("LogicalStationNumber");
        if (previous.ControlEnabled != options.ControlEnabled) fields.Add("ControlEnabled");
        if (fields.Count > 0 && _console?.Factory is { } factory)
        {
            _audit?.ReportSettingsChanged(factory.Id, "machine", fields);
        }

        var where = options.UsesMxComponent
            ? $"The MACHINE page now reads the PLC through logical station {options.LogicalStationNumber}"
            : "The MACHINE page shows simulated values";
        Say(true, $"Saved. {where}; {(options.ControlEnabled ? "its buttons can operate the machine." : "it only shows the machine.")}");
    }

    private void Say(bool? ok, string text)
    {
        _result.Text = text;
        _result.ForeColor = ok switch { true => Theme.GoodText, false => Theme.BadText, null => Theme.Ink2 };
    }
}
