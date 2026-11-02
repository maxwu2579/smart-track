# Smart Track V2 - same-machine deployment: stop a running backend gracefully (stop file), for example after
# the launcher window was closed. Only the backend process recorded by the launcher is ever terminated, and
# only if it does not stop in time.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('production', 'acceptance')][string]$Kind, [string]$InstanceName = '')

. (Join-Path $PSScriptRoot 'SmartTrack.Common.ps1')
$root = Get-InstanceRoot $Kind $InstanceName
if ($null -eq (Get-OwnedBackend $root)) { Write-Ok "No backend of the $Kind installation is running."; return }
$graceful = Stop-OwnedBackend $root
Write-LauncherLog $root "stop requested graceful=$graceful"
