using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Machine;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Asks for a password when a locked function is used, like the HMI: the row's level (or SYSADMIN for the Machine
/// settings) must be unlocked first. Each unlock and each wrong password is recorded in the Audit log (the level only,
/// never the password).
/// </summary>
internal static class MachineAccessPrompt
{
    /// <summary>True when <paramref name="level"/> is unlocked, after asking for a password if it was not.</summary>
    public static bool Require(IWin32Window owner, MachineAccess access, int level, string what, ProductionConsole? console, AuditReporter? audit)
    {
        if (access.Allows(level))
        {
            access.Touch();
            return true;
        }

        var message = $"{what} needs {MachineLevels.Name(level)} or higher (now: {MachineLevels.Name(access.Level)}).";
        if (!access.Passwords.IsSet(level) && !access.Passwords.Levels().Any(set => set > level))
        {
            MessageBox.Show(owner, $"{message}\n\nNo password is set for {MachineLevels.Name(level)} or higher yet: set one in Settings › "
                + "Machine link (Passwords).", "Locked", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        return Unlock(owner, access, message, console, audit) && access.Allows(level);
    }

    /// <summary>True when the Machine settings may be changed (SYSADMIN, or no SYSADMIN password yet).</summary>
    public static bool RequireSettings(IWin32Window owner, MachineAccess access, string what, ProductionConsole? console, AuditReporter? audit)
    {
        if (access.AllowsSettings)
        {
            access.Touch();
            return true;
        }

        return Unlock(owner, access, $"{what} needs {MachineLevels.Name(MachineLevels.Top)} (now: {MachineLevels.Name(access.Level)}).",
            console, audit) && access.AllowsSettings;
    }

    /// <summary>Asks for a password until it unlocks a level or the operator cancels; true when one was unlocked.</summary>
    public static bool Unlock(IWin32Window owner, MachineAccess access, string message, ProductionConsole? console, AuditReporter? audit)
    {
        var problem = "";
        while (true)
        {
            var typed = Ask(owner, "Enter password", message, problem);
            if (typed is null)
            {
                return false;
            }

            var (level, text) = access.Unlock(typed);
            if (console?.Factory is { } factory)
            {
                audit?.ReportSettingsChanged(factory.Id, "machine", level is { } unlocked ? ["Unlock", MachineLevels.Name(unlocked)] : ["UnlockRefused"]);
            }

            if (level is not null)
            {
                return true;
            }

            problem = text;
        }
    }

    /// <summary>
    /// Sets (or with <paramref name="remove"/> removes) the password of a level, by that level or a higher one (anyone
    /// while SYSADMIN has no password). Null when cancelled, else whether it was done and what to tell the operator.
    /// </summary>
    public static (bool Ok, string Message)? ChangePassword(IWin32Window owner, MachineAccess access, int level, string typed, string again,
        bool remove, ProductionConsole? console, AuditReporter? audit)
    {
        var name = MachineLevels.Name(level);
        if (!remove && typed != again)
        {
            return (false, "The two passwords are not the same.");
        }

        if (!remove && MachinePasswordStore.PasswordProblem(typed) is { } problem)
        {
            return (false, problem);
        }

        if (remove && !access.Passwords.IsSet(level))
        {
            return (false, $"{name} has no password.");
        }

        if (remove && MessageBox.Show(owner, $"Remove the password of {name}? Its rows can then be operated only by a higher level.",
                "Remove password", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return null;
        }

        // By levels: unlocked to this level or a higher one (anyone while SYSADMIN has no password).
        if (access.AllowsPasswordChange(level))
        {
            access.Touch();
        }
        else if (!Unlock(owner, access, $"Changing the password of {name} needs {name} or higher (now: {MachineLevels.Name(access.Level)}).",
                     console, audit) || !access.AllowsPasswordChange(level))
        {
            return access.AllowsPasswordChange(level) ? null : (false, $"Changing the password of {name} needs {name} or higher.");
        }

        var wasProtected = access.SettingsProtected;
        if (access.Passwords.Set(level, remove ? null : typed) is { } failed)
        {
            return (false, failed);
        }

        if (console?.Factory is { } factory)
        {
            audit?.ReportSettingsChanged(factory.Id, "machine", [remove ? "PasswordRemoved" : "PasswordSet", name]);
        }

        // The first SYSADMIN password protects the settings at once: unlocked with it, so the setup can go on.
        if (!remove && level == MachineLevels.Top && !wasProtected)
        {
            access.Unlock(typed);
        }

        return (true, remove ? $"The password of {name} was removed." : $"The password of {name} was set.");
    }

    /// <summary>A password typed in a masked box, or null when cancelled.</summary>
    public static string? Ask(IWin32Window owner, string title, string message, string problem = "", string okText = "Unlock")
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Panel, ForeColor = Theme.Ink, Padding = new Padding(16), ShowInTaskbar = false,
        };
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, BackColor = Theme.Panel };
        var text = new Label { Text = message, AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 10), UseMnemonic = false };
        var box = new TextBox
        {
            Width = 320, BackColor = Theme.Well, ForeColor = Theme.Ink, UseSystemPasswordChar = true, MaxLength = MachinePasswordStore.MaxLength,
        };
        var error = new Label
        {
            Text = problem, AutoSize = true, ForeColor = Theme.BadText, Visible = problem.Length > 0, Margin = new Padding(0, 6, 0, 0),
            UseMnemonic = false,
        };
        var ok = new DarkButton(okText, ButtonKind.Primary) { AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new DarkButton("Cancel", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(text);
        layout.Controls.Add(box);
        layout.Controls.Add(error);
        layout.Controls.Add(PageKit.Buttons(ok, cancel));
        form.Controls.Add(layout);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.Shown += (_, _) => box.Focus();
        return form.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }
}
