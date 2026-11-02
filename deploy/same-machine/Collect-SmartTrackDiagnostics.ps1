# Recovery collector: does not start the application host, backend, database or devices.
[CmdletBinding()]
param(
    [ValidateSet('production', 'acceptance')][string]$Kind = 'production',
    [ValidatePattern('^$|^[a-z0-9]{1,16}$')][string]$InstanceName = '',
    [string]$StateDirectory = '',
    [string]$OutputDirectory = '',
    [string]$ClientPath = '',
    [string]$InstallationRoot = '',
    [string]$ProgramDataDirectory = '',
    [switch]$NoDialog
)

$ErrorActionPreference = 'Stop'
try {
    $installation = $PSScriptRoot
    if (-not $ClientPath) {
        $ClientPath = Join-Path $installation 'client\SmartTrack.Client.exe'
        if (-not (Test-Path -LiteralPath $ClientPath)) {
            $installation = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
            $ClientPath = Join-Path $installation 'client\SmartTrack.Client\bin\Debug\net10.0-windows\SmartTrack.Client.exe'
            $env:DOTNET_ROOT = Join-Path $installation '.dotnet'
        }
    }
    if (-not (Test-Path -LiteralPath $ClientPath)) {
        throw 'Client collector executable not found. Use the collector supplied with the installed version.'
    }
    if (-not $StateDirectory) {
        $folder = if ($Kind -eq 'production') { 'SmartTrackV2' } else { 'SmartTrackV2-Acceptance' }
        if ($InstanceName) {
            $folder += "-$InstanceName"
        }
        $StateDirectory = Join-Path (Join-Path $env:LOCALAPPDATA $folder) 'instance\client-state'
    }
    if ($InstallationRoot) {
        $installation = [IO.Path]::GetFullPath($InstallationRoot)
    }
    $arguments = @('--collect-diagnostics', '--state-directory', [IO.Path]::GetFullPath($StateDirectory), '--installation-root', $installation)
    if ($ProgramDataDirectory) {
        $arguments += @('--program-data-root', [IO.Path]::GetFullPath($ProgramDataDirectory))
    }
    if ($OutputDirectory) {
        $arguments += @('--output-directory', [IO.Path]::GetFullPath($OutputDirectory))
    }
    if ($NoDialog) {
        $arguments += '--no-dialog'
    }
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = [IO.Path]::GetFullPath($ClientPath)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    # Correct Windows argument quoting; no secrets are passed on the command line.
    $info.Arguments = ($arguments | ForEach-Object {
        '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
    }) -join ' '
    $process = [Diagnostics.Process]::Start($info)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) {
            throw 'Diagnostics export failed. Check folder permissions and installed runtime files.'
        }
    } finally {
        $process.Dispose()
    }
    Write-Host 'Diagnostics exported to the Desktop (or the state directory diagnostics folder if Desktop is unavailable).'
} catch {
    Write-Error 'Diagnostics collection failed. Check the client installation and folder permissions; no device or database was started.'
    exit 1
}
