using SmartTrack.ClientCore.Api;

namespace SmartTrack.Client.Ui;

/// <summary>Signs in without changing the production context.</summary>
internal sealed class LoginDialog : Form
{
    private readonly AccountsApiClient _accounts;
    private readonly CancellationToken _cancellationToken;
    private readonly TextBox _username = Input();
    private readonly TextBox _password = Input(password: true);
    private readonly Label _error = new() { AutoSize = true, ForeColor = Theme.BadText, Font = Theme.Body(9.5f) };
    private readonly DarkButton _login = new("Log in", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _cancel = new("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly TableLayoutPanel _content = new()
    {
        Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 0, BackColor = Theme.Panel,
        Padding = new Padding(18, 14, 18, 12),
    };
    private bool _busy;

    public LoginDialog(AccountsApiClient accounts, CancellationToken cancellationToken, string? explanation = null)
    {
        _accounts = accounts;
        _cancellationToken = cancellationToken;
        Text = "Log in to Smart Track";
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(520, 240);
        _content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Add(new Label { Text = "Log in to Smart Track", AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Head(13f, FontStyle.Bold) });
        if (!string.IsNullOrEmpty(explanation))
        {
            Add(PageKit.Note(explanation));
        }
        Add(PageKit.Field("Username", _username));
        Add(PageKit.Field("Password", _password));
        Add(_error);
        Add(PageKit.Buttons(_login, _cancel));
        _content.Resize += (_, _) => PageKit.WrapLabels(_content);
        Controls.Add(_content);
        AcceptButton = _login;
        CancelButton = _cancel;
        _login.Click += async (_, _) => await LogInAsync();
    }

    private static TextBox Input(bool password = false) => new()
    {
        BackColor = Theme.Well, ForeColor = Theme.Ink, Font = Theme.Body(10.5f),
        BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = password,
    };

    private void Add(Control control)
    {
        _content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _content.Controls.Add(control, 0, _content.RowCount++);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitHeight();
    }

    private void FitHeight()
    {
        PageKit.WrapLabels(_content);
        ClientSize = new Size(ClientSize.Width, _content.GetPreferredSize(new Size(ClientSize.Width, 0)).Height);
    }

    private async Task LogInAsync()
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        _username.Enabled = _password.Enabled = _login.Enabled = _cancel.Enabled = false;
        try
        {
            var result = await _accounts.LoginAsync(_username.Text, _password.Text, _cancellationToken);
            if (result.Ok)
            {
                _busy = false;
                DialogResult = DialogResult.OK;
                return;
            }
            _error.Text = result.Message;
        }
        catch (OperationCanceledException)
        {
            _error.Text = "The account request could not be completed.";
        }
        catch (Exception)
        {
            // Never expose exception text or entered credentials in the UI or logs.
            _error.Text = "The account request could not be completed.";
        }
        finally
        {
            _password.Clear();
            _busy = false;
            if (!IsDisposed)
            {
                _username.Enabled = _password.Enabled = _login.Enabled = _cancel.Enabled = true;
                FitHeight();
                if (DialogResult != DialogResult.OK)
                {
                    _password.Focus();
                }
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _password.Clear();
        base.OnFormClosed(e);
    }
}
