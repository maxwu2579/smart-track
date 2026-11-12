using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Settings › PLC (R2.1 "System &amp; PLC"; details shown on request): the PLC field settings of
/// this installation (logical station, Reject M bit; MX Component and ON-only fixed: the production window offers no
/// FakePLC choice, and a configuration still on the FakePLC is shown as simulation mode). The settings are saved for the next
/// start (PlcFieldConfiguration) and can be changed only while production is stopped; saving never connects to a PLC,
/// writes to a device or gives an approval. Apart from that the page is read-only. Everything shown is what the
/// window already has from ClientCore and the validated configuration: the PLC description (PlcStatusView), the
/// configured write conditions with ClientCore's own verdict (PlcOptions.WriteBlockReason) and the Reject interlock
/// state (the station status is on Settings › Diagnostics). The one exception is PLC Test: after a confirmation it writes 1
/// once to an M bit through ClientCore's PlcManualTest (the production driver's gate, session and interlock), only while
/// production is fully stopped and every test gate is met. Nothing else here connects to or writes to a device; the Reject
/// output is resumed on the Console only. The live PLC link is not monitored and is shown as such.
/// </summary>
internal sealed class SystemPlcView : UserControl
{
    private Func<bool> _hasPermission = () => false;
    internal void BindPermission(Func<bool> hasPermission) { _hasPermission = hasPermission; RefreshFieldSettings(); }

    private readonly NoteLabel _plcBanner = new() { Margin = new Padding(0, 0, 0, 10) };
    private readonly Label _driver = new();
    private readonly Label _station = new();
    private readonly Label _device = new();
    private readonly Label _signal = new();
    private readonly Label _sdk = new();
    private readonly Label _liveLink = new()
    {
        Text = "NOT MONITORED. There is no data source for a live PLC link. Problems appear per Reject request as DISPATCH_FAILED or UNCERTAIN.",
    };

    private readonly Label _mode = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _approval = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _stationValue = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _deviceValue = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _behaviour = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _fieldInterface = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _window = new() { Font = Theme.Mono(9.5f) };
    private readonly Label _timeout = new() { Font = Theme.Mono(9.5f) };
    private readonly NoteLabel _verdict = new() { Margin = new Padding(0, 4, 0, 6) };

    private readonly NoteLabel _interlockBanner = new() { Margin = new Padding(0, 0, 0, 8) };
    private readonly Label _interlockNote = PageKit.Note("");
    private readonly DarkButton _openConsole = new("Open Console", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44 };

