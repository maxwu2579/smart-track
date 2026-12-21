using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Settings › Machine link: where the Machine page reads from (simulated values or the PLC through MX Component),
/// which machine profile it shows, whether it may operate the machine, a connection test, and a read / write test of
/// one address. The connection test and Read only read; the write test writes only when operating is allowed, after a
/// confirmation, and is audited.
/// </summary>
public sealed class MachineLinkView : OperatorView
{
    private const string SimulatedChoice = "Simulated (no machine)";
    private const string MxChoice = "MX Component (PLC)";

    private sealed record ProfileChoice(MachineProfile Profile)
    {
        public override string ToString() => Profile.Name;
    }

    private readonly MachineMonitor _monitor;
    private readonly MachineSettingsStore _store;
    private readonly MachineProfileStore _profiles;
    private readonly ProductionConsole? _console;
    private readonly AuditReporter? _audit;
    private readonly CheckBox _control = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10.5f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 2),
        Text = "Allow operating the machine", UseMnemonic = false,
    };
    private readonly ComboBox _source = NewCombo();
    private readonly ComboBox _profile = NewCombo();
    private readonly TextBox _station = NewBox();
    private readonly Label _current = NewText("", 900, bold: true);
    private readonly Label _mxStatus = NewText("", 900);
    private readonly Label _result = NewText("", 900, bold: true);
    private readonly Button _test = NewButton("Test connection");
    private readonly Button _save = NewButton("Save and use");
    private readonly CheckBox _recipeFollows = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10.5f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 2),
        Text = "Load the product's machine recipe when the product changes", UseMnemonic = false,
    };
    private readonly TextBox _recipeDetail = NewBox();
    private readonly TextBox _bottleCounter = NewBox();
    private readonly TextBox _cameraAnswer = NewBox();
    private readonly TextBox _bottleNumber = NewBox();
    private readonly TextBox _address = NewBox();
    private readonly TextBox _value = NewBox();
    private readonly Button _read = NewButton("Read");
    private readonly Button _write = NewButton("Write");
    private readonly Button _press = NewButton("Press");
    private readonly Label _testResult = NewText("", 900, bold: true);
    private readonly MachineAccess? _access;
    private readonly Label _passwordState = NewText("", 900, bold: true);
    private readonly ComboBox _passwordLevel = NewCombo();
    private readonly TextBox _password = NewBox();
    private readonly TextBox _passwordAgain = NewBox();
    private readonly Button _setPassword = NewButton("Set password");
    private readonly Button _removePassword = NewButton("Remove password");
    private readonly Button _lock = NewButton("Log out");
    private readonly Button _editPage = NewButton("Edit the MACHINE page");
    private readonly Label _passwordResult = NewText("", 900, bold: true);
    private readonly MachineLockWatch? _lockWatch;
    private readonly Label _lockState = NewText("", 900, bold: true);
    private readonly Label _lockDetail = NewText("", 900);
    private readonly Button _licence = NewButton("Licence / enter code");
    private bool _busy;

    /// <summary>"Edit the MACHINE page" was pressed: the main window shows the Machine page as its profile's editor.</summary>
    public event EventHandler? EditPageRequested;

    public MachineLinkView(MachineMonitor monitor, MachineSettingsStore store, MachineProfileStore profiles, ProductionConsole? console = null,
        AuditReporter? audit = null, MachineAccess? access = null, MachineLockWatch? lockWatch = null)
    {
        _monitor = monitor;
        _lockWatch = lockWatch;
        _access = access;
        _store = store;
        _profiles = profiles;
        _console = console;
        _audit = audit;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _source.DropDownStyle = ComboBoxStyle.DropDownList;
        _source.Items.AddRange([SimulatedChoice, MxChoice]);
        _profile.DropDownStyle = ComboBoxStyle.DropDownList;
        _profile.Width = Math.Max(_profile.Width, 420);
        ((DarkButton)_save).Kind = ButtonKind.Primary;

        var left = new PageColumn();
        var link = left.Add(new Section("Connection"));
        link.Add(_current);
        link.Add(PageKit.Pair(PageKit.Field("Source", _source), PageKit.Field("MX logical station", _station)));
        link.Add(_mxStatus);
        link.Add(PageKit.Field("Machine profile", _profile));
        link.Add(_control);

        var recipe = left.Add(new Section("Machine recipe"));
        recipe.Add(_recipeFollows);
        recipe.Add(PageKit.Field("Recipe number detail", _recipeDetail));

        var trigger = left.Add(new Section("Bottle trigger & reject"));
        trigger.Add(PageKit.Pair(PageKit.Field("Bottle counter (D reg)", _bottleCounter), PageKit.Field("Camera answer (ms)", _cameraAnswer)));
        trigger.Add(PageKit.Field("Bottle number for Reject (D register, empty = off)", _bottleNumber));
        trigger.Add(PageKit.Note("Leave Bottle counter empty to disable. With a bottle counter, the camera takes one picture for each bottle the PLC counts. "
                                 + "A bottle without an answer in time is a NO_READ and is rejected. With a bottle number "
                                 + "register, each Reject first writes the bottle's counter value there, so the PLC knows which bottle to reject."));
        trigger.Add(PageKit.Buttons(_test, _save));
        trigger.Add(_result);

        // The page's layout is changed here, not on the MACHINE page itself: that page is the one customers see.
        var page = left.Add(new Section("MACHINE page layout"));
        page.Add(PageKit.Buttons(_editPage));
        _editPage.Click += (_, _) => EditPageRequested?.Invoke(this, EventArgs.Empty);

        var probe = left.Add(new Section("Read / write test"));
        probe.Add(PageKit.Pair(PageKit.Field("Address (D100, M12, X10)", _address), PageKit.Field("Value", _value)));
        probe.Add(PageKit.Buttons(_read, _write, _press));
        probe.Add(_testResult);
        left.Finish();

        var right = new PageColumn();
        if (lockWatch is not null)
        {
            var licence = right.Add(new Section("Licence"));
            licence.Add(_lockState);
            licence.Add(_lockDetail);
            licence.Add(PageKit.Note($"Machine ID: {lockWatch.MachineId ?? "(not available)"}"));
            licence.Add(PageKit.Buttons(_licence));
            _licence.Click += (_, _) => MachineLockDialog.Open(FindForm() ?? (IWin32Window)this, lockWatch);
            lockWatch.Changed += LockChanged;
            ShowLock();
        }

        if (access is not null)
        {
            var passwords = right.Add(new Section("Passwords"));
            passwords.Add(_passwordState);
            for (var level = MachineLevels.Lowest + 1; level <= MachineLevels.Changeable; level++)
            {
                _passwordLevel.Items.Add($"{level} {MachineLevels.Name(level)}");
            }

            _passwordLevel.DropDownStyle = ComboBoxStyle.DropDownList;
            _passwordLevel.SelectedIndex = MachineLevels.Changeable - 1;
            _password.UseSystemPasswordChar = _passwordAgain.UseSystemPasswordChar = true;
            _password.MaxLength = _passwordAgain.MaxLength = MachinePasswordStore.MaxLength;
            passwords.Add(PageKit.Field("Level", _passwordLevel));
            passwords.Add(PageKit.Field("New password", _password));
            passwords.Add(PageKit.Field("New password again", _passwordAgain));
            passwords.Add(PageKit.Buttons(_setPassword, _removePassword, _lock));
            passwords.Add(_passwordResult);
            _setPassword.Click += (_, _) => SetPassword(remove: false);
            _removePassword.Click += (_, _) => SetPassword(remove: true);
            _lock.Click += (_, _) =>
            {
                access.Lock();
                Password(true, "Logged out: back to USER1.");
            };
            access.Changed += AccessChanged;
        }

        right.Finish();
        Controls.Add(new PageSplit(left, right, 520));
        Controls.Add(new PageHeader("Machine link", PageKit.Note("")));

        _source.SelectedIndexChanged += (_, _) => UpdateActions();
        _control.CheckedChanged += (_, _) => UpdateActions();
        _recipeFollows.CheckedChanged += (_, _) => UpdateActions();
        _recipeDetail.TextChanged += (_, _) => UpdateActions();
        _station.TextChanged += (_, _) => UpdateActions();
        _bottleCounter.TextChanged += (_, _) => UpdateActions();
        _cameraAnswer.TextChanged += (_, _) => UpdateActions();
        _bottleNumber.TextChanged += (_, _) => UpdateActions();
        _profile.SelectedIndexChanged += (_, _) => UpdateActions();
        _address.TextChanged += (_, _) => UpdateActions();
        _test.Click += async (_, _) => await TestAsync();
        _save.Click += (_, _) => Save();
        _read.Click += async (_, _) => await ReadAsync();
        _write.Click += async (_, _) => await WriteAsync(press: false);
        _press.Click += async (_, _) => await WriteAsync(press: true);
        _monitor.SourceChanged += SourceChanged;
        ShowOptions(_monitor.Options);
    }

    protected override void OnClosing()
    {
        _monitor.SourceChanged -= SourceChanged;
        if (_access is not null)
        {
            _access.Changed -= AccessChanged;
        }

        if (_lockWatch is not null)
        {
            _lockWatch.Changed -= LockChanged;
        }
    }

    private void LockChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(ShowLock);
        }
    }

    private void ShowLock()
    {
        if (_lockWatch is null || IsDisposed)
        {
            return;
        }

        var status = _lockWatch.Status;
        _lockState.Text = MachineLockDialog.Headline(status);
        _lockState.ForeColor = MachineLockDialog.Colour(status);
        _lockDetail.Text = MachineLockDialog.Details(status);
    }

    private void AccessChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(ShowPasswords);
        }
    }

    private void ShowPasswords()
    {
        if (_access is null || IsDisposed)
        {
            return;
        }

        var set = _access.Passwords.Levels();
        _passwordState.Text = $"Logged in: {MachineLevels.Name(_access.Level)}  ·  Set: "
            + string.Join(", ", set.Where(level => level <= MachineLevels.Changeable).Select(MachineLevels.Name).DefaultIfEmpty("none"));
        _passwordState.ForeColor = _access.SettingsProtected ? Theme.GoodText : Theme.WarnText;
    }

    private void Password(bool ok, string text)
    {
        _passwordResult.Text = text;
        _passwordResult.ForeColor = ok ? Theme.GoodText : Theme.BadText;
        ShowPasswords();
    }

    // Setting or removing a password is a Machine setting: SYSADMIN (anyone while SYSADMIN has none).
    private void SetPassword(bool remove)
    {
        if (_access is null
            || MachineAccessPrompt.ChangePassword(this, _access, _passwordLevel.SelectedIndex + 1, _password.Text, _passwordAgain.Text, remove,
                _console, _audit) is not var (ok, message))
        {
            return;
        }

        if (ok)
        {
            _password.Text = _passwordAgain.Text = "";
        }

        Password(ok, message);
    }

    protected override void RenderNow()
    {
        ShowPasswords();
        FillProfiles((_profile.SelectedItem as ProfileChoice)?.Profile.Id ?? _monitor.Profile.Id);
        _current.Text = $"{_monitor.Source} · {_monitor.Profile.Name}" + (_monitor.Options.ControlEnabled ? "" : " · view only");
        _current.ForeColor = _monitor.IsSimulated ? Theme.WarnText : Theme.GoodText;
        var unavailable = MxComponentMachineReader.Unavailable();
        _mxStatus.Text = unavailable ?? "";
        _mxStatus.Visible = unavailable is not null;
        _mxStatus.ForeColor = unavailable is null ? Theme.Ink2 : Theme.WarnText;
        UpdateActions();
    }

    // The profile list is read again each time the page is shown: Settings › Machine profiles may have changed it.
    private void FillProfiles(string selectedId)
    {
        var profiles = _profiles.List();
        var same = _profile.Items.Count == profiles.Count && profiles.Select((profile, i) => (_profile.Items[i] as ProfileChoice)?.Profile == profile).All(x => x);
        if (!same)
        {
            _profile.BeginUpdate();
            _profile.Items.Clear();
            _profile.Items.AddRange(profiles.Select(profile => (object)new ProfileChoice(profile)).ToArray());
            _profile.EndUpdate();
        }

        var index = profiles.ToList().FindIndex(profile => profile.Id == selectedId);
        _profile.SelectedIndex = index >= 0 ? index : 0;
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
        _recipeFollows.Checked = options.RecipeFollowsProduct;
        _recipeDetail.Text = options.RecipeDetail;
        _bottleCounter.Text = options.BottleCounter;
        _cameraAnswer.Text = options.CameraAnswerMilliseconds.ToString(CultureInfo.InvariantCulture);
        _bottleNumber.Text = options.BottleNumber;
        FillProfiles(_monitor.Profile.Id);
        RenderNow();
    }

    // The options typed, or null with the reason shown.
    private (MachineOptions Options, MachineProfile Profile)? Typed(bool show)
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

        if (_profile.SelectedItem is not ProfileChoice { Profile: var profile })
        {
            return null;
        }

        var detail = _recipeDetail.Text.Trim();
        if (ProductDetails.TitleError(detail, []) is { } detailProblem)
        {
            if (show)
            {
                Say(false, "Product detail name: " + detailProblem);
            }
            return null;
        }

        var counter = _bottleCounter.Text.Trim().ToUpperInvariant();
        if (BottleTriggerSettings.CounterProblem(counter) is { } counterProblem)
        {
            if (show)
            {
                Say(false, counterProblem);
            }
            return null;
        }

        if (!int.TryParse(_cameraAnswer.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var answer)
            || BottleTriggerSettings.AnswerProblem(answer) is not null)
        {
            if (show)
            {
                Say(false, BottleTriggerSettings.AnswerProblem(0)!);
            }
            return null;
        }

        var number = _bottleNumber.Text.Trim().ToUpperInvariant();
        if (BottleTriggerSettings.NumberProblem(counter, number) is { } numberProblem)
        {
            if (show)
            {
                Say(false, numberProblem);
            }
            return null;
        }

        if (counter.Length > 0 && !mx)
        {
            if (show)
            {
                Say(false, "The bottle counter is read through MX Component: choose MX Component, or clear the bottle counter.");
            }
            return null;
        }

        return (new MachineOptions
        {
            Source = source, LogicalStationNumber = station, RefreshMilliseconds = _monitor.Options.RefreshMilliseconds,
            ControlEnabled = _control.Checked, ProfileId = profile.Id, RecipeFollowsProduct = _recipeFollows.Checked, RecipeDetail = detail,
            BottleCounter = counter, BottleCounterPollMilliseconds = _monitor.Options.BottleCounterPollMilliseconds,
            CameraAnswerMilliseconds = answer, BottleNumber = number,
        }, profile);
    }

    private void UpdateActions()
    {
        _station.Enabled = !_busy && _source.SelectedIndex == 1;
        _source.Enabled = _profile.Enabled = _control.Enabled = _recipeFollows.Enabled = _bottleCounter.Enabled = _cameraAnswer.Enabled = _bottleNumber.Enabled = !_busy;
        _recipeDetail.Enabled = !_busy && _recipeFollows.Checked;
        _test.Enabled = _save.Enabled = !_busy && Typed(show: false) is not null;
        var address = MachineAddress.Parse(_address.Text);
        _read.Enabled = !_busy && address is not null;
        _write.Enabled = !_busy && address is not null && _monitor.Options.ControlEnabled;
        _press.Enabled = !_busy && address is { Device: "M", Bit: null } && _monitor.Options.ControlEnabled;
    }

    private async Task TestAsync()
    {
        if (Typed(show: true) is not var (options, profile))
        {
            return;
        }

        await BusyAsync(async () =>
        {
            Say(null, options.UsesMxComponent ? "Connecting to the PLC… (if it does not answer, this waits for the Time out set for the station in the Communication Setup Utility)" : "Testing…");
            var (ok, message) = await _monitor.TestAsync(options, profile, CancellationToken.None);
            if (!IsDisposed)
            {
                Say(ok, message);
            }
        });
    }

    private void Save()
    {
        if (Typed(show: true) is not var (options, profile))
        {
            return;
        }

        if (_access is not null && !MachineAccessPrompt.RequireSettings(this, _access, "Changing the machine link", _console, _audit))
        {
            return;
        }

        var previous = _monitor.Options;
        if (options.ControlEnabled && !previous.ControlEnabled && MessageBox.Show(this,
                "The MACHINE page will be able to operate the machine: its switches, buttons, setting boxes and RESET write to the PLC, "
                + "like the HMI. The write test on this page too.\n\nUse it only when you can see the machine, or know that nobody "
                + "is working on it. Allow it?",
                "Allow operating the machine", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        if (_store.Save(options) is { } problem)
        {
            Say(false, problem);
            return;
        }

        var previousProfile = _monitor.Profile.Id;
        _monitor.Use(options, profile);
        var fields = new List<string>();
        if (previous.Source != options.Source) fields.Add("Source");
        if (previous.LogicalStationNumber != options.LogicalStationNumber) fields.Add("LogicalStationNumber");
        if (previous.ControlEnabled != options.ControlEnabled) fields.Add("ControlEnabled");
        if (previousProfile != profile.Id) fields.Add("ProfileId");
        if (previous.RecipeFollowsProduct != options.RecipeFollowsProduct) fields.Add("RecipeFollowsProduct");
        if (previous.RecipeDetail != options.RecipeDetail) fields.Add("RecipeDetail");
        if (previous.BottleCounter != options.BottleCounter) fields.Add("BottleCounter");
        if (previous.CameraAnswerMilliseconds != options.CameraAnswerMilliseconds) fields.Add("CameraAnswerMilliseconds");
        if (previous.BottleNumber != options.BottleNumber) fields.Add("BottleNumber");
        if (fields.Count > 0 && _console?.Factory is { } factory)
        {
            _audit?.ReportSettingsChanged(factory.Id, "machine", fields);
        }

        var where = options.UsesMxComponent
            ? $"The MACHINE page now reads the PLC through logical station {options.LogicalStationNumber}"
            : "The MACHINE page shows simulated values";
        var recipe = !options.RecipeFollowsProduct ? ""
            : !profile.Items.Any(item => item.Kind == MachineItemKind.Recipe) ? " The profile has no Recipe row, so product changes load no recipe."
            : !options.ControlEnabled ? " Product changes load no recipe while operating is off."
            : $" Product changes offer the recipe in the product detail {options.RecipeDetail}.";
        var trigger = options.BottleCounter.Length == 0 ? ""
            : $" The camera takes one picture per bottle of counter {options.BottleCounter} from the next production start"
              + (options.BottleNumber.Length == 0 ? "." : $"; each Reject first writes the bottle's number to {options.BottleNumber}.");
        Say(true, $"Saved. {where} with \"{profile.Name}\"; {(options.ControlEnabled ? "its buttons can operate the machine." : "it only shows the machine.")}{recipe}{trigger}");
    }

    // --- read / write test (uses the saved connection) -------------------------------------------------------------

    private async Task ReadAsync()
    {
        if (MachineAddress.Parse(_address.Text) is not { } address)
        {
            return;
        }

        await BusyAsync(async () =>
        {
            Probe(null, $"Reading {address.Text}…");
            try
            {
                var text = await _monitor.ReadAddressAsync(address, CancellationToken.None);
                Probe(true, text + (_monitor.IsSimulated ? " (simulated data)" : ""));
            }
            catch (MachineReadException exception)
            {
                Probe(false, exception.Message);
            }
        });
    }

    private async Task WriteAsync(bool press)
    {
        if (MachineAddress.Parse(_address.Text) is not { } address)
        {
            return;
        }

        // Writing any address bypasses the rows' levels: SYSADMIN, like the settings.
        if (_access is not null && !MachineAccessPrompt.RequireSettings(this, _access, "The write test", _console, _audit))
        {
            return;
        }

        MachineCommand? command;
        string? problem;
        if (press)
        {
            (command, problem) = MachineCommand.TestPress(address);
        }
        else if (!long.TryParse(_value.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            Probe(false, "Enter the value to write: a whole number (for an M bit 0 or 1).");
            return;
        }
        else
        {
            (command, problem) = MachineCommand.TestWrite(address, value);
        }

        if (command is null)
        {
            Probe(false, problem ?? "That cannot be written.");
            return;
        }

        var where = _monitor.IsSimulated ? "the simulated values (no machine)" : "the machine's PLC";
        if (MessageBox.Show(this, $"{(press ? $"Press {address.Text}" : $"Write {command.Text}")} to {where}?\n\n"
                + "Do this only when you know what the address does in the PLC program.",
                "Write test", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        await BusyAsync(async () =>
        {
            Probe(null, $"{command.Text} — sending…");
            var result = await _monitor.SendAsync(command, CancellationToken.None);
            if (_console?.Factory is { } factory)
            {
                _audit?.ReportMachineWrite(factory.Id, command.Address, command.Operation, command.Value, result.Ok, _monitor.IsSimulated);
            }

            Probe(result.Ok, result.Message);
        });
    }

    private async Task BusyAsync(Func<Task> work)
    {
        _busy = true;
        UpdateActions();
        try
        {
            await work();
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

    private void Say(bool? ok, string text)
    {
        _result.Text = text;
        _result.ForeColor = ok switch { true => Theme.GoodText, false => Theme.BadText, null => Theme.Ink2 };
    }

    private void Probe(bool? ok, string text)
    {
        if (IsDisposed)
        {
            return;
        }

        _testResult.Text = text;
        _testResult.ForeColor = ok switch { true => Theme.GoodText, false => Theme.BadText, null => Theme.Ink2 };
    }
}
