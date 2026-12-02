# Smart Track V2 — 相机图片 FTP 接收服务（Windows 自带 IIS FTP）一键设置
#
# 作用：让 SICK 相机（Nova 的 Image Collection，FTP 模式）把每张图片发到本机的一个专用文件夹，
#       Smart Track 的图片预览从这个文件夹读取（只显示、不保存，显示后删除）。
# 需要：管理员权限（用 Setup-CameraFtp.cmd 双击会自动请求）。
#
# 做的事：
#   1. 启用 Windows 功能：IIS FTP 服务器 + IIS 管理控制台（不启用网站服务）。
#   2. 建专用文件夹（默认 C:\SmartTrackImages）。
#   3. 建专用 Windows 账号（默认 smarttrack_ftp，非管理员），只对该文件夹有修改权限。
#   4. 建 FTP 站点 SmartTrackCamera：端口 21，只允许相机 IP（和本机自测）连接，基本身份验证，不要求 SSL。
#   5. 防火墙：FTP 只放行相机 IP；被动模式端口固定为 50100-50110。
#   6. 计划任务：每 15 分钟删除该文件夹里超过 60 分钟的图片（Smart Track 没开时也不会堆满硬盘）。
#   7. 自测：用该账号向本机上传、删除一个测试文件。
#
# 参数：
#   -CameraIp 192.168.3.100  -Root C:\SmartTrackImages  -FtpUser smarttrack_ftp
#   -ResetPassword   账号已存在时重新生成密码（相机里也要改）
#   -Remove          撤销本脚本做的设置（站点、账号、防火墙规则、计划任务）；文件夹保留，加 -RemoveFolder 才删除
#   不会卸载 Windows 功能。

param(
    [string]$CameraIp = '192.168.3.100',
    [string]$Root = 'C:\SmartTrackImages',
    [string]$FtpUser = 'smarttrack_ftp',
    [switch]$ResetPassword,
    [switch]$Remove,
    [switch]$RemoveFolder
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$SiteName = 'SmartTrackCamera'
$RulePrefix = 'SmartTrack Camera FTP'
$TaskName = 'SmartTrack camera image cleanup'
$FolderRecord = Join-Path $env:ProgramData 'SmartTrackV2\camera-image-folder.txt'
$PassiveLow = 50100
$PassiveHigh = 50110
$ImageMinutes = 60

function Say([string]$Text, [string]$Color = 'Gray') { Write-Host $Text -ForegroundColor $Color }
function Fail([string]$Text) { Say $Text 'Red'; Read-Host '按回车退出'; exit 1 }

function New-Password {
    # 16 位字母数字（相机的密码框不一定接受特殊字符）。
    $chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'.ToCharArray()
    $bytes = New-Object byte[] 16
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    $rng.GetBytes($bytes)
    $rng.Dispose()
    return -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
}

function Test-FtpUpload([string]$User, [string]$Password) {
    $name = 'smarttrack-ftp-selftest-{0:yyyyMMddHHmmss}.txt' -f (Get-Date)
    $request = [System.Net.FtpWebRequest]::Create("ftp://127.0.0.1/$name")
    $request.Method = [System.Net.WebRequestMethods+Ftp]::UploadFile
    $request.Credentials = New-Object System.Net.NetworkCredential($User, $Password)
    $request.UsePassive = $true
    $request.UseBinary = $true
    $request.Proxy = $null
    $request.Timeout = 10000
    $payload = [System.Text.Encoding]::ASCII.GetBytes('Smart Track FTP self-test')
    $stream = $request.GetRequestStream()
    $stream.Write($payload, 0, $payload.Length)
    $stream.Close()
    $request.GetResponse().Close()
    $path = Join-Path $Root $name
    $ok = Test-Path -LiteralPath $path
    if ($ok) { Remove-Item -LiteralPath $path -Force }
    return $ok
}

# --- 管理员检查 -------------------------------------------------------------------------------
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail '需要管理员权限：请双击 Setup-CameraFtp.cmd，或右键 PowerShell「以管理员身份运行」后再执行本脚本。'
}

Say ''
Say '=========== Smart Track 相机图片 FTP 接收服务 ===========' 'Yellow'

