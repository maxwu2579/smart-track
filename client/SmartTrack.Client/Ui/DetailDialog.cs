namespace SmartTrack.Client.Ui;

/// <summary>A read-only text dialog in the theme (the details of one scan row). Shows text only; changes nothing.</summary>
internal sealed class DetailDialog : Form
{
    public DetailDialog(string title, string text)
    {
        Text = title;
        BackColor = Theme.Panel;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(720, 460);
        var box = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
            BackColor = Theme.Well, ForeColor = Theme.Ink, Font = Theme.Mono(10f), Text = text, TabStop = false,
        };
        var close = new DarkButton("Close", ButtonKind.Primary) { Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        Controls.Add(box);
        Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;
    }
}
