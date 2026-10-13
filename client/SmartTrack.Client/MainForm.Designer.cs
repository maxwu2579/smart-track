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
        }
        base.Dispose(disposing);
    }

    #region Windows Form Designer generated code

    private void InitializeComponent()
    {
        components = new System.ComponentModel.Container();
        titleLabel = new Label();
        layout = new TableLayoutPanel();
        environmentCaptionLabel = new Label();
        environmentValueLabel = new Label();
        apiCaptionLabel = new Label();
        apiValueLabel = new Label();
        statusCaptionLabel = new Label();
        statusValueLabel = new Label();
        referenceCaptionLabel = new Label();
        referenceValueLabel = new Label();
        loggingCaptionLabel = new Label();
        loggingValueLabel = new Label();
        checkButton = new Button();
        fakeScanHost = new Panel();
        logStatusTimer = new System.Windows.Forms.Timer(components);
        layout.SuspendLayout();
        SuspendLayout();
        //
        // titleLabel
        //
        titleLabel.AutoSize = true;
        titleLabel.Font = new Font("Segoe UI", 16F, FontStyle.Bold);
        titleLabel.Location = new Point(20, 16);
        titleLabel.Name = "titleLabel";
        titleLabel.TabIndex = 0;
        titleLabel.Text = "Smart Track V2";
        //
        // layout
        //
        layout.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        layout.ColumnCount = 2;
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130F));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.Controls.Add(environmentCaptionLabel, 0, 0);
        layout.Controls.Add(environmentValueLabel, 1, 0);
        layout.Controls.Add(apiCaptionLabel, 0, 1);
        layout.Controls.Add(apiValueLabel, 1, 1);
        layout.Controls.Add(statusCaptionLabel, 0, 2);
        layout.Controls.Add(statusValueLabel, 1, 2);
        layout.Controls.Add(referenceCaptionLabel, 0, 3);
        layout.Controls.Add(referenceValueLabel, 1, 3);
        layout.Controls.Add(loggingCaptionLabel, 0, 4);
        layout.Controls.Add(loggingValueLabel, 1, 4);
        layout.Location = new Point(24, 68);
        layout.Name = "layout";
        layout.RowCount = 5;
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        layout.Size = new Size(552, 140);
        layout.TabIndex = 1;
        //
        // environmentCaptionLabel
        //
        environmentCaptionLabel.AutoSize = true;
        environmentCaptionLabel.Name = "environmentCaptionLabel";
        environmentCaptionLabel.Text = "Environment:";
        //
        // environmentValueLabel
        //
        environmentValueLabel.AutoSize = true;
        environmentValueLabel.Name = "environmentValueLabel";
        //
        // apiCaptionLabel
        //
        apiCaptionLabel.AutoSize = true;
        apiCaptionLabel.Name = "apiCaptionLabel";
        apiCaptionLabel.Text = "Backend API:";
        //
        // apiValueLabel
        //
        apiValueLabel.AutoSize = true;
        apiValueLabel.Name = "apiValueLabel";
        //
        // statusCaptionLabel
        //
        statusCaptionLabel.AutoSize = true;
        statusCaptionLabel.Name = "statusCaptionLabel";
        statusCaptionLabel.Text = "Backend status:";
        //
        // statusValueLabel
        //
        statusValueLabel.AutoSize = true;
        statusValueLabel.Name = "statusValueLabel";
        statusValueLabel.Text = "Not checked";
        //
        // referenceCaptionLabel
        //
        referenceCaptionLabel.AutoSize = true;
        referenceCaptionLabel.Name = "referenceCaptionLabel";
        referenceCaptionLabel.Text = "Reference:";
        //
        // referenceValueLabel
        //
        referenceValueLabel.AutoSize = true;
        referenceValueLabel.Name = "referenceValueLabel";
        //
        // loggingCaptionLabel
        //
        loggingCaptionLabel.AutoSize = true;
        loggingCaptionLabel.Name = "loggingCaptionLabel";
        loggingCaptionLabel.Text = "Local log:";
        //
        // loggingValueLabel
        //
        loggingValueLabel.AutoSize = true;
        loggingValueLabel.Name = "loggingValueLabel";
        //
        // checkButton
        //
        checkButton.Location = new Point(440, 20);
        checkButton.Name = "checkButton";
        checkButton.Size = new Size(140, 32);
        checkButton.TabIndex = 2;
        checkButton.Text = "Check backend";
        checkButton.UseVisualStyleBackColor = true;
        checkButton.Click += CheckButton_Click;
        //
        // fakeScanHost
        //
        fakeScanHost.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        fakeScanHost.Location = new Point(0, 214);
        fakeScanHost.Name = "fakeScanHost";
        fakeScanHost.Size = new Size(1280, 506);
        fakeScanHost.TabIndex = 3;
        //
        // logStatusTimer
        //
        logStatusTimer.Enabled = true;
        logStatusTimer.Interval = 2000;
        logStatusTimer.Tick += LogStatusTimer_Tick;
        //
        // MainForm
        //
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1280, 720);
        Controls.Add(fakeScanHost);
        Controls.Add(checkButton);
        Controls.Add(layout);
        Controls.Add(titleLabel);
        MinimumSize = new Size(1000, 600);
        Name = "MainForm";
        StartPosition = FormStartPosition.CenterScreen;
        Text = "Smart Track V2";
        layout.ResumeLayout(false);
        layout.PerformLayout();
        ResumeLayout(false);
        PerformLayout();
    }

    #endregion

    private Label titleLabel;
    private TableLayoutPanel layout;
    private Label environmentCaptionLabel;
    private Label environmentValueLabel;
    private Label apiCaptionLabel;
    private Label apiValueLabel;
    private Label statusCaptionLabel;
    private Label statusValueLabel;
    private Label referenceCaptionLabel;
    private Label referenceValueLabel;
    private Label loggingCaptionLabel;
    private Label loggingValueLabel;
    private Button checkButton;
    private Panel fakeScanHost;
    private System.Windows.Forms.Timer logStatusTimer;
}
