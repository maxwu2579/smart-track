using System.Globalization;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.Client;

/// <summary>
/// The licence (machine lock): its state, this computer's Machine ID for the supplier, and where the supplier's code is
/// pasted. Opened from the reminder or lock bar of the MACHINE page and from Settings › Machine link.
/// </summary>
internal sealed class MachineLockDialog : Form
{
    private readonly MachineLockWatch _watch;
    private readonly Label _state = new() { AutoSize = true, Font = Theme.Body(14f, FontStyle.Bold), UseMnemonic = false, Margin = new Padding(0, 0, 0, 4) };
    private readonly Label _detail = new() { AutoSize = true, ForeColor = Theme.Ink2, UseMnemonic = false, Margin = new Padding(0, 0, 0, 12) };
    private readonly TextBox _code = new()
    {
        Multiline = true, AcceptsReturn = false, ScrollBars = ScrollBars.Vertical, BackColor = Theme.Hex(0xFDE68A), ForeColor = Color.Black,
        Font = Theme.Mono(10.5f), Margin = new Padding(0, 4, 0, 4), MaxLength = 400,
    };
    private readonly Label _result = new() { AutoSize = true, Font = Theme.Body(10f, FontStyle.Bold), UseMnemonic = false };

    private MachineLockDialog(MachineLockWatch watch)
    {
        _watch = watch;
        Text = "Licence";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        Padding = new Padding(20);
        ShowInTaskbar = false;
        Font = Theme.Body(10f);

        var width = Theme.Touch(this, 640);
        _state.MaximumSize = _detail.MaximumSize = _result.MaximumSize = new Size(width, 0);
        _code.Size = new Size(width, Theme.Touch(this, 84));
        var id = new Label
        {
            AutoSize = true, Font = Theme.Mono(16f, FontStyle.Bold), ForeColor = Theme.InfoText, UseMnemonic = false,
            Text = watch.MachineId ?? "(not available)", Margin = new Padding(0, 0, 12, 0),
        };
        var copy = new DarkButton("COPY ID", ButtonKind.Neutral) { AutoSize = true, Enabled = watch.MachineId is not null };
        copy.Click += (_, _) =>
        {
            Clipboard.SetText(watch.MachineId!);
            Say(true, "The Machine ID was copied. Paste it into your message to the supplier.");
        };
        var idRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Panel, Margin = new Padding(0, 0, 0, 12) };
        idRow.Controls.Add(id);
        idRow.Controls.Add(copy);

        var enter = new DarkButton("ENTER CODE", ButtonKind.Primary) { AutoSize = true };
        var close = new DarkButton("CLOSE", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        enter.Click += (_, _) => EnterCode();

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, BackColor = Theme.Panel };
        layout.Controls.Add(_state);
        layout.Controls.Add(_detail);
        layout.Controls.Add(Caption("MACHINE ID OF THIS COMPUTER"));
        layout.Controls.Add(idRow);
        layout.Controls.Add(Caption("CODE FROM YOUR SUPPLIER (starts with STML)"));
        layout.Controls.Add(_code);
        layout.Controls.Add(_result);
        layout.Controls.Add(PageKit.Buttons(enter, close));
        Controls.Add(layout);
        CancelButton = close;
        ShowStatus(watch.Status);
        watch.Changed += WatchChanged;
        FormClosed += (_, _) => watch.Changed -= WatchChanged;
        Shown += (_, _) => _code.Focus();
    }

    public static void Open(IWin32Window owner, MachineLockWatch watch)
    {
        using var dialog = new MachineLockDialog(watch);
        dialog.ShowDialog(owner);
    }

    /// <summary>The colour of a status: red locked, amber reminder, green running, grey not known.</summary>
    public static Color Colour(MachineLockStatus status) => status.Locked ? Theme.BadText
        : status.State == MachineLockState.Reminder ? Theme.WarnText
        : status.State is MachineLockState.Ok or MachineLockState.Permanent ? Theme.GoodText
        : Theme.Ink2;

    /// <summary>One line for a status: the reminder or lock text, otherwise what holds.</summary>
    public static string Headline(MachineLockStatus status) => status.Message.Length > 0 ? status.Message : status.State switch
    {
        MachineLockState.Ok => "Licence valid.",
        MachineLockState.Permanent => "Licence valid, no end date.",
        MachineLockState.Off => "No licence code on this computer.",
        _ => "Licence not checked yet.",
    };

    public static string Details(MachineLockStatus status) =>
        status.Detail + (status.PlcDate is { } date ? $" PLC clock: {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}." : "");

    private void WatchChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated && !IsDisposed)
        {
            BeginInvoke(() => ShowStatus(_watch.Status));
        }
    }

    private void ShowStatus(MachineLockStatus status)
    {
        _state.Text = Headline(status);
        _state.ForeColor = Colour(status);
        _detail.Text = Details(status);
    }

    private void EnterCode()
    {
        var problem = _watch.Enter(_code.Text);
        if (problem is not null)
        {
            Say(false, problem);
            return;
        }

        _code.Clear();
        Say(true, $"Code accepted: {_watch.Code?.Describe()}. With the PLC connected the machine lock is set within a few seconds.");
    }

    private void Say(bool ok, string message)
    {
        _result.Text = message;
        _result.ForeColor = ok ? Theme.GoodText : Theme.BadText;
    }

    private static Label Caption(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Theme.Ink3, Font = Theme.Body(9f, FontStyle.Bold), UseMnemonic = false, Margin = new Padding(0, 4, 0, 2),
    };
}
