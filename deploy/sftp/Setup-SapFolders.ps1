# Smart Track V2 — SAP 拣货单导入 / 自动导出 的 SFTP 文件夹检查和设置（Leschaco）
#
# 背景：客户的 EDI 系统（Seeburger）用 SFTP 把拣货单 CSV 传到本机的 incoming 文件夹，并从 outgoing 取走导出文件。
#       SFTP 服务器是本机的 OpenSSH（按客户的 Sftp_setup.docx 装好）。Smart Track 直接读写本机文件夹，
#       不做 SFTP 客户端，也不保存 SFTP 密码。
# 需要：管理员权限（双击 Setup-SapFolders.cmd 会自动请求）。
#
# 做的事（只检查和设置文件夹；不改 SFTP 根目录的权限，不改 sshd_config）：
#   1. 检查 OpenSSH SSH Server（sshd）：已安装、正在运行、开机自动启动。
#   2. 检查防火墙：有放行 TCP 22 的入站规则且已启用。
#   3. 检查 SFTP 账号的密码会不会过期（过期后 Seeburger 就连不上了）；加 -FixPasswordExpiry 设为永不过期。
#   4. 在 SFTP 根目录下建好缺少的 incoming、processed、failed、outgoing（已有的不动）。
#   5. 只给 Smart Track 的运行账号这 4 个子文件夹的修改权限。
#   6. 自测：在每个文件夹里写一个测试文件再删掉。
#   7. 打印接下来要运行的两条管理命令（sap-import、sap-export），由 Smart Track 的运行账号运行。
#
# 参数：
#   -SftpRoot C:\SFTP\sftp_leschaco   -SftpUser sftp_leschaco   -SmartTrackUser <运行 Smart Track 的 Windows 账号>
#   -FactoryCode F01   -FixPasswordExpiry

