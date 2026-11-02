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
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('production', 'acceptance')][string]$Kind,
    [string]$InstanceName = '',
    [Parameter(Mandatory, Position = 0)][ValidateSet('station-list', 'station-add', 'station-rekey', 'station-revoke', 'factory-add', 'history-setting', 'plc-engineering', 'migrate', 'backup', 'restore')][string]$Command,
    [Parameter(ValueFromRemainingArguments)][string[]]$Arguments = @()
)

. (Join-Path $PSScriptRoot 'SmartTrack.Common.ps1')
$root = Get-InstanceRoot $Kind $InstanceName
if ($Command -in @('backup', 'restore', 'migrate') -and (Get-OwnedBackend $root)) {
    throw 'Stop this installation with Stop-SmartTrack before database maintenance.'
}
$code = Invoke-Backend (Get-Layout) $root (@($Command) + $Arguments)
Write-LauncherLog $root "manage $Command exit=$code"
exit $code
