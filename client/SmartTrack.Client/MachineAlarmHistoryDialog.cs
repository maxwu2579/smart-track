using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Machine;

namespace SmartTrack.Client;

/// <summary>
/// The Machine page's alarm history, like the HMI's alarm history screen: each alarm with when it came on and went off
/// (red while still on), newest first, and Export… to a CSV file for Excel. It follows new alarms while open.
/// </summary>
internal sealed class MachineAlarmHistoryDialog : Form
{
    private readonly MachineAlarmHistory _history;
    private readonly ListView _list = new()
    {
        View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, MultiSelect = false, Dock = DockStyle.Fill,
    };
    private readonly Label _count = new() { AutoSize = true, ForeColor = Theme.Ink2, UseMnemonic = false, Margin = new Padding(0, 8, 0, 4) };

    private MachineAlarmHistoryDialog(MachineAlarmHistory history, bool simulated)
    {
        _history = history;
        Text = "Alarm history";
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        Font = Theme.Body(10f);
        Padding = new Padding(16);
        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(screen.Width - 80, PageKit.Px(this, 1100)), Math.Min(screen.Height - 80, PageKit.Px(this, 720)));

        PageKit.Darken(_list);
        _list.Columns.Add("ON", PageKit.Px(this, 170));
        _list.Columns.Add("OFF", PageKit.Px(this, 170));
        _list.Columns.Add("DURATION", PageKit.Px(this, 120));
        _list.Columns.Add("ADDRESS", PageKit.Px(this, 90));
        _list.Columns.Add("ALARM", PageKit.Px(this, 300));

        var note = new Label
        {
            AutoSize = true, ForeColor = Theme.Ink3, UseMnemonic = false, Dock = DockStyle.Top, MaximumSize = new Size(Size.Width - PageKit.Px(this, 60), 0),
            Text = (simulated ? "SIMULATED DATA: nothing is recorded until the Machine page reads the real machine (Settings › Machine link).\n" : "")
                + $"Recorded by Smart Track while it runs (every {MachineAlarmWatch.Interval.TotalSeconds:0} s, also when the Machine page is "
                + $"not shown), the newest {MachineAlarmHistory.MaxEntries}. Times: {SiteTime.Label}. An alarm on while Smart Track was closed "
                + "shows the time Smart Track saw it.",
        };
        var export = new DarkButton("Export…", ButtonKind.Neutral) { AutoSize = true };
        var close = new DarkButton("Close", ButtonKind.Neutral) { AutoSize = true, DialogResult = DialogResult.Cancel };
        export.Click += (_, _) => Export();
        var buttons = PageKit.Buttons(export, close);
        buttons.Dock = DockStyle.Bottom;
        _count.Dock = DockStyle.Top;
        Controls.Add(_list);
        Controls.Add(_count);
        Controls.Add(note);
        Controls.Add(buttons);
        CancelButton = close;
        Fill();
        history.Changed += HistoryChanged;
    }

    public static void Show(IWin32Window owner, MachineAlarmHistory history, bool simulated)
    {
        using var dialog = new MachineAlarmHistoryDialog(history, simulated);
        dialog.ShowDialog(owner);
    }

    private void HistoryChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(Fill);
        }
    }

    private void Fill()
    {
        var entries = _history.Entries();
        var now = DateTimeOffset.UtcNow;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var entry in entries)
        {
            var item = new ListViewItem(SiteTime.Text(entry.Start, "yyyy-MM-dd HH:mm:ss"));
            item.SubItems.Add(entry.End is { } end ? SiteTime.Text(end, "yyyy-MM-dd HH:mm:ss") : "STILL ON");
            item.SubItems.Add(MachineAlarmHistory.Duration((entry.End ?? now) - entry.Start) + (entry.End is null ? " so far" : ""));
            item.SubItems.Add(entry.Address);
            item.SubItems.Add(entry.Name);
            if (entry.End is null)
            {
                item.ForeColor = Theme.BadText;
            }

            _list.Items.Add(item);
        }

        _list.EndUpdate();
        var on = entries.Count(entry => entry.End is null);
        _count.Text = entries.Count == 0 ? "No alarm recorded yet."
            : $"{entries.Count} alarm{(entries.Count == 1 ? "" : "s")} recorded" + (on > 0 ? $", {on} still on." : ".");
    }

    private void Export()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "CSV for Excel (*.csv)|*.csv", FileName = $"Alarm history {SiteTime.Text(DateTimeOffset.UtcNow, "yyyy-MM-dd HHmm")}.csv",
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, MachineAlarmHistory.Csv(_history.Entries()), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _count.Text = $"Exported to {dialog.FileName}.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"The file could not be written: {exception.Message}", "Export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _history.Changed -= HistoryChanged;
        }

        base.Dispose(disposing);
    }
}
