using SmartTrack.ClientCore.Api;

namespace SmartTrack.Client.Ui;

/// <summary>Changes the signed-in user's password without changing production.</summary>
internal sealed class ChangePasswordDialog : Form
{
    private readonly AccountsApiClient _accounts;
    private readonly CancellationToken _cancellationToken;
    private readonly TextBox _current = Input();
    private readonly TextBox _new = Input();
    private readonly TextBox _confirm = Input();
    private readonly Label _error = new() { AutoSize = true, ForeColor = Theme.BadText, Font = Theme.Body(9.5f) };
    private readonly DarkButton _save = new("Change password", ButtonKind.Primary) { AutoSize = true };
    private readonly DarkButton _cancel = new("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly TableLayoutPanel _content = new()
    {
        Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 0, BackColor = Theme.Panel,
        Padding = new Padding(18, 14, 18, 12),
    };
    private bool _busy;

    public ChangePasswordDialog(AccountsApiClient accounts, CancellationToken cancellationToken)
    {
        _accounts = accounts;
        _cancellationToken = cancellationToken;
        Text = "Change password";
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
        Add(PageKit.Field("Current password", _current));
        Add(PageKit.Field("New password", _new));
        Add(PageKit.Field("Confirm new password", _confirm));
        Add(_error);
        Add(PageKit.Buttons(_save, _cancel));
        _content.Resize += (_, _) => PageKit.WrapLabels(_content);
        Controls.Add(_content);
        AcceptButton = _save;
        CancelButton = _cancel;
        _save.Click += async (_, _) => await SaveAsync();
    }

    private static TextBox Input() => new()
    {
        BackColor = Theme.Well, ForeColor = Theme.Ink, Font = Theme.Body(10.5f),
        BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = true,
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

    private async Task SaveAsync()
    {
        if (_busy)
        {
            return;
        }
        if (_new.Text != _confirm.Text)
        {
            _error.Text = "The new passwords do not match.";
            FitHeight();
            return;
        }
        if (_new.TextLength is < 8 or > 128)
        {
            _error.Text = "The new password must be 8–128 characters.";
            FitHeight();
            return;
        }
        _busy = true;
        _current.Enabled = _new.Enabled = _confirm.Enabled = _save.Enabled = _cancel.Enabled = false;
        try
        {
            var result = await _accounts.ChangePasswordAsync(_current.Text, _new.Text, _cancellationToken);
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
            _current.Clear();
            _new.Clear();
            _confirm.Clear();
            _busy = false;
            if (!IsDisposed)
            {
                _current.Enabled = _new.Enabled = _confirm.Enabled = _save.Enabled = _cancel.Enabled = true;
                FitHeight();
                if (DialogResult != DialogResult.OK)
                {
                    _current.Focus();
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
        _current.Clear();
        _new.Clear();
        _confirm.Clear();
        base.OnFormClosed(e);
    }
}
