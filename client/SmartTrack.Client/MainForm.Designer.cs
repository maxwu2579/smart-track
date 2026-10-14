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
        header = new TableLayoutPanel();
        titleLabel = new Label();
        statusValueLabel = new Label();
        checkButton = new Button();
        infoLabel = new Label();
        bannerLabel = new Label();
        contextBar = new FlowLayoutPanel();
        factoryCaptionLabel = new Label();
        factoryBox = new ComboBox();
        reloadButton = new Button();
        contextHintLabel = new Label();
        tabs = new TabControl();
        consolePage = new TabPage();
        profilesPage = new TabPage();
        batchesPage = new TabPage();
        logStatusTimer = new System.Windows.Forms.Timer(components);
        statusTimer = new System.Windows.Forms.Timer(components);
        header.SuspendLayout();
        contextBar.SuspendLayout();
        tabs.SuspendLayout();
        SuspendLayout();
        //
        // header
        //
        header.AutoSize = true;
        header.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        header.ColumnCount = 3;
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(titleLabel, 0, 0);
        header.Controls.Add(statusValueLabel, 1, 0);
        header.Controls.Add(checkButton, 2, 0);
        header.Controls.Add(infoLabel, 0, 1);
        header.Dock = DockStyle.Top;
        header.Name = "header";
        header.Padding = new Padding(8, 4, 8, 2);
        header.RowCount = 2;
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.SetColumnSpan(infoLabel, 3);
        header.TabIndex = 0;
        //
        // titleLabel
        //
        titleLabel.AutoSize = true;
        titleLabel.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
        titleLabel.Margin = new Padding(3, 4, 16, 0);
        titleLabel.Name = "titleLabel";
        titleLabel.Text = "Smart Track V2";
        //
        // statusValueLabel
        //
        statusValueLabel.AutoSize = true;
        statusValueLabel.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        statusValueLabel.Margin = new Padding(3, 9, 3, 0);
        statusValueLabel.Name = "statusValueLabel";
        statusValueLabel.Text = "Backend: UNKNOWN - not contacted yet";
        //
        // checkButton
        //
        checkButton.Name = "checkButton";
        checkButton.Size = new Size(120, 28);
        checkButton.TabIndex = 1;
        checkButton.Text = "Check backend";
        checkButton.UseVisualStyleBackColor = true;
        checkButton.Click += CheckButton_Click;
        //
        // infoLabel
        //
        infoLabel.AutoSize = true;
        infoLabel.Margin = new Padding(3, 0, 3, 2);
        infoLabel.Name = "infoLabel";
        //
        // bannerLabel
        //
        bannerLabel.BackColor = Color.FromArgb(255, 235, 59);
        bannerLabel.Dock = DockStyle.Top;
        bannerLabel.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        bannerLabel.ForeColor = Color.Black;
        bannerLabel.Name = "bannerLabel";
        bannerLabel.Size = new Size(1180, 24);
        bannerLabel.Text = "FAKE MODE - synthetic camera, synthetic PLC, test data only. No real device is connected.";
        bannerLabel.TextAlign = ContentAlignment.MiddleCenter;
        //
        // contextBar
        //
        contextBar.AutoSize = true;
        contextBar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        contextBar.Controls.Add(factoryCaptionLabel);
        contextBar.Controls.Add(factoryBox);
        contextBar.Controls.Add(reloadButton);
        contextBar.Controls.Add(contextHintLabel);
        contextBar.Dock = DockStyle.Top;
        contextBar.Name = "contextBar";
        contextBar.Padding = new Padding(8, 3, 8, 2);
        contextBar.TabIndex = 2;
        //
        // factoryCaptionLabel
        //
        factoryCaptionLabel.AutoSize = true;
        factoryCaptionLabel.Margin = new Padding(3, 8, 3, 0);
        factoryCaptionLabel.Name = "factoryCaptionLabel";
        factoryCaptionLabel.Text = "Factory:";
        //
        // factoryBox
        //
        factoryBox.DropDownStyle = ComboBoxStyle.DropDownList;
        factoryBox.Margin = new Padding(3, 4, 3, 3);
        factoryBox.Name = "factoryBox";
        factoryBox.Size = new Size(300, 23);
        factoryBox.TabIndex = 0;
        factoryBox.SelectedIndexChanged += FactoryBox_SelectedIndexChanged;
        //
        // reloadButton
        //
        reloadButton.Name = "reloadButton";
        reloadButton.Size = new Size(100, 28);
        reloadButton.TabIndex = 1;
        reloadButton.Text = "Reload lists";
        reloadButton.UseVisualStyleBackColor = true;
        reloadButton.Click += ReloadButton_Click;
        //
        // contextHintLabel
        //
        contextHintLabel.AutoSize = true;
        contextHintLabel.Margin = new Padding(8, 8, 3, 0);
        contextHintLabel.Name = "contextHintLabel";
        //
        // tabs
        //
        tabs.Controls.Add(consolePage);
        tabs.Controls.Add(profilesPage);
        tabs.Controls.Add(batchesPage);
        tabs.Dock = DockStyle.Fill;
        tabs.Name = "tabs";
        tabs.SelectedIndex = 0;
        tabs.TabIndex = 3;
        //
        // consolePage
        //
        consolePage.Name = "consolePage";
        consolePage.Text = "Production Console";
        consolePage.UseVisualStyleBackColor = true;
        //
        // profilesPage
        //
        profilesPage.Name = "profilesPage";
        profilesPage.Text = "Product Profiles";
        profilesPage.UseVisualStyleBackColor = true;
        //
        // batchesPage
        //
        batchesPage.Name = "batchesPage";
        batchesPage.Text = "Batches";
        batchesPage.UseVisualStyleBackColor = true;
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
        ClientSize = new Size(1180, 680);
        Controls.Add(tabs);
        Controls.Add(contextBar);
        Controls.Add(bannerLabel);
        Controls.Add(header);
        MinimumSize = new Size(640, 400);
        Name = "MainForm";
        StartPosition = FormStartPosition.Manual;
        Text = "Smart Track V2";
        header.ResumeLayout(false);
        header.PerformLayout();
        contextBar.ResumeLayout(false);
        contextBar.PerformLayout();
        tabs.ResumeLayout(false);
        ResumeLayout(false);
        PerformLayout();
    }

    #endregion

    private TableLayoutPanel header;
    private Label titleLabel;
    private Label statusValueLabel;
    private Button checkButton;
    private Label infoLabel;
    private Label bannerLabel;
    private FlowLayoutPanel contextBar;
    private Label factoryCaptionLabel;
    private ComboBox factoryBox;
    private Button reloadButton;
    private Label contextHintLabel;
    private TabControl tabs;
    private TabPage consolePage;
    private TabPage profilesPage;
    private TabPage batchesPage;
    private System.Windows.Forms.Timer logStatusTimer;
    private System.Windows.Forms.Timer statusTimer;
}
