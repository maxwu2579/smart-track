using System.Text;
using System.Text.RegularExpressions;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>Factory-scoped account administration and scan attribution.</summary>
public sealed class AccountsView : OperatorView
{
    private readonly AdminApiClient _api;
    private readonly ProductionConsole _console;
    private readonly UserSession _session;
    private readonly Label _message = new() { AutoSize = true, ForeColor = Theme.Ink, UseMnemonic = false };
    private readonly Label _editMessage = new() { AutoSize = true, ForeColor = Theme.Ink2, UseMnemonic = false };
    private readonly CheckBox _record = new() { Text = "Record the logged-in operator with each scan", AutoSize = true, ForeColor = Theme.Ink };
    private readonly ListView _users;
    private readonly TextBox _display = new() { Width = 300, BackColor = Theme.Well, ForeColor = Theme.Ink };
    private readonly CheckBox _active = new() { Text = "Active", AutoSize = true, ForeColor = Theme.Ink };
    private readonly CheckBox _export = new() { Text = "Allow History export", AutoSize = true, ForeColor = Theme.Ink };
    private readonly DarkButton _save = new("Save changes", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _reset = new("Reset password…", ButtonKind.Neutral) { AutoSize = true };
    private readonly DarkButton _refresh = new("Refresh", ButtonKind.Neutral) { AutoSize = true };
    private readonly DarkButton _new = new("New account…", ButtonKind.Neutral) { AutoSize = true };
    private Guid? _factory;
    private CurrentUser? _actor;
    private ManagedUser? _selected;
    private long _generation;
    private bool _recordKnown;
    private bool _recordValue;
    private bool _filling;
    private bool _busy;

    public AccountsView(AdminApiClient api, ProductionConsole console, UserSession session)
    {
        _api = api;
        _console = console;
        _session = session;
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        _users = NewList(("Username", 120), ("Display name", 150), ("Role", 120), ("Active", 80), ("History export", 110));
        _users.Dock = DockStyle.None;
        _users.Height = 260;
        _users.Width = 580;
        var left = new PageColumn();
        var scan = left.Add(new Section("Scan records"));
        scan.Add(_record);
        scan.Add(PageKit.Note("When on, History and the standard export show who was logged in for each scan."));
        var list = left.Add(new Section("Accounts"));
        list.Add(_message);
        list.Add(_users);
        list.Add(PageKit.Buttons(_refresh, _new));
        var right = new PageColumn();
        var editor = right.Add(new Section("Selected account"));
        editor.Add(_editMessage);
        editor.Add(PageKit.Field("Display name", _display));
        editor.Add(_active);
        editor.Add(_export);
        editor.Add(PageKit.Buttons(_save, _reset));
        left.Finish();
        right.Finish();
        Controls.Add(new PageSplit(left, right));
        Controls.Add(new PageHeader("Accounts", PageKit.Note("Manage accounts for the selected Factory.")));
        _users.SelectedIndexChanged += (_, _) => SelectUser();
        _record.CheckedChanged += async (_, _) => await GuardedAsync(SetRecordingAsync);
        _refresh.Click += async (_, _) => await GuardedAsync(token => LoadAsync(token));
        _save.Click += async (_, _) => await GuardedAsync(SaveAsync);
        _new.Click += async (_, _) => await GuardedAsync(NewAsync);
        _reset.Click += async (_, _) => await GuardedAsync(ResetAsync);
        _console.Changed += ContextChanged;
        _session.Changed += SessionChanged;
        UseDesignScale();
        RenderNow();
    }

    protected override void OnClosing()
    {
        _console.Changed -= ContextChanged;
        _session.Changed -= SessionChanged;
        _generation++;
    }

    private void ContextChanged(object? sender, EventArgs e) => OnUi(RenderNow);
    private void SessionChanged(object? sender, EventArgs e) => OnUi(() => ChangeContext(force: true));

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated && _api is not null)
        {
            ChangeContext(force: true);
        }
    }

    protected override void RenderNow()
    {
        if (_console is null || _session is null)
        {
            return;
        }
        if (_factory != _console.Factory?.Id || _actor != _session.User)
        {
            ChangeContext(force: false);
            return;
        }
        var available = _factory is not null && Permissions.CanEditConfiguration(_actor) && !_busy;
        var editable = available && _selected is not null
            && (_actor!.Role == UserRole.Super || _selected.Role == UserRole.Operator);
        _record.Enabled = available && _recordKnown;
        _users.Enabled = available;
        _refresh.Enabled = available;
        _new.Enabled = available;
        _display.Enabled = editable;
        _active.Enabled = editable && _selected!.Id != _actor!.Id;
        _export.Visible = _selected?.Role == UserRole.Operator;
        _export.Enabled = editable;
        _save.Enabled = editable;
        _reset.Enabled = editable && _selected!.Id != _actor!.Id;
        _editMessage.Text = _selected is not null && _actor?.Role == UserRole.FactoryAdmin && _selected.Role != UserRole.Operator
            ? "Only operators can be changed here." : "";
    }

    private void ChangeContext(bool force)
    {
        if (_console is null || _session is null)
        {
            return;
        }
        var factory = _console.Factory?.Id;
        var actor = _session.User;
        if (!force && factory == _factory && actor == _actor)
        {
            return;
        }
        _factory = factory;
        _actor = actor;
        _generation++;
        _recordKnown = false;
        _selected = null;
        _filling = true;
        try
        {
            _users.Items.Clear();
            _record.Checked = false;
            _display.Clear();
            _active.Checked = false;
            _export.Checked = false;
        }
        finally
        {
            _filling = false;
        }
        _message.Text = factory is null ? "Select a Factory in the top bar first." : "";
        RenderNow();
        if (Visible && factory is not null && Permissions.CanEditConfiguration(actor))
        {
            _ = GuardedAsync(token => LoadAsync(token));
        }
    }

    private bool Current(long generation, Guid factory, CurrentUser actor) =>
        !IsDisposed && generation == _generation && _console.Factory?.Id == factory && _session.User == actor;

    private async Task LoadAsync(CancellationToken token, Guid? select = null)
    {
        if (_factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        var generation = ++_generation;
        var chosen = select ?? _selected?.Id;
        var usersTask = _api.ListUsersAsync(factory, token);
        var settingTask = _api.GetOperatorRecordingAsync(factory, token);
        var users = await usersTask;
        var setting = await settingTask;
        if (!Current(generation, factory, actor))
        {
            return;
        }
        _filling = true;
        try
        {
            _users.Items.Clear();
            _selected = null;
            if (users.Ok && users.Value is not null)
            {
                foreach (var user in users.Value)
                {
                    var item = new ListViewItem(user.Username) { Tag = user };
                    item.SubItems.Add(user.DisplayName);
                    item.SubItems.Add(RoleName(user.Role));
                    item.SubItems.Add(user.Active ? "Yes" : "No");
                    item.SubItems.Add(user.Role == UserRole.Operator ? (user.CanExportHistory ? "Allowed" : "No") : "—");
                    _users.Items.Add(item);
                    if (user.Id == chosen)
                    {
                        item.Selected = true;
                    }
                }
            }
            _recordKnown = setting.Ok;
            if (setting.Ok)
            {
                _recordValue = setting.Value;
                _record.Checked = _recordValue;
            }
            _message.Text = !users.Ok ? users.Message : !setting.Ok ? setting.Message : "";
        }
        finally
        {
            _filling = false;
        }
        SelectUser();
        RenderNow();
    }

    private static string RoleName(UserRole role) => role switch
    {
        UserRole.Super => "Super",
        UserRole.FactoryAdmin => "Factory admin",
        _ => "Operator",
    };

    private void SelectUser()
    {
        if (_filling)
        {
            return;
        }
        _selected = _users.SelectedItems.Count == 0 ? null : _users.SelectedItems[0].Tag as ManagedUser;
        _display.Text = _selected?.DisplayName ?? "";
        _active.Checked = _selected?.Active ?? false;
        _export.Checked = _selected?.CanExportHistory ?? false;
        RenderNow();
    }

    private async Task SetRecordingAsync(CancellationToken token)
    {
        if (_filling || _busy || !_recordKnown || _factory is not { } factory || _actor is not { } actor)
        {
            return;
        }
        var generation = _generation;
        var requested = _record.Checked;
        _busy = true;
        RenderNow();
        try
        {
            var result = await _api.SetOperatorRecordingAsync(factory, requested, token);
            if (!Current(generation, factory, actor))
            {
                return;
            }
            _filling = true;
            try
            {
                if (result.Ok)
                {
                    _recordValue = result.Value;
                }
                _record.Checked = _recordValue;
                _message.Text = result.Ok ? "" : result.Message;
            }
            finally
            {
                _filling = false;
            }
        }
        finally
        {
            _busy = false;
            RenderNow();
        }
    }

    private async Task SaveAsync(CancellationToken token)
    {
        if (_busy || _selected is not { } selected || _factory is not { } factory || _actor is not { } actor
            || !Permissions.CanEditConfiguration(actor) || (actor.Role != UserRole.Super && selected.Role != UserRole.Operator))
        {
            return;
        }
        var display = _display.Text == selected.DisplayName ? null : _display.Text;
        bool? active = _active.Checked == selected.Active || selected.Id == actor.Id ? null : _active.Checked;
        bool? export = selected.Role != UserRole.Operator || _export.Checked == selected.CanExportHistory ? null : _export.Checked;
        if (display is null && active is null && export is null)
        {
            return;
        }
        var generation = _generation;
        _busy = true;
        RenderNow();
        try
        {
            var result = await _api.UpdateUserAsync(selected.Id, selected.VersionNumber, display, active, export, token);
            if (!Current(generation, factory, actor))
            {
                return;
            }
            if (result.Ok || result.ErrorCode == "stale_version")
            {
                await LoadAsync(token, selected.Id);
                if (_console.Factory?.Id == factory && _session.User == actor && !IsDisposed)
                {
                    if (!result.Ok)
                    {
                        _message.Text = result.Message;
                    }
                    else if (_message.Text.Length == 0)
                    {
                        _message.Text = "Account saved.";
                    }
                }
            }
            else
            {
                _message.Text = result.Message;
            }
        }
        finally
        {
            _busy = false;
            RenderNow();
        }
    }

    private async Task NewAsync(CancellationToken token)
    {
        if (_busy || _factory is not { } factory || _actor is not { } actor || !Permissions.CanEditConfiguration(actor))
        {
            return;
        }
        var generation = _generation;
        using var dialog = new NewAccountDialog(_api, factory, actor.Role, () => Current(generation, factory, actor), token);
        if (dialog.ShowDialog(this) == DialogResult.OK && Current(generation, factory, actor))
        {
            await LoadAsync(token, dialog.CreatedId);
        }
    }

    private async Task ResetAsync(CancellationToken token)
    {
        if (_busy || _selected is not { } selected || _factory is not { } factory || _actor is not { } actor
            || selected.Id == actor.Id || (actor.Role != UserRole.Super && selected.Role != UserRole.Operator))
        {
            return;
        }
        var generation = _generation;
        using var dialog = new ResetAccountPasswordDialog(_api, selected.Id, () => Current(generation, factory, actor), token);
        if (dialog.ShowDialog(this) == DialogResult.OK && Current(generation, factory, actor))
        {
            _message.Text = "Password reset.";
        }
        await Task.CompletedTask;
    }
}


