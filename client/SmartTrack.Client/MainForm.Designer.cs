namespace SmartTrack.Client;

partial class MainForm
{
    private System.ComponentModel.IContainer components = null;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            components?.Dispose();
            _closing.Dispose();
            _factoryMenu.Dispose();
            _moreMenu.Dispose();
            _statusMenu.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }

    #region Windows Form Designer generated code

    // The R2.1 shell (top bar, pages, status rail) is built in code: see MainForm.BuildShell.
    private void InitializeComponent()
    {
        components = new System.ComponentModel.Container();
        logStatusTimer = new System.Windows.Forms.Timer(components);
        statusTimer = new System.Windows.Forms.Timer(components);
        SuspendLayout();
        //
        // logStatusTimer
        //
        logStatusTimer.Enabled = true;
        logStatusTimer.Interval = 2000;
        logStatusTimer.Tick += LogStatusTimer_Tick;
        //
        // statusTimer
        //
        statusTimer.Interval = 1000;
        statusTimer.Tick += StatusTimer_Tick;
        //
        // MainForm
        //
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1366, 768);
        MinimumSize = new Size(900, 560);
        Name = "MainForm";
        StartPosition = FormStartPosition.Manual;
        Text = "Smart Track V2";
        ResumeLayout(false);
    }

    #endregion

    private System.Windows.Forms.Timer logStatusTimer;
    private System.Windows.Forms.Timer statusTimer;
}
