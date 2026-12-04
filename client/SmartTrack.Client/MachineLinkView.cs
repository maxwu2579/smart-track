using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.Client;

/// <summary>
/// Settings > Machine link: where the Machine page reads from (simulated values or the PLC through MX Component),
/// a connection test, and saving. Reads only; nothing here writes to the PLC.
/// </summary>
public sealed class MachineLinkView : OperatorView
{
    private const string SimulatedChoice = "Simulated — invented values, no machine connected";
    private const string MxChoice = "MX Component — read the machine's PLC (read only)";

    private readonly MachineMonitor _monitor;
    private readonly MachineSettingsStore _store;
    private readonly ComboBox _source = NewCombo();
    private readonly TextBox _station = NewBox();
    private readonly Label _current = NewText("", 900, bold: true);
    private readonly Label _mxStatus = NewText("", 900);
    private readonly Label _result = NewText("", 900, bold: true);
    private readonly Button _test = NewButton("Test connection");
    private readonly Button _save = NewButton("Save and use");
    private bool _busy;

    public MachineLinkView(MachineMonitor monitor, MachineSettingsStore store)
    {
        _monitor = monitor;
        _store = store;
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
        link.Add(PageKit.Buttons(_test, _save));
        link.Add(_result);
        link.Add(PageKit.Note("Reading only: nothing on this page or on the Machine page writes to the PLC."));
        var steps = column.Add(new Section("How to connect at the machine"));
        steps.Add(PageKit.Note("1. Connect this PC with a network cable to the machine's network (the switch of the PLC and the HMI)."));
        steps.Add(PageKit.Note("2. In MX Component's Communication Setup Utility, add a logical station for the FX5U (Ethernet, the PLC's IP address) and test it there."));
        steps.Add(PageKit.Note("3. Choose MX Component here, enter that station number, press Test connection, then Save and use."));
        steps.Add(PageKit.Note("4. Open the MACHINE page and compare it with the HMI: recipe number, counters, alarms."));
        column.Finish();
        Controls.Add(column);
        Controls.Add(new PageHeader("Machine link", PageKit.Note("Where the MACHINE page reads the labeller's values from.")));

        _source.SelectedIndexChanged += (_, _) => UpdateActions();
        _station.TextChanged += (_, _) => UpdateActions();
        _test.Click += async (_, _) => await TestAsync();
        _save.Click += (_, _) => Save();
        _monitor.SourceChanged += SourceChanged;
        ShowOptions(_monitor.Options);
    }

    protected override void OnClosing() => _monitor.SourceChanged -= SourceChanged;

    protected override void RenderNow()
    {
        _current.Text = $"In use: {_monitor.Source}";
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

        return new MachineOptions { Source = source, LogicalStationNumber = station, RefreshMilliseconds = _monitor.Options.RefreshMilliseconds };
    }

    private void UpdateActions()
    {
        _station.Enabled = !_busy && _source.SelectedIndex == 1;
        _source.Enabled = !_busy;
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

        if (_store.Save(options) is { } problem)
        {
            Say(false, problem);
            return;
        }

        _monitor.Use(options);
        Say(true, options.UsesMxComponent
            ? $"Saved. The MACHINE page now reads the PLC through logical station {options.LogicalStationNumber}."
            : "Saved. The MACHINE page shows simulated values.");
    }

    private void Say(bool? ok, string text)
    {
        _result.Text = text;
        _result.ForeColor = ok switch { true => Theme.GoodText, false => Theme.BadText, null => Theme.Ink2 };
    }
}