/// <summary>Shared dialog styling and non-secret validation feedback.</summary>
internal abstract class AccountDialog : Form
{
    protected readonly Label Error = new() { AutoSize = true, ForeColor = Theme.BadText, Font = Theme.Body(9.5f) };
    protected readonly TextBox Password = Input(password: true);
    protected readonly TextBox Confirm = Input(password: true);
    protected readonly DarkButton Submit = new("Save", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _cancel = new("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly TableLayoutPanel _content = new()
    {
        Dock = DockStyle.Fill,
        ColumnCount = 1,
        RowCount = 0,
        BackColor = Theme.Panel,
        Padding = new Padding(18, 14, 18, 12),
    };
    protected bool Busy;

    protected AccountDialog(string title)
    {
        Text = title;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(520, 300);
        _content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Add(new Label { Text = title, AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Head(13f, FontStyle.Bold) });
        _content.Resize += (_, _) => PageKit.WrapLabels(_content);
        Controls.Add(_content);
        AcceptButton = Submit;
        CancelButton = _cancel;
    }

    protected static TextBox Input(bool password = false) => new()
    {
        BackColor = Theme.Well,
        ForeColor = Theme.Ink,
        Font = Theme.Body(10.5f),
        BorderStyle = BorderStyle.FixedSingle,
        UseSystemPasswordChar = password,
    };

    protected void Add(Control control)
    {
        _content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _content.Controls.Add(control, 0, _content.RowCount++);
    }

    protected void Finish()
    {
        Add(PageKit.Field("Password", Password));
        Add(PageKit.Field("Confirm password", Confirm));
        Add(Error);
        Add(PageKit.Buttons(Submit, _cancel));
    }

    protected bool ValidPasswords()
    {
        var value = Password.Text;
        var count = value.EnumerateRunes().Count();
        if (count < 8 || count > 128 || string.IsNullOrWhiteSpace(value))
        {
            Error.Text = "Password must be 8–128 characters and not all whitespace.";
            return false;
        }
        if (value != Confirm.Text)
        {
            Error.Text = "The passwords do not match.";
            return false;
        }
        return true;
    }

    protected void SetBusy(bool busy)
    {
        Busy = busy;
        Submit.Enabled = !busy;
        _cancel.Enabled = !busy;
    }

    protected void ClearPasswords()
    {
        Password.Clear();
        Confirm.Clear();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        PageKit.WrapLabels(_content);
        ClientSize = new Size(ClientSize.Width, _content.GetPreferredSize(new Size(ClientSize.Width, 0)).Height);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (Busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        ClearPasswords();
        base.OnFormClosed(e);
    }
}

internal sealed class NewAccountDialog : AccountDialog
{
    private static readonly Regex UsernamePattern = new(@"\A[A-Za-z][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private readonly AdminApiClient _api;
    private readonly Guid _factory;
    private readonly Func<bool> _current;
    private readonly CancellationToken _token;
    private readonly TextBox _username = Input();
    private readonly TextBox _display = Input();
    private readonly ComboBox _role = new DarkCombo { Width = 220, BackColor = Theme.Well, ForeColor = Theme.Ink };
    private readonly CheckBox _export = new() { Text = "Allow History export", AutoSize = true, ForeColor = Theme.Ink };
    public Guid? CreatedId { get; private set; }

    public NewAccountDialog(AdminApiClient api, Guid factory, UserRole actorRole, Func<bool> current, CancellationToken token)
        : base("New account")
    {
        _api = api;
        _factory = factory;
        _current = current;
        _token = token;
        _role.Items.Add("Operator");
        if (actorRole == UserRole.Super)
        {
            _role.Items.Add("Factory admin");
        }
        _role.SelectedIndex = 0;
        _role.SelectedIndexChanged += (_, _) => _export.Visible = _role.SelectedIndex == 0;
        Add(PageKit.Field("Username", _username));
        Add(PageKit.Field("Display name", _display));
        Add(PageKit.Field("Role", _role));
        Add(_export);
        Finish();
        Submit.Click += async (_, _) => await SaveAsync();
    }

    private async Task SaveAsync()
    {
        if (Busy)
        {
            return;
        }
        if (!UsernamePattern.IsMatch(_username.Text))
        {
            Error.Text = "Username must start with a letter and use only letters, digits, _ . or -.";
            return;
        }
        var display = _display.Text;
        if (display.EnumerateRunes().Count() is < 1 or > 64 || string.IsNullOrWhiteSpace(display)
            || display.Any(c => c < 32 || c == 127))
        {
            Error.Text = "Display name must be 1–64 characters without controls.";
            return;
        }
        if (!ValidPasswords())
        {
            return;
        }
        if (!_current())
        {
            Error.Text = "The Factory or signed-in user changed. Close and try again.";
            ClearPasswords();
            return;
        }
        SetBusy(true);
        try
        {
            var role = _role.SelectedIndex == 0 ? UserRole.Operator : UserRole.FactoryAdmin;
            var result = await _api.CreateUserAsync(_factory, _username.Text, display, role, Password.Text,
                role == UserRole.Operator && _export.Checked, _token);
            if (!_current())
            {
                Error.Text = "The Factory or signed-in user changed. Close and refresh.";
            }
            else if (result.Ok && result.Value is not null)
            {
                CreatedId = result.Value.Id;
                SetBusy(false);
                DialogResult = DialogResult.OK;
            }
            else
            {
                Error.Text = result.Message;
            }
        }
        catch (Exception)
        {
            Error.Text = "The account request could not be completed.";
        }
        finally
        {
            ClearPasswords();
            SetBusy(false);
        }
    }
}

internal sealed class ResetAccountPasswordDialog : AccountDialog
{
    private readonly AdminApiClient _api;
    private readonly Guid _user;
    private readonly Func<bool> _current;
    private readonly CancellationToken _token;

    public ResetAccountPasswordDialog(AdminApiClient api, Guid user, Func<bool> current, CancellationToken token)
        : base("Reset password")
    {
        _api = api;
        _user = user;
        _current = current;
        _token = token;
        Finish();
        Submit.Click += async (_, _) => await SaveAsync();
    }

    private async Task SaveAsync()
    {
        if (Busy || !ValidPasswords())
        {
            return;
        }
        if (!_current())
        {
            Error.Text = "The Factory or signed-in user changed. Close and try again.";
            ClearPasswords();
            return;
        }
        SetBusy(true);
        try
        {
            var result = await _api.ResetPasswordAsync(_user, Password.Text, _token);
            if (!_current())
            {
                Error.Text = "The Factory or signed-in user changed. Close and refresh.";
            }
            else if (result.Ok)
            {
                SetBusy(false);
                DialogResult = DialogResult.OK;
            }
            else
            {
                Error.Text = result.Message;
            }
        }
        catch (Exception)
        {
            Error.Text = "The account request could not be completed.";
        }
        finally
        {
            ClearPasswords();
            SetBusy(false);
        }
    }
}
