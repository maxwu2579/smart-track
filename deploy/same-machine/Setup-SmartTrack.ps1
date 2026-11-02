# Smart Track V2 - same-machine deployment: one-time setup for this Windows account.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File Setup-SmartTrack.ps1 -Kind production `
#       -FactoryCode F01 -FactoryName "Plant 1" -StationCode ST-01 -StationName "Line 1"
#
# PostgreSQL must already be installed and running on 127.0.0.1. Asks once for a PostgreSQL administrator
# login, used only to create the plain login role and the database of this installation, never stored.
# Then: a random role password (DPAPI, this Windows account), the instance file, the migrations, the Factory,
# the first station and its credential for the client (DPAPI, this Windows account). Nothing is dropped.
#
# Use -Kind acceptance for a Fake acceptance installation: its own database, folder and port; the backend
# then accepts synthetic (FakeCamera / test bench) scans. A production installation never does.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('production', 'acceptance')][string]$Kind,
    [string]$InstanceName = '',
    [Parameter(Mandatory)][string]$FactoryCode,
    [Parameter(Mandatory)][string]$FactoryName,
    [Parameter(Mandatory)][string]$StationCode,
    [Parameter(Mandatory)][string]$StationName,
    [string]$AdminUser = 'postgres',
    [int]$DbPort = 5432,
    [int]$BackendPort = 0
)

. (Join-Path $PSScriptRoot 'SmartTrack.Common.ps1')
if ($BackendPort -eq 0) {
    if ($InstanceName) { throw 'A named installation needs its own -BackendPort (1024-65535, not used by another installation).' }
    $BackendPort = $DefaultBackendPort[$Kind]
}
$nameArguments = if ($InstanceName) { @('--instance-name', $InstanceName) } else { @() }
$root = Get-InstanceRoot $Kind $InstanceName
$mutex = Enter-LifecycleMutex $Kind $InstanceName
try {
    Write-Host "Smart Track V2 setup ($Kind) - instance folder $root"
    $layout = Get-Layout
    $secure = Read-Host "Password of the PostgreSQL administrator '$AdminUser' (used once, not stored)" -AsSecureString
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        $request = @{ admin_user = $AdminUser; admin_password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) } | ConvertTo-Json -Compress
    } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
    # ASCII only on the pipe (JSON \u escapes), whatever the console code page.
    $request = [regex]::Replace($request, '[^\x00-\x7F]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
    $code = Invoke-Backend $layout $root @(
        (@('setup', '--kind', $Kind) + $nameArguments + @('--db-port', "$DbPort", '--backend-port', "$BackendPort")) + @(
        '--factory-code', $FactoryCode, '--factory-name', $FactoryName,
        '--station-code', $StationCode, '--station-name', $StationName)) $request
    $request = $null
    Write-LauncherLog $root "setup exit=$code"
    if ($code -ne 0) { throw 'Setup did not complete (see the REFUSED line above). Nothing was dropped.' }
    Write-Ok ("Setup complete. Start with: Start-SmartTrack.ps1 -Kind $Kind" + $(if ($InstanceName) { " -InstanceName $InstanceName" } else { '' }))
} finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