# --- 撤销 ------------------------------------------------------------------------------------
if ($Remove) {
    Say "将撤销：FTP 站点 $SiteName、账号 $FtpUser、防火墙规则「$RulePrefix …」、计划任务「$TaskName」。" 'Yellow'
    if ($RemoveFolder) { Say "并删除文件夹 $Root（含其中所有文件）。" 'Red' }
    if ((Read-Host '输入 YES 继续') -cne 'YES') { Say '已取消。'; exit 0 }
    if (Get-Module -ListAvailable -Name WebAdministration) {
        Import-Module WebAdministration
        if (Test-Path "IIS:\Sites\$SiteName") { Remove-Website -Name $SiteName; Say "  已删除站点 $SiteName" }
    }
    Get-NetFirewallRule -DisplayName "$RulePrefix*" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Say '  已删除防火墙规则'
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false; Say '  已删除计划任务' }
    if (Get-LocalUser -Name $FtpUser -ErrorAction SilentlyContinue) { Remove-LocalUser -Name $FtpUser; Say "  已删除账号 $FtpUser" }
    if ($RemoveFolder -and (Test-Path -LiteralPath $Root)) { Remove-Item -LiteralPath $Root -Recurse -Force; Say "  已删除文件夹 $Root" }
    if (Test-Path -LiteralPath $FolderRecord) { Remove-Item -LiteralPath $FolderRecord -Force; Say '  已删除图片文件夹记录' }
    Say '完成。Windows 的 IIS/FTP 功能没有卸载（如需卸载，在「启用或关闭 Windows 功能」里取消）。' 'Green'
    Read-Host '按回车退出'
    exit 0
}

