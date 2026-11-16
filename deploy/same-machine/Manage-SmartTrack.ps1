# Smart Track V2 - same-machine deployment: management commands (the management permission).
#
# Runs as the Windows account that owns the installation; the backend command reads the DPAPI-protected
# database password itself. Credentials are written DPAPI-protected for a client and never shown.
#
#   Manage-SmartTrack.ps1 -Kind production station-list
#   Manage-SmartTrack.ps1 -Kind production station-rekey --factory-code F01 --code ST-01
#   Manage-SmartTrack.ps1 -Kind production station-revoke --factory-code F01 --code ST-01 [--disable]
#   Manage-SmartTrack.ps1 -Kind production station-add --factory-code F01 --code ST-02 --name "Line 2" --credential-file <abs path>
#   Manage-SmartTrack.ps1 -Kind production factory-add --code F02 --name "Plant 2"
#   Manage-SmartTrack.ps1 -Kind production history-setting --enabled off
#   Manage-SmartTrack.ps1 -Kind production plc-engineering --show
#   Manage-SmartTrack.ps1 -Kind production plc-engineering --field-interface-confirmed yes --reject-window-ms <factory value> --engineer "<name>"
#   Manage-SmartTrack.ps1 -Kind production sap-import --factory-code F01 --folder C:\SFTP\sftp_leschaco\incoming [--processed <abs>] [--failed <abs>]
#   Manage-SmartTrack.ps1 -Kind production sap-import --factory-code F01 --off
#   Manage-SmartTrack.ps1 -Kind production sap-import-status
#   Manage-SmartTrack.ps1 -Kind production sap-export --factory-code F01 --folder C:\SFTP\sftp_leschaco\outgoing --template <CSV template> [--every-minutes 30] [--staging <abs, same drive>]
#   Manage-SmartTrack.ps1 -Kind production sap-export --factory-code F01 --off
#   Manage-SmartTrack.ps1 -Kind production sap-export-status
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('production', 'acceptance')][string]$Kind,
    [string]$InstanceName = '',
    [Parameter(Mandatory, Position = 0)][ValidateSet('station-list', 'station-add', 'station-rekey', 'station-revoke', 'factory-add', 'history-setting', 'plc-engineering', 'sap-import', 'sap-import-status', 'sap-export', 'sap-export-status', 'migrate', 'backup', 'restore')][string]$Command,
    [Parameter(ValueFromRemainingArguments)][string[]]$Arguments = @()
)

. (Join-Path $PSScriptRoot 'SmartTrack.Common.ps1')
$root = Get-InstanceRoot $Kind $InstanceName
if ($Command -in @('backup', 'restore', 'migrate') -and (Get-OwnedBackend $root)) {
    throw 'Stop this installation with Stop-SmartTrack before database maintenance.'
}
$request = $null
$code = Invoke-Backend (Get-Layout) $root (@($Command) + $Arguments) $request
$request = $null
Write-LauncherLog $root "manage $Command exit=$code"
exit $code