param(
    [string]$SftpRoot = 'C:\SFTP\sftp_leschaco',
    [string]$SftpUser = 'sftp_leschaco',
    [string]$SmartTrackUser = '',
    [string]$FactoryCode = 'F01',
    [switch]$FixPasswordExpiry
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$Folders = @('incoming', 'processed', 'failed', 'outgoing')
$problems = New-Object System.Collections.Generic.List[string]

function Say([string]$Text, [string]$Color = 'Gray') { Write-Host $Text -ForegroundColor $Color }
function Fail([string]$Text) { Say $Text 'Red'; Read-Host '按回车退出'; exit 1 }
function Problem([string]$Text) { $problems.Add($Text); Say "    [!!] $Text" 'Yellow' }

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail '需要管理员权限：请双击 Setup-SapFolders.cmd，或右键 PowerShell「以管理员身份运行」后再执行本脚本。'
}
if ($SmartTrackUser.Length -eq 0) {
    Fail '没有给出 Smart Track 的运行账号。请双击 Setup-SapFolders.cmd（会自动带上当前登录的账号），或加 -SmartTrackUser <账号>。'
}
if ($SftpRoot.Length -lt 4 -or -not [System.IO.Path]::IsPathRooted($SftpRoot)) { Fail "SFTP 根目录必须是完整路径：$SftpRoot" }
$SftpRoot = [System.IO.Path]::GetFullPath($SftpRoot).TrimEnd('\')

Say ''
Say '=========== Smart Track SAP 拣货单 / 自动导出 文件夹 ===========' 'Yellow'
Say "SFTP 根目录：$SftpRoot    SFTP 账号：$SftpUser    Smart Track 运行账号：$SmartTrackUser"
Say ''

# --- 1. OpenSSH ------------------------------------------------------------------------------------
Say '[1] OpenSSH SSH Server……'
$sshd = Get-Service -Name sshd -ErrorAction SilentlyContinue
if ($null -eq $sshd) {
    Problem '没有安装 OpenSSH SSH Server（服务 sshd）。请按 Sftp_setup.docx 安装。'
} else {
    if ($sshd.Status -ne 'Running') { Problem "sshd 没有运行（当前：$($sshd.Status)）。" } else { Say '    sshd 正在运行' }
    $startType = (Get-CimInstance Win32_Service -Filter "Name='sshd'").StartMode
    if ($startType -ne 'Auto') { Problem "sshd 不是开机自动启动（当前：$startType）。重启电脑后 Seeburger 会连不上。" } else { Say '    sshd 开机自动启动' }
}
$config = Join-Path $env:ProgramData 'ssh\sshd_config'
if (Test-Path -LiteralPath $config) {
    $text = Get-Content -LiteralPath $config -Raw
    if ($text -notmatch '(?im)^\s*ChrootDirectory\s+') { Problem 'sshd_config 里没有 ChrootDirectory：SFTP 账号没有被限制在自己的文件夹里。' }
    else { Say '    sshd_config 有 ChrootDirectory' }
}

# --- 2. 防火墙 -------------------------------------------------------------------------------------
Say '[2] 防火墙（TCP 22）……'
$open = $false
foreach ($rule in Get-NetFirewallRule -Direction Inbound -Enabled True -Action Allow -ErrorAction SilentlyContinue) {
    $ports = $rule | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
    if ($ports -and $ports.Protocol -eq 'TCP' -and (@($ports.LocalPort) -contains '22')) { $open = $true; Say "    已放行：$($rule.DisplayName)"; break }
}
if (-not $open) { Problem '没有启用的入站规则放行 TCP 22。Seeburger 从外网经端口转发进来，需要这条规则。' }

# --- 3. SFTP 账号的密码过期 --------------------------------------------------------------------------
Say '[3] SFTP 账号……'
$account = Get-LocalUser -Name $SftpUser -ErrorAction SilentlyContinue
if ($null -eq $account) {
    Problem "没有本机账号 $SftpUser。"
} elseif (-not $account.Enabled) {
    Problem "账号 $SftpUser 已停用。"
} elseif ($null -ne $account.PasswordExpires) {
    if ($FixPasswordExpiry) {
        Set-LocalUser -Name $SftpUser -PasswordNeverExpires $true
        Say "    已把 $SftpUser 的密码设为永不过期" 'Green'
    } else {
        Problem "账号 $SftpUser 的密码会在 $($account.PasswordExpires) 过期。加 -FixPasswordExpiry 设为永不过期。"
    }
} else {
    Say "    $SftpUser 的密码永不过期"
}

# --- 4. 文件夹 -------------------------------------------------------------------------------------
Say '[4] 文件夹……'
if (-not (Test-Path -LiteralPath $SftpRoot -PathType Container)) { Fail "SFTP 根目录不存在：$SftpRoot。请先按 Sftp_setup.docx 设置 SFTP。" }
foreach ($name in $Folders) {
    $path = Join-Path $SftpRoot $name
    if (Test-Path -LiteralPath $path -PathType Container) { Say "    已有 $path" }
    else { New-Item -ItemType Directory -Path $path | Out-Null; Say "    已新建 $path（权限从根目录继承）" 'Green' }
}

# --- 5. 权限 ---------------------------------------------------------------------------------------
Say '[5] Smart Track 运行账号的权限（只给 4 个子文件夹，不改根目录）……'
foreach ($name in $Folders) {
    $path = Join-Path $SftpRoot $name
    & icacls.exe $path /grant "${SmartTrackUser}:(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE -ne 0) { Problem "不能给 $SmartTrackUser 授权 $path（账号名对吗？）" } else { Say "    $name：$SmartTrackUser 可修改" }
}

# --- 6. 自测 ---------------------------------------------------------------------------------------
Say '[6] 自测……'
foreach ($name in $Folders) {
    $file = Join-Path (Join-Path $SftpRoot $name) ('smarttrack-selftest-{0:yyyyMMddHHmmss}.tmp' -f (Get-Date))
    try {
        [System.IO.File]::WriteAllText($file, 'Smart Track folder self-test')
        Remove-Item -LiteralPath $file -Force
        Say "    $name 可写可删"
    } catch {
        Problem "$name 不能写入或删除：$($_.Exception.Message)"
    }
}
Say '    （这一步用的是管理员身份；Smart Track 运行账号的权限已在第 5 步授予。）'

# --- 7. 下一步 -------------------------------------------------------------------------------------
Say ''
Say '[7] 接下来用 Smart Track 的运行账号（普通 PowerShell，不要以管理员身份）运行：' 'Yellow'
Say "    .\Manage-SmartTrack.ps1 -Kind production sap-import --factory-code $FactoryCode --folder `"$(Join-Path $SftpRoot 'incoming')`""
Say "    .\Manage-SmartTrack.ps1 -Kind production sap-export --factory-code $FactoryCode --folder `"$(Join-Path $SftpRoot 'outgoing')`""
Say '    （默认导出 History 格式加 SAP、DN、Customer、Carton extra 四列；时间默认 UTC+8，可加 --utc-offset-minutes N 调整。自定义列时先建 CSV 模板，再加 --template <模板名>。）'
Say '    要改成每 N 分钟导出一次，在 sap-export 后面加 --every-minutes N。'
Say ''
if ($problems.Count -eq 0) {
    Say '全部检查通过。' 'Green'
} else {
    Say "有 $($problems.Count) 个问题需要处理：" 'Red'
    foreach ($item in $problems) { Say "  - $item" 'Red' }
}
Read-Host '按回车退出'