# --- 参数检查 ------------------------------------------------------------------------------------
$parsed = $null
if (-not [System.Net.IPAddress]::TryParse($CameraIp, [ref]$parsed)) { Fail "相机 IP 无效：$CameraIp" }
if ($Root.Length -lt 4 -or -not [System.IO.Path]::IsPathRooted($Root)) { Fail "文件夹必须是完整路径（例如 C:\SmartTrackImages）：$Root" }
$Root = [System.IO.Path]::GetFullPath($Root).TrimEnd('\')
if ($Root -eq [System.IO.Path]::GetPathRoot($Root).TrimEnd('\')) { Fail '不能用驱动器根目录，请用专用文件夹。' }

Say "相机 IP：$CameraIp    图片文件夹：$Root    FTP 账号：$FtpUser"
Say "FTP 端口 21，被动端口 $PassiveLow-$PassiveHigh；图片超过 $ImageMinutes 分钟自动删除。"
Say ''
if ((Read-Host '输入 YES 开始设置') -cne 'YES') { Say '已取消，没有做任何更改。'; exit 0 }

# --- 1. Windows 功能 -------------------------------------------------------------------------------
Say '[1] 检查并启用 IIS FTP 功能……'
$features = @('IIS-WebServerRole', 'IIS-FTPServer', 'IIS-FTPSvc', 'IIS-WebServerManagementTools', 'IIS-ManagementConsole')
$restart = $false
foreach ($name in $features) {
    $feature = Get-WindowsOptionalFeature -Online -FeatureName $name -ErrorAction SilentlyContinue
    if ($null -eq $feature) {
        Fail "这台电脑的 Windows 没有「$name」功能（可能是精简版系统）。请改用 FileZilla Server 等 FTP 服务器软件，并按 README_ZH.txt 手动设置。"
    }
    if ($feature.State -ne 'Enabled') {
        $result = Enable-WindowsOptionalFeature -Online -FeatureName $name -NoRestart
        if ($result.RestartNeeded) { $restart = $true }
        Say "    已启用 $name"
    }
}
if ($restart) { Fail 'Windows 功能已启用，但需要重启电脑。重启后请再运行一次本脚本（已做的部分会跳过）。' }
Import-Module WebAdministration

$port21 = Get-NetTCPConnection -LocalPort 21 -State Listen -ErrorAction SilentlyContinue | Where-Object { (Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName -ne 'svchost' }
if ($port21) { Fail '端口 21 已被其他程序占用（不是 Windows FTP 服务）。请先关闭那个程序。' }

# --- 2. 文件夹 -------------------------------------------------------------------------------------
Say '[2] 文件夹……'
New-Item -ItemType Directory -Force -Path $Root | Out-Null
Say "    $Root"
# Smart Track 的启动程序从这里读取图片文件夹（没有这个记录时用 C:\SmartTrackImages）。
New-Item -ItemType Directory -Force -Path (Split-Path $FolderRecord) | Out-Null
[System.IO.File]::WriteAllText($FolderRecord, $Root, [System.Text.UTF8Encoding]::new($false))
Say "    已记录到 $FolderRecord，Smart Track 启动时会自动使用这个文件夹"

# --- 3. 账号 ---------------------------------------------------------------------------------------
Say '[3] 专用账号……'
$password = $null
$user = Get-LocalUser -Name $FtpUser -ErrorAction SilentlyContinue
if ($null -eq $user) {
    $password = New-Password
    New-LocalUser -Name $FtpUser -Password (ConvertTo-SecureString $password -AsPlainText -Force) -PasswordNeverExpires -UserMayNotChangePassword -AccountNeverExpires -Description 'Smart Track camera image upload (FTP only)' | Out-Null
    Say "    已新建账号 $FtpUser"
} elseif ($ResetPassword) {
    $password = New-Password
    Set-LocalUser -Name $FtpUser -Password (ConvertTo-SecureString $password -AsPlainText -Force)
    Say "    账号 $FtpUser 已存在，已重新生成密码"
} else {
    Say "    账号 $FtpUser 已存在，密码不变（需要新密码请加 -ResetPassword）"
}
& icacls.exe $Root /grant "${env:COMPUTERNAME}\${FtpUser}:(OI)(CI)M" | Out-Null
Say '    已授予该账号对文件夹的修改权限'

# --- 4. FTP 站点 -----------------------------------------------------------------------------------
Say '[4] FTP 站点……'
$sitePath = "IIS:\Sites\$SiteName"
if (-not (Test-Path $sitePath)) {
    New-WebFtpSite -Name $SiteName -Port 21 -PhysicalPath $Root -Force | Out-Null
    Say "    已新建站点 $SiteName"
} else {
    Set-ItemProperty $sitePath -Name physicalPath -Value $Root
    Say "    站点 $SiteName 已存在，已更新文件夹"
}
Set-ItemProperty $sitePath -Name ftpServer.security.authentication.anonymousAuthentication.enabled -Value $false
Set-ItemProperty $sitePath -Name ftpServer.security.authentication.basicAuthentication.enabled -Value $true
# 0 = 允许但不要求 SSL（相机的 FTP 不一定支持加密；只在局域网内、只允许相机 IP）。
Set-ItemProperty $sitePath -Name ftpServer.security.ssl.controlChannelPolicy -Value 0
Set-ItemProperty $sitePath -Name ftpServer.security.ssl.dataChannelPolicy -Value 0

Clear-WebConfiguration -PSPath 'IIS:\' -Location $SiteName -Filter '/system.ftpServer/security/authorization' -ErrorAction SilentlyContinue
Add-WebConfiguration -PSPath 'IIS:\' -Location $SiteName -Filter '/system.ftpServer/security/authorization' -Value @{ accessType = 'Allow'; users = $FtpUser; permissions = 3 }
Say "    只允许账号 $FtpUser 读写"

try {
    Clear-WebConfiguration -PSPath 'IIS:\' -Location $SiteName -Filter '/system.ftpServer/security/ipSecurity' -ErrorAction SilentlyContinue
    Set-WebConfigurationProperty -PSPath 'IIS:\' -Location $SiteName -Filter '/system.ftpServer/security/ipSecurity' -Name allowUnlisted -Value $false
    Add-WebConfiguration -PSPath 'IIS:\' -Location $SiteName -Filter '/system.ftpServer/security/ipSecurity' -Value @{ ipAddress = $CameraIp; allowed = $true }
    Add-WebConfiguration -PSPath 'IIS:\' -Location $SiteName -Filter '/system.ftpServer/security/ipSecurity' -Value @{ ipAddress = '127.0.0.1'; allowed = $true }
    Say "    只允许 $CameraIp（和本机自测 127.0.0.1）连接"
} catch {
    Say "    未能在 FTP 站点上设置 IP 限制（$($_.Exception.Message)）；仍由防火墙限制为相机 IP。" 'DarkYellow'
}

Set-WebConfigurationProperty -PSPath 'IIS:\' -Filter '/system.ftpServer/firewallSupport' -Name lowDataChannelPort -Value $PassiveLow
Set-WebConfigurationProperty -PSPath 'IIS:\' -Filter '/system.ftpServer/firewallSupport' -Name highDataChannelPort -Value $PassiveHigh

Set-Service -Name ftpsvc -StartupType Automatic
Restart-Service -Name ftpsvc
Start-Sleep -Seconds 2
if (Test-Path $sitePath) { Start-WebItem $sitePath -ErrorAction SilentlyContinue }
Say '    FTP 服务已设为开机自动启动'

# --- 5. 防火墙 -------------------------------------------------------------------------------------
Say '[5] 防火墙……'
Get-NetFirewallRule -DisplayName "$RulePrefix*" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName "$RulePrefix (control 21)" -Direction Inbound -Protocol TCP -LocalPort 21 -RemoteAddress $CameraIp -Action Allow -Profile Any | Out-Null
New-NetFirewallRule -DisplayName "$RulePrefix (passive $PassiveLow-$PassiveHigh)" -Direction Inbound -Protocol TCP -LocalPort "$PassiveLow-$PassiveHigh" -RemoteAddress $CameraIp -Action Allow -Profile Any | Out-Null
$builtIn = Get-NetFirewallRule -DisplayGroup 'FTP Server' -ErrorAction SilentlyContinue
if ($builtIn) {
    # Windows 启用 FTP 时自带的规则默认允许任何地址；改成只允许相机。
    $builtIn | Set-NetFirewallRule -RemoteAddress $CameraIp
    Say '    Windows 自带的 FTP 规则已改为只允许相机 IP'
}
Say "    已放行 $CameraIp → TCP 21、$PassiveLow-$PassiveHigh"

# --- 6. 定时清理 -----------------------------------------------------------------------------------
Say '[6] 定时清理旧图片……'
$cleanup = "Get-ChildItem -LiteralPath '$Root' -Recurse -File -Include *.jpg,*.jpeg,*.png,*.bmp,*.mv2 | Where-Object { `$_.LastWriteTime -lt (Get-Date).AddMinutes(-$ImageMinutes) } | Remove-Item -Force -ErrorAction SilentlyContinue"
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command `"$cleanup`""
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 15)
$principalTask = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principalTask -Force | Out-Null
Say "    每 15 分钟删除 $ImageMinutes 分钟前的图片（只删图片文件）"

# --- 7. 自测 ---------------------------------------------------------------------------------------
Say '[7] 自测上传……'
if ($null -ne $password) {
    try {
        if (Test-FtpUpload $FtpUser $password) { Say '    上传成功（测试文件已删除）' 'Green' } else { Say '    上传完成，但在文件夹里没有找到文件，请检查站点文件夹设置。' 'DarkYellow' }
    } catch {
        Say "    自测失败：$($_.Exception.Message)" 'Red'
        Say '    常见原因：账号刚建好需要几秒生效，可稍后用 -ResetPassword 再运行一次。' 'DarkYellow'
    }
} else {
    Say '    （密码未改变，本次跳过自测）'
}

# --- 结果 ------------------------------------------------------------------------------------------
$myIp = (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -like '192.168.3.*' } | Select-Object -First 1).IPAddress
Say ''
Say '=========== 完成：请在相机 Nova 的 Image Collection 里填写 ===========' 'Yellow'
Say "  Collection mode : FTP"
Say "  FTP server IP   : $(if ($myIp) { $myIp } else { '（本机在 192.168.3.x 网段的 IP）' })"
Say "  FTP server port : 21"
Say "  FTP username    : $FtpUser"
if ($null -ne $password) {
    Say "  FTP password    : $password" 'Cyan'
    Say '  ↑ 密码只显示这一次，不会保存到任何文件。请现在抄到相机里。' 'Red'
} else {
    Say '  FTP password    : （沿用原来的密码）'
}
Say "  File type       : JPG（不要用 .mv2）"
Say "  Output folder   : 留空（图片直接放进 $Root）"
Say "  Filename        : nova_im_{{ImageNumber}}"
Say ''
Say 'Smart Track：' 'Yellow'
Say "  重新打开 Smart Track 后自动从 $Root 读取图片并按编号配对，无需其他设置。"
Say '  Result String 末尾：…;Img=\ImageNumber()\n'
Say ''
Read-Host '按回车关闭'
