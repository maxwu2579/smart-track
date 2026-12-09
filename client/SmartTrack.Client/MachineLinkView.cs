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
    private const string SimulatedChoice = "Simulated — invented values, no machine connected";
    private const string MxChoice = "MX Component — the machine's PLC";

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
        Text = "Allow operating the machine from the MACHINE page", UseMnemonic = false,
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
        Text = "When the product changes on the CONSOLE, offer to load its machine recipe", UseMnemonic = false,
    };
    private readonly TextBox _recipeDetail = NewBox();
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
        var link = left.Add(new Section("Data source of the Machine page"));
        link.Add(_current);
        link.Add(PageKit.Field("Source", _source));
        link.Add(PageKit.Field("MX Component logical station", _station));
        link.Add(_mxStatus);
        link.Add(PageKit.Field("Machine profile (what the page shows; edit profiles in Settings › Machine profiles)", _profile));
        link.Add(_control);
        link.Add(PageKit.Note("Off: the MACHINE page only shows the machine. On: its switches, buttons, setting boxes and RESET write to the "
            + "PLC, like the HMI, and so does the write test below. Each write is recorded in the Audit log."));
        link.Add(_recipeFollows);
        link.Add(PageKit.Field("Product detail with the recipe number (PROFILES page)", _recipeDetail));
        link.Add(PageKit.Note("Give each product a detail with this name on the PROFILES page, holding its machine recipe number (like 3). "
            + "When the operator changes the product, Smart Track asks, then writes the number to the profile's Recipe row (FUKA: D251, "
            + "then M231) and the machine loads that recipe from its HMI. Needs operating allowed."));
        link.Add(PageKit.Buttons(_test, _save)).WrapContents = false;
        link.Add(_result);
        link.Add(PageKit.Note("Test connection only reads."));

        // The page's layout is changed here, not on the MACHINE page itself: that page is the one customers see.
        var page = left.Add(new Section("Layout of the MACHINE page"));
        page.Add(PageKit.Note("Opens the MACHINE page as the editor of the profile in use: tabs, panels, buttons, boxes and lamps are "
            + "added, moved, changed or deleted there, then SAVE or CANCEL. Nothing is written to the PLC while editing. Needs SYSADMIN."));
        page.Add(PageKit.Buttons(_editPage)).WrapContents = false;
        _editPage.Click += (_, _) => EditPageRequested?.Invoke(this, EventArgs.Empty);

        var probe = left.Add(new Section("Read / write test"));
        probe.Add(PageKit.Note("Read any address with the saved connection: D100 (register), D100.3 (bit 3 of D100), M12, X10, Y5. "
            + "Write a number to a D register or 0 / 1 to an M bit, or Press an M bit (1, held 0.3 s, then 0). Writing needs "
            + "operating allowed (saved above)."));
        probe.Add(PageKit.Field("Address", _address));
        probe.Add(PageKit.Field("Value to write (for Write)", _value));
        probe.Add(PageKit.Buttons(_read, _write, _press)).WrapContents = false;
        probe.Add(_testResult);
        left.Finish();

        var right = new PageColumn();
        if (lockWatch is not null)
        {
            var licence = right.Add(new Section("Licence (machine lock date)"));
            licence.Add(_lockState);
            licence.Add(_lockDetail);
            licence.Add(PageKit.Note($"Machine ID of this computer: {lockWatch.MachineId ?? "(not available)"}. The supplier makes a code for it "
                + "(until a day, or permanent). While the code runs, the PLC's lock date D240 is the year after its last day; after the last day, "
                + "or when the PLC clock is set back, Smart Track sets D240 to this year and the PLC stops the machine (Machine Error) until a "
                + "newer code is entered. The MACHINE page shows a reminder 30 days before. D240 to D242 cannot be written anywhere else."));
            licence.Add(PageKit.Buttons(_licence)).WrapContents = false;
            _licence.Click += (_, _) => MachineLockDialog.Open(FindForm() ?? (IWin32Window)this, lockWatch);
            lockWatch.Changed += LockChanged;
            ShowLock();
        }

        if (access is not null)
        {
            var passwords = right.Add(new Section("Passwords (levels as on the HMI)"));
            passwords.Add(_passwordState);
            passwords.Add(PageKit.Note("Like the HMI's Password screen: each row of the MACHINE page needs a level (the page's editor shows "
                + "it); a row above the logged-in level asks for a password. USER1 needs none. One password per level: LOGIN on the MACHINE "
                + "page with it gives that level and the ones below. Logged out after 30 minutes without an operation, or with LOGOUT. The "
                + "passwords of levels 1 to 5 are set here, each by its level or a higher one (a SUPERVISOR changes the SUPERVISOR, USER3 "
                + "and USER2 passwords). The highest password is fixed: this page, Machine profiles and editing the MACHINE page need it. "
                + "Forgotten passwords of levels 1 to 5: the highest password changes them."));
            for (var level = MachineLevels.Lowest + 1; level <= MachineLevels.Changeable; level++)
            {
                _passwordLevel.Items.Add($"{level} {MachineLevels.Name(level)}");
            }

            _passwordLevel.DropDownStyle = ComboBoxStyle.DropDownList;
            _passwordLevel.SelectedIndex = MachineLevels.Changeable - 1;
            _password.UseSystemPasswordChar = _passwordAgain.UseSystemPasswordChar = true;
            _password.MaxLength = _passwordAgain.MaxLength = MachinePasswordStore.MaxLength;
            passwords.Add(PageKit.Field("Level", _passwordLevel));
            passwords.Add(PageKit.Field($"New password ({MachinePasswordStore.MinLength} to {MachinePasswordStore.MaxLength} characters)", _password));
            passwords.Add(PageKit.Field("New password again", _passwordAgain));
            passwords.Add(PageKit.Buttons(_setPassword, _removePassword, _lock)).WrapContents = false;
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

        var steps = right.Add(new Section("How to connect at the machine"));
        steps.Add(PageKit.Note("1. Connect this PC with a network cable to the machine's network (the switch of the PLC and the HMI)."));
        steps.Add(PageKit.Note("2. In MX Component's Communication Setup Utility, add a logical station for the PLC (Ethernet, the PLC's IP address) and test it there."));
        steps.Add(PageKit.Note("3. Choose MX Component here, enter that station number and the machine's profile, press Test connection, then Save and use."));
        steps.Add(PageKit.Note("4. Open the MACHINE page and compare it with the HMI."));
        var profileHelp = right.Add(new Section("Another kind of machine"));
        profileHelp.Add(PageKit.Note("Each machine has its own addresses. In Settings › Machine profiles, copy a profile or import one from "
            + "Excel, list the machine's values, settings, switches, buttons, alarms and lamps with their PLC addresses, save it, "
            + "then choose it here. Use the read test to find out which address holds what."));
        right.Finish();
        Controls.Add(new PageSplit(left, right, 520));
        Controls.Add(new PageHeader("Machine link", PageKit.Note("Where the MACHINE page reads the machine's values from, and which profile it shows.")));

        _source.SelectedIndexChanged += (_, _) => UpdateActions();
        _control.CheckedChanged += (_, _) => UpdateActions();
        _recipeFollows.CheckedChanged += (_, _) => UpdateActions();
        _recipeDetail.TextChanged += (_, _) => UpdateActions();
        _station.TextChanged += (_, _) => UpdateActions();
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
        _passwordState.Text = $"Logged in now: {MachineLevels.Name(_access.Level)}. Passwords set: "
            + (set.Count == 0 ? "none (only USER1 rows can be operated)." : string.Join(", ", set.Select(MachineLevels.Name)) + ".")
            + (_access.SettingsProtected ? "" : " SYSADMIN has no password: these settings are open to everyone.");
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
        _current.Text = $"In use: {_monitor.Source} · {_monitor.Profile.Name}"
            + (_monitor.Options.ControlEnabled ? " · operating the machine allowed" : " · view only");
        _current.ForeColor = _monitor.IsSimulated ? Theme.WarnText : Theme.GoodText;
        var unavailable = MxComponentMachineReader.Unavailable();
        _mxStatus.Text = unavailable ?? $"MX Component is installed on this PC ({(Environment.Is64BitProcess ? "64" : "32")}-bit control).";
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

        return (new MachineOptions
        {
            Source = source, LogicalStationNumber = station, RefreshMilliseconds = _monitor.Options.RefreshMilliseconds,
            ControlEnabled = _control.Checked, ProfileId = profile.Id, RecipeFollowsProduct = _recipeFollows.Checked, RecipeDetail = detail,
        }, profile);
    }

    private void UpdateActions()
    {
        _station.Enabled = !_busy && _source.SelectedIndex == 1;
        _source.Enabled = _profile.Enabled = _control.Enabled = _recipeFollows.Enabled = !_busy;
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
        Say(true, $"Saved. {where} with \"{profile.Name}\"; {(options.ControlEnabled ? "its buttons can operate the machine." : "it only shows the machine.")}{recipe}");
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