    // PLC field settings of this installation (saved for the next start). Auto-sized, so the section wraps them.
    private readonly Label _fieldEffective = new() { AutoSize = true };
    private readonly Label _fieldBlocked = new() { AutoSize = true };
    private readonly Label _fieldSaved = new() { AutoSize = true };
    private readonly Label _fieldContract = new() { AutoSize = true };
    private readonly Label _fieldEngineering = new() { AutoSize = true };
    private readonly Label _fieldAcceptance = new() { AutoSize = true };
    private readonly NoteLabel _fieldMode = new() { Margin = new Padding(0, 0, 0, 8) };
    private readonly Label _fieldDriver = new()
    {
        AutoSize = true, Text = "MX Component (ActUtlType, through the logical station) — fixed for this installation", Font = Theme.Body(10.5f, FontStyle.Bold),
    };
    private readonly TextBox _fieldStation = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f), MaxLength = 4 };
    private readonly TextBox _fieldDevice = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f), MaxLength = 8, CharacterCasing = CharacterCasing.Upper };
    // How the production Reject signal is written: "1" (the PLC resets it) or "10" (1, then 0 after the pulse time).
    private readonly DarkButton _signalOn = new("1 · write 1 (PLC resets it)", ButtonKind.Nav, 10f) { AutoSize = true, TouchHeight = 44 };
    private readonly DarkButton _signalPulse = new("10 · write 1, then 0", ButtonKind.Nav, 10f) { AutoSize = true, TouchHeight = 44 };
    private readonly TextBox _fieldPulse = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f), MaxLength = 4 };
    private string _fieldSignal = PlcOptions.SignalOnOnly;
    private readonly DarkButton _fieldSave = new("Save PLC settings", ButtonKind.Primary, 10f) { AutoSize = true, TouchHeight = 44 };
    private readonly DarkButton _fieldDiscard = new("Discard changes", ButtonKind.Neutral, 10f) { AutoSize = true, TouchHeight = 44 };
    private readonly Label _fieldResult = new() { AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold) };
    private readonly Label _fieldLock = new() { AutoSize = true };
    private PlcFieldConfiguration? _field;
    private AuditReporter? _audit;
    private ProductionConsole? _console;
    private PlcOptions? _effective;
    private bool _mxAvailable;
    private bool _fieldRendering;
    private bool _fieldEdited;

    // PLC Test: "1", "0" or "10" to the test address, on the Logical Station Number above (saved or not).
    private readonly TextBox _testDevice = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f), MaxLength = 8, CharacterCasing = CharacterCasing.Upper };
    private readonly TextBox _testPulse = new() { Dock = DockStyle.Fill, Font = Theme.Body(10.5f), MaxLength = 4, Text = "200" };
    private readonly DarkButton _testOn = new("1", ButtonKind.Primary, 11f) { AutoSize = true, TouchHeight = 44, Padding = new Padding(22, 0, 22, 0) };
    private readonly DarkButton _testOff = new("0", ButtonKind.Neutral, 11f) { AutoSize = true, TouchHeight = 44, Padding = new Padding(22, 0, 22, 0) };
    private readonly DarkButton _testPulseButton = new("10", ButtonKind.Primary, 11f) { AutoSize = true, TouchHeight = 44, Padding = new Padding(18, 0, 18, 0) };
    private readonly Label _testAvailability = new() { AutoSize = true };
    private readonly Label _testDetailReason = PageKit.Note("");
    private readonly Label _testResult = new() { AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false };
    private PlcManualTest? _manualTest;
    private TimeProvider _time = TimeProvider.System;
    private CancellationToken _closing;
    // From the click until the result is shown, including the confirmation: a second click does nothing.
    private bool _testBusy;

    public SystemPlcView()
    {
        SuspendLayout();
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        BuildLayout();
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ResumeLayout(false);
        _openConsole.Click += (_, _) => OpenConsoleRequested?.Invoke(this, EventArgs.Empty);
        _fieldStation.TextChanged += (_, _) => FieldEdited();
        _fieldDevice.TextChanged += (_, _) => FieldEdited();
        _fieldSave.Click += (_, _) => SaveFieldSettings();
        _fieldDiscard.Click += (_, _) =>
        {
            _fieldEdited = false;
            _fieldResult.Text = "";
            RefreshFieldSettings();
        };
        _fieldPulse.TextChanged += (_, _) => FieldEdited();
        _signalOn.Click += (_, _) => ChooseSignal(PlcOptions.SignalOnOnly);
        _signalPulse.Click += (_, _) => ChooseSignal(PlcOptions.SignalPulse);
        _testOn.Click += async (_, _) => await RunManualTestAsync(PlcTestKind.On);
        _testOff.Click += async (_, _) => await RunManualTestAsync(PlcTestKind.Off);
        _testPulseButton.Click += async (_, _) => await RunManualTestAsync(PlcTestKind.Pulse);
        _testOn.AccessibleName = "PLC Test: write 1";
        _testOff.AccessibleName = "PLC Test: write 0";
        _testPulseButton.AccessibleName = "PLC Test: write 1, then 0 after the pulse time";
        VisibleChanged += (_, _) => RefreshManualTest();
    }

    private void ChooseSignal(string signal)
    {
        if (_fieldSignal != signal)
        {
            _fieldSignal = signal;
            FieldEdited();
        }

        ShowSignalChoice();
    }

    private void ShowSignalChoice()
    {
        _signalOn.Selected = _fieldSignal == PlcOptions.SignalOnOnly;
        _signalPulse.Selected = _fieldSignal == PlcOptions.SignalPulse;
        _fieldPulse.Enabled = _signalPulse.Enabled && _fieldSignal == PlcOptions.SignalPulse;
    }

    /// <summary>The manual PLC test, the clock for its snapshot and the window's closing token.</summary>
    public void BindManualTest(PlcManualTest manualTest, TimeProvider time, CancellationToken closing)
    {
        _manualTest = manualTest;
        _time = time;
        _closing = closing;
        RefreshFieldSettings();
    }

    /// <summary>Shows whether Test is available now and why not (also called periodically: a PLC call has no event).</summary>
    public void RefreshManualTest()
    {
        if (!_hasPermission() || _manualTest is null)
        {
            return;
        }

        var reason = _testBusy || _manualTest.IsRunning ? "a PLC test is in progress." : _manualTest.BlockReason();
        _testOn.Enabled = _testOff.Enabled = _testPulseButton.Enabled = _hasPermission() && reason is null;
        _testDevice.Enabled = _testPulse.Enabled = !_testBusy && !_manualTest.IsRunning;
        var text = reason is null ? "Ready. You confirm before anything is written." : $"Unavailable: {PlcTestText.Blocked(reason)}";
        _testDetailReason.Text = reason is null
            ? "PLC Test: every test condition is met (not a link check)."
            : $"PLC Test unavailable (technical reason): {reason}";
        if (_testAvailability.Text != text)
        {
            _testAvailability.Text = text;
            _testAvailability.ForeColor = reason is null ? Theme.Ink : Theme.WarnText;
        }
    }

    private async Task RunManualTestAsync(PlcTestKind kind)
    {
        if (!_hasPermission() || _manualTest is null || _effective is null || _testBusy)
        {
            return;
        }

        _testBusy = true;
        RefreshFieldSettings();
        try
        {
            // One snapshot of the current input (saved or not): shown in the confirmation and written, unchanged.
            var problems = PlcManualTestRequest.Validate(_fieldStation.Text, _testDevice.Text, _time, out var request, kind, _testPulse.Text);
            if (request is null)
            {
                ShowTestText("Not run: invalid input (nothing was connected or sent)." + Environment.NewLine
                    + string.Join(Environment.NewLine, problems.Select(p => "- " + p)), Theme.BadText);
                return;
            }

            if (_manualTest.BlockReason() is { } blocked)
            {
                ShowTestText($"Not run: {PlcTestText.Blocked(blocked)} (nothing was connected or sent)", Theme.WarnText);
                return;
            }

            var answer = MessageBox.Show(
                FindForm(), ConfirmationText(request), "PLC Test — confirm one real write",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
            {
                ShowTestText("Cancelled. Nothing was sent.", Theme.Ink);
                return;
            }

            ShowTestText($"Testing station {request.LogicalStationNumber} · {request.Device} ← {request.Describe} … waiting for the PLC.", Theme.InfoText);
            var result = await _manualTest.RunAsync(request, _closing);
            if (!IsDisposed)
            {
                ShowTestResult(result);
            }
        }
        finally
        {
            _testBusy = false;
            if (!IsDisposed)
            {
                RefreshFieldSettings();
            }
        }
    }

    private string ConfirmationText(PlcManualTestRequest request)
    {
        var station = request.LogicalStationNumber.ToString(CultureInfo.InvariantCulture);
        var saved = _field?.SavedNow.Settings?.LogicalStationNumber;
        var notes = new List<string>();
        if (request.LogicalStationNumber != _effective!.LogicalStationNumber || (saved is { } s && s != request.LogicalStationNumber))
        {
            notes.Add($"Logical station {station} is this test's value; it differs from the saved or active station.");
        }

        if (string.Equals(request.Device, _effective.RejectDevice, StringComparison.Ordinal))
        {
            notes.Add(request.Kind == PlcTestKind.Off
                ? $"{request.Device} is the production Reject address: this sets it back to 0."
                : $"Warning: {request.Device} is the production Reject address. The PLC may run a reject action.");
        }

        if (request.Device.StartsWith('Y'))
        {
            notes.Add($"{request.Device} is a physical output: the device wired to it switches directly.");
        }

        var what = request.Kind switch
        {
            PlcTestKind.On => "One SetDevice call writing 1.",
            PlcTestKind.Off => "One SetDevice call writing 0.",
            _ => $"Two SetDevice calls: 1, then 0 after {request.PulseMilliseconds} ms.",
        };
        return "Write to the real PLC (this test's values):" + Environment.NewLine + Environment.NewLine
            + $"    Logical station: {station}" + Environment.NewLine
            + $"    Address: {request.Device}" + Environment.NewLine
            + $"    Signal: {request.Describe}" + Environment.NewLine + Environment.NewLine
            + $"{what} No retry. Settings are not saved and the production values do not change."
            + (notes.Count > 0 ? Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, notes) : "")
            + Environment.NewLine + Environment.NewLine
            + "Confirm that site staff agree and the machine is safe for this action. Write now?";
    }

    private void ShowTestResult(PlcManualTestResult result)
    {
        var request = result.Request;
        var lines = new List<string>
        {
            result.Headline,
            $"Address: station {request.LogicalStationNumber} · {request.Device} ← {request.Describe}",
            $"Time: {result.FinishedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}",
            $"Return codes: Open {PlcManualTestResult.Code(result.OpenCode)} · SetDevice {PlcManualTestResult.Code(result.WriteCode)}",
            $"Reason: {result.Reason}",
            $"Test ID: {request.Id}",
        };
        if (result.LogProblem is { } problem)
        {
            lines.Add($"The local test log could not record the result ({problem}).");
        }

        ShowTestText(string.Join(Environment.NewLine, lines), result.Outcome switch
        {
            PlcTestWriteOutcome.Acknowledged => Theme.GoodText,
            PlcTestWriteOutcome.Uncertain => Theme.BadText,
            _ => Theme.WarnText,
        });
    }

    private void ShowTestText(string text, Color color)
    {
        _testResult.ForeColor = color;
        _testResult.Text = text;
    }

    /// <summary>The saved PLC field settings, the production state that locks them, and the options in effect.</summary>
    public void BindFieldSettings(PlcFieldConfiguration field, ProductionConsole console, PlcOptions effective)
    {
        _field = field;
        _console = console;
        _effective = effective;
        RefreshFieldSettings();
    }

    internal void BindAudit(AuditReporter audit)
    {
        _audit = audit;
    }

    private void FieldEdited()
    {
        if (!_fieldRendering)
        {
            _fieldEdited = true;
            _fieldResult.Text = "";
        }
    }

    /// <summary>Re-renders the PLC field settings (also when production starts or stops).</summary>
    public void RefreshFieldSettings()
    {
        if (_field is null || _console is null || _effective is null)
        {
            return;
        }

        _fieldRendering = true;
        try
        {
            var keys = _field.Keys;
            string Source(bool startupKey) => startupKey ? "startup configuration"
                : _field.LoadedAtStart.Settings is not null ? "saved settings" : "default";
            var station = _effective.LogicalStationNumber < 0 ? "not set" : _effective.LogicalStationNumber.ToString(CultureInfo.InvariantCulture);
            _fieldEffective.Text =
                $"In effect now: {(_effective.UsesRealPlc ? "MX Component" : "simulation (FakePLC)")} ({Source(keys.Mode)}) · logical station {station}"
                + $" ({Source(keys.LogicalStationNumber)}) · Reject device {(_effective.RejectDevice.Length == 0 ? "not set" : _effective.RejectDevice)}"
                + $" ({Source(keys.RejectDevice)}) · signal {_effective.RejectSignalBehaviour} ({Source(keys.RejectSignalBehaviour)})";

            // One status line for the production Reject output. Still on the FakePLC: said as such, never as MX Component in
            // effect. MX Component selected but not writing: the reason, never a silent FakePLC.
            var blocked = _effective.UsesRealPlc ? _effective.WriteBlockReason : null;
            (_fieldMode.Text, _fieldMode.Tone) =
                !_effective.UsesRealPlc
                    ? ("Simulation (FakePLC) — nothing is written to a PLC."
                       + (keys.Mode ? " The mode is set by the startup configuration." : " Save MX Component settings below and restart to use the real PLC."), Tone.Warn)
                : !_mxAvailable ? ("MX Component is not available on this PC — Reject writes are off. See DETAILS.", Tone.Warn)
                : blocked is not null ? ($"MX Component — Reject writes blocked: {blocked}", Tone.Warn)
                : ($"MX Component — station {station} · {_effective.RejectDevice} · signal "
                   + (_effective.UsesPulse ? $"10 (1, then 0 after {_effective.RejectPulseMilliseconds} ms)" : "1")
                   + ". Reject writes allowed (link checked when production starts).", Tone.Info);
            _fieldBlocked.Text = "";

            _fieldContract.Text = "Reject signal: \"1\" writes 1 once per authorised RED and the PLC resets it; \"10\" writes 1, then 0 after"
                + " the pulse time (a 0 that is not acknowledged blocks the Reject output). Which one the PLC program needs is agreed with"
                + " the PLC engineer. This is not a device acceptance.";
            var engineering = _field.Engineering;
            _fieldEngineering.ForeColor = engineering.State == SavedPlcSettingsState.Unreadable ? Theme.WarnText : Theme.Ink;
            _fieldEngineering.Text = engineering.State switch
            {
                SavedPlcSettingsState.Loaded when engineering.Settings is { } e =>
                    $"Engineering record (Manage-SmartTrack.ps1 plc-engineering), set {e.SetAtUtc} by {e.ConfirmedBy}: readiness confirmation"
                    + $" {(e.FieldInterfaceConfirmed ? "GIVEN" : "NOT GIVEN")}; Reject time window"
                    + $" {(e.RejectTimeWindowMilliseconds > 0 ? e.RejectTimeWindowMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms" : "NOT SET")}.",
                SavedPlcSettingsState.Unreadable => engineering.Problem ?? "The PLC engineering record cannot be read.",
                _ => "Engineering record: none. The PLC engineer's readiness confirmation and the factory's Reject time window are"
                     + " not set (Manage-SmartTrack.ps1 plc-engineering); real writes stay blocked.",
            };
            _fieldAcceptance.Text = "Real-device acceptance: NOT RECORDED by this software. It is decided by the Owner after the"
                + " controlled site test; no setting here marks it.";

            var saved = _field.SavedNow;
            _fieldSaved.ForeColor = saved.State == SavedPlcSettingsState.Unreadable ? Theme.WarnText
                : _field.RestartPending ? Theme.InfoText : Theme.Ink;
            // Shown only when it matters: a save waiting for a restart, or a settings file that cannot be read.
            _fieldSaved.Text = saved.State switch
            {
                SavedPlcSettingsState.Unreadable => saved.Problem ?? "The saved PLC settings cannot be read.",
                SavedPlcSettingsState.Loaded when saved.Settings is { } s && _field.RestartPending =>
                    $"Saved: station {(s.LogicalStationNumber is { } n ? n.ToString(CultureInfo.InvariantCulture) : "(none)")}"
                    + $" · {(s.RejectDevice.Length == 0 ? "(none)" : s.RejectDevice)}"
                    + $" · signal {(s.UsesPulse ? $"10 ({s.RejectPulseMilliseconds} ms)" : "1")}. Restart the client to apply.",
                _ => "",
            };
            _fieldSaved.Visible = _fieldSaved.Text.Length > 0;

            if (!_fieldEdited)
            {
                var basis = saved.Settings;
                _fieldStation.Text = basis?.LogicalStationNumber?.ToString(CultureInfo.InvariantCulture)
                                     ?? (_effective.LogicalStationNumber >= 0 ? _effective.LogicalStationNumber.ToString(CultureInfo.InvariantCulture) : "");
                _fieldDevice.Text = basis?.RejectDevice ?? _effective.RejectDevice;
                var pulse = basis?.UsesPulse == true || (basis is null && _effective.UsesPulse);
                _fieldSignal = pulse ? PlcOptions.SignalPulse : PlcOptions.SignalOnOnly;
                var pulseMs = basis?.UsesPulse == true ? basis.RejectPulseMilliseconds : _effective.UsesPulse ? _effective.RejectPulseMilliseconds : 200;
                _fieldPulse.Text = pulseMs.ToString(CultureInfo.InvariantCulture);
            }

            // A PLC test in progress keeps its input and the saved settings unchanged until it ends.
            var testing = _testBusy || _manualTest?.IsRunning == true;
            var editable = _hasPermission() && _field.CanSave && !_console.IsRunning && !_console.IsStarting && !testing;
            foreach (var control in new Control[] { _fieldStation, _fieldDevice, _fieldSave, _fieldDiscard, _signalOn, _signalPulse })
            {
                control.Enabled = editable;
            }

            ShowSignalChoice();

            _fieldLock.Text = testing ? "Read-only while a PLC test is in progress."
                : editable ? "Applies at the next start. Saving does not connect to or write to the PLC."
                : "Read-only while production is running. Stop production to change it.";
            _fieldLock.ForeColor = editable ? Theme.Ink : Theme.InfoText;
        }
        finally
        {
            _fieldRendering = false;
        }

        RefreshManualTest();
    }

    private void SaveFieldSettings()
    {
        if (!_hasPermission() || _field is null || _console is null || _console.IsRunning || _console.IsStarting || _testBusy || _manualTest?.IsRunning == true)
        {
            return;
        }

        // The production window saves MX Component only; the FakePLC stays available to tests and the test entry.
        var problems = PlcFieldSettings.Validate(
            PlcOptions.MxComponentMode, _fieldStation.Text, _fieldDevice.Text, out var settings, _fieldSignal, _fieldPulse.Text);
        if (settings is null)
        {
            _fieldResult.ForeColor = Theme.BadText;
            _fieldResult.Text = "Not saved." + Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => "- " + p));
            return;
        }

        var previous = _field.SavedNow.Settings;
        var failed = _field.Save(settings);
        _fieldResult.ForeColor = failed is null ? Theme.GoodText : Theme.BadText;
        _fieldResult.Text = failed is null
            ? "Saved. Restart the client to apply. Nothing was connected or written, and no approval was given."
            : $"Not saved: the settings file could not be written ({failed}). The previous settings stay.";
        if (failed is null)
        {
            try
            {
                var fields = AuditPresentation.ChangedFields(previous, settings);
                if (fields.Count > 0 && _console.Factory is { } factory)
                {
                    _audit?.ReportSettingsChanged(factory.Id, "plc", fields);
                }
            }
            catch (Exception)
            {
                // Audit reporting cannot change a successful save.
            }
            _fieldEdited = false;
        }

        RefreshFieldSettings();
    }

    /// <summary>The Reject output is resumed on the Console: this page only offers the way there.</summary>
    public event EventHandler? OpenConsoleRequested;

    /// <summary>The Reject device as described by ClientCore, and the configured write conditions.</summary>
    public void ShowPlc(PlcStatusView status, PlcOptions options, bool mxAvailable)
    {
        _mxAvailable = mxAvailable;
        var (title, tone) = !status.RealPlc ? ("Simulation mode (FakePLC): nothing is written", Tone.Warn)
            : !mxAvailable ? ("MX Component unavailable", Tone.Warn)
            : options.WriteBlockReason is not null ? ("Reject writes disabled", Tone.Warn)
            : ("Real writes allowed by the configuration · link not verified", Tone.Info);
        _plcBanner.Text = $"{title}{Environment.NewLine}{status.ModeText}";
        _plcBanner.Tone = tone;
        _driver.Text = status.RealPlc ? "MX Component · ActUtlType" : "FakePLC (synthetic, in memory)";
        _station.Text = options.LogicalStationNumber < 0
            ? "not set"
            : $"{options.LogicalStationNumber.ToString(CultureInfo.InvariantCulture)} — defined in the MX Component Communication"
              + " Setup Utility; no PLC IP address or port is managed here";
        _device.Text = options.RejectDevice.Length == 0 ? "not configured (Plc:RejectDevice)" : $"{options.RejectDevice} (Plc:RejectDevice; configured, not a fixed value)";
        _signal.Text = status.SignalText;
        _sdk.Text = !status.RealPlc ? "Not used (FakePLC)."
            : mxAvailable ? "ActUtlType is registered for this process. Registration only: not a verified interface."
            : "Not available to this process: Reject requests are not written.";
        _sdk.ForeColor = status.RealPlc && !mxAvailable ? Theme.WarnText : Theme.Ink;

        _mode.Text = options.Mode;
        _approval.Text = options.RealDeviceWriteApproved ? "true" : "false";
        _stationValue.Text = options.LogicalStationNumber.ToString(CultureInfo.InvariantCulture);
        _deviceValue.Text = options.RejectDevice.Length == 0 ? "(empty)" : options.RejectDevice;
        _behaviour.Text = options.UsesPulse
            ? $"{options.RejectSignalBehaviour} ({options.RejectPulseMilliseconds.ToString(CultureInfo.InvariantCulture)} ms)"
            : options.RejectSignalBehaviour;
        _fieldInterface.Text = options.FieldInterfaceConfirmed ? "true" : "false";
        _window.Text = options.RejectTimeWindowMilliseconds.ToString(CultureInfo.InvariantCulture);
        _timeout.Text = options.OperationTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        // ClientCore's verdict on the configuration; the page does not judge the values itself.
        var blocked = options.WriteBlockReason;
        _verdict.Text = blocked is null
            ? "Every write condition is configured. A configured condition is not a test result: the PLC link is not verified here."
            : $"Real Reject writes are blocked: {blocked}";
        _verdict.Tone = blocked is null ? Tone.Info : Tone.Neutral;
    }

    public void ShowInterlock(RejectInterlockState state)
    {
        if (state.Latched)
        {
            var at = state.At is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "unknown time";
            _interlockBanner.Text = $"Blocked — an earlier write had an unknown outcome{Environment.NewLine}{state.Reason}{Environment.NewLine}"
                + $"Event {state.SourceEventId?.ToString() ?? "(unknown)"} · since {at}.";
            _interlockBanner.Tone = Tone.Bad;
            _interlockNote.Text = "Check the product and the machine, then resume on the Console. Nothing is resent.";
        }
        else
        {
            _interlockBanner.Text = "Not latched.";
            _interlockBanner.Tone = Tone.Neutral;
            _interlockNote.Text = "";
        }

        _interlockNote.Visible = state.Latched;
        _openConsole.Visible = state.Latched;
    }

    private void BuildLayout()
    {
        // Left: the production Reject output (status, address, signal) and PLC Test. Right: the interlock, then DETAILS with
        // everything technical (driver, write conditions, engineering record, agreements).
        var left = new PageColumn();
        var field = left.Add(new Section("Production reject output"));
        field.Add(_fieldMode);
        field.Add(_fieldSaved);
        field.Add(PageKit.Pair(PageKit.Field("Logical station", _fieldStation), PageKit.Field("Reject address (M, Y or D)", _fieldDevice)));
        field.Add(PageKit.Caption("Reject signal"));
        field.Add(PageKit.Buttons(_signalOn, _signalPulse));
        field.Add(PageKit.Field("Pulse time for 10 (ms, 20-5000)", _fieldPulse));
        field.Add(PageKit.Buttons(_fieldSave, _fieldDiscard));
        field.Add(PageKit.HideWhenEmpty(_fieldResult));
        field.Add(_fieldLock);

        var test = left.Add(new Section("PLC Test"));
        test.Add(PageKit.Note("1 = write 1 · 0 = write 0 (for example to bring back a signal left at 1) · 10 = write 1, then 0."
            + " Uses the logical station above (saved or not)."));
        test.Add(PageKit.Pair(PageKit.Field("Test address (M, Y or D)", _testDevice), PageKit.Field("Pulse time for 10 (ms)", _testPulse)));
        test.Add(PageKit.Buttons(_testOn, _testOff, _testPulseButton));
        test.Add(_testAvailability);
        test.Add(PageKit.HideWhenEmpty(_testResult));
        left.Finish();

        var right = new PageColumn();
        var interlock = right.Add(new Section("Reject interlock"));
        interlock.Add(_interlockBanner);
        interlock.Add(_interlockNote);
        interlock.Add(PageKit.Buttons(_openConsole));

        var plc = new Section("PLC details");
        plc.Add(_plcBanner);
        plc.Add(_fieldDriver);
        plc.Add(_fieldEffective);
        var plcValues = plc.Add(new KeyValues());
        plcValues.Add("Driver", _driver);
        plcValues.Add("Logical station", _station);
        plcValues.Add("Reject device", _device);
        plcValues.Add("Signal", _signal);
        plcValues.Add("SDK", _sdk);
        plcValues.Add("Live PLC link", _liveLink);

        var gates = new Section("Write conditions — configuration, not live measurements");
        var gateValues = gates.Add(new KeyValues());
        gateValues.Add("Plc:Mode", _mode);
        gateValues.Add("Plc:RealDeviceWriteApproved", _approval);
        gateValues.Add("Plc:LogicalStationNumber", _stationValue);
        gateValues.Add("Plc:RejectDevice", _deviceValue);
        gateValues.Add("Plc:RejectSignalBehaviour", _behaviour);
        gateValues.Add("Plc:FieldInterfaceConfirmed", _fieldInterface);
        gateValues.Add("Plc:RejectTimeWindowMilliseconds", _window);
        gateValues.Add("Plc:OperationTimeoutSeconds", _timeout);
        gates.Add(_verdict);
        gates.Add(_testDetailReason);
        gates.Add(PageKit.Note(
            "Values in effect for this run: the startup configuration with the saved field settings. Approvals and the"
            + " on-site acceptance record cannot be changed in this window."));

        var records = new Section("Interface agreement, signal and approvals");
        records.Add(PageKit.Note(
            "Saving writes this installation's settings file only: it never connects to a PLC, writes to a device or gives"
            + " an approval. Approvals are given only when starting (Start-SmartTrack.ps1 -ApproveRealPlcWrite /"
            + " -ApproveRealCameraConnection)."));
        records.Add(_fieldContract);
        records.Add(_fieldEngineering);
        records.Add(_fieldAcceptance);

        var details = new Control[] { plc, gates, records };
        right.Add(PageKit.Buttons(PageKit.Details(details)));
        foreach (var section in details)
        {
            right.Add(section);
        }

        right.Finish();

        Controls.Add(new PageSplit(left, right, even: true));
        Controls.Add(new PageHeader(
            "PLC",
            new Label
            {
                AutoSize = true, UseMnemonic = false,
                Text = "Editable while production is stopped.",
            }));
    }
}
