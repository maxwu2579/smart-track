# Smart Track V2 - first-start wizard and messages of the installed (desktop) launcher.
# Dot-sourced by Start-SmartTrack.ps1 when started from the desktop shortcut (-Gui). Saved as UTF-8 with BOM.

Add-Type -AssemblyName System.Windows.Forms, System.Drawing

$script:WizardText = @{
    Title          = 'Smart Track V2'
    WizardTitle    = 'Smart Track V2 首次使用设置'
    Intro          = "首次在本电脑、本 Windows 账户下使用，请填写工厂和工位信息。`r`n系统将自动创建数据库表、工位和受保护的工位凭据（仅当前 Windows 账户可用）。"
    FactoryCode    = '工厂编码'
    FactoryName    = '工厂名称'
    StationCode    = '工位编码'
    StationName    = '工位名称'
    Ok             = '完成设置'
    Cancel         = '取消'
    Missing        = '请填写全部四项。'
    ServiceDown    = '本产品的数据库服务（SmartTrackV2-PostgreSQL）未运行。请重新启动电脑；如仍无法使用，请联系管理员。'
    SetupFailed    = '首次设置未完成：'
    StartFailed    = 'Smart Track V2 无法启动：'
    AlreadyRunning = 'Smart Track V2 已经在运行'
    Working        = '正在完成首次设置，请稍候……'
}

function Show-SmartTrackError([string]$Message) {
    [void][System.Windows.Forms.MessageBox]::Show($Message, $script:WizardText.Title,
        [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error)
}

function Show-SmartTrackInfo([string]$Message) {
    [void][System.Windows.Forms.MessageBox]::Show($Message, $script:WizardText.Title,
        [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Information)
}

function Show-SmartTrackWizard {
    # Returns @{ FactoryCode; FactoryName; StationCode; StationName } or $null when cancelled.
    $t = $script:WizardText
    $form = New-Object System.Windows.Forms.Form
    $form.Text = $t.WizardTitle
    $form.StartPosition = 'CenterScreen'
    $form.FormBorderStyle = 'FixedDialog'
    $form.MaximizeBox = $false; $form.MinimizeBox = $false
    $form.ClientSize = New-Object System.Drawing.Size(460, 300)
    $form.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 9.5)

    $intro = New-Object System.Windows.Forms.Label
    $intro.Text = $t.Intro; $intro.SetBounds(16, 12, 428, 48)
    $form.Controls.Add($intro)

    $boxes = @{}
    $y = 70
    foreach ($key in 'FactoryCode', 'FactoryName', 'StationCode', 'StationName') {
        $label = New-Object System.Windows.Forms.Label
        $label.Text = $t[$key]; $label.SetBounds(16, $y + 3, 110, 22)
        $box = New-Object System.Windows.Forms.TextBox
        $box.SetBounds(130, $y, 310, 24); $box.MaxLength = if ($key -like '*Code') { 64 } else { 200 }
        $form.Controls.Add($label); $form.Controls.Add($box)
        $boxes[$key] = $box
        $y += 36
    }

    $ok = New-Object System.Windows.Forms.Button
    $ok.Text = $t.Ok; $ok.SetBounds(230, 250, 100, 32)
    $cancel = New-Object System.Windows.Forms.Button
    $cancel.Text = $t.Cancel; $cancel.SetBounds(340, 250, 100, 32)
    $cancel.DialogResult = [System.Windows.Forms.DialogResult]::Cancel
    $form.Controls.Add($ok); $form.Controls.Add($cancel)
    $form.AcceptButton = $ok; $form.CancelButton = $cancel
    $ok.Add_Click({
        if (@($boxes.Values | Where-Object { -not $_.Text.Trim() }).Count -gt 0) {
            [void][System.Windows.Forms.MessageBox]::Show($t.Missing, $t.Title)
            return
        }
        $form.DialogResult = [System.Windows.Forms.DialogResult]::OK
        $form.Close()
    })

    if ($form.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { return $null }
    return @{
        FactoryCode = $boxes.FactoryCode.Text.Trim(); FactoryName = $boxes.FactoryName.Text.Trim()
        StationCode = $boxes.StationCode.Text.Trim(); StationName = $boxes.StationName.Text.Trim()
    }
}
