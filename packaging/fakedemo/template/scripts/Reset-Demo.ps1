# Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
# Guarded reset: restores the approved synthetic Demo data.
#   - refuses while the Demo is running;
#   - requires the operator to type the confirmation phrase exactly;
#   - the reset tool re-verifies the exact Demo database identity, role
#     attributes, table ownership and schema, refuses while any other session is
#     connected, empties ONLY the 14 application tables of that database in one
#     transaction, then reloads seed_data.json through the backend API;
#   - the Demo client's local state folder is moved to a backup, not deleted.
# Never drops a table or a database; never operates on any other database.
[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'DemoCommon.ps1')
Write-Banner 'RESET Demo data'

$mutex = $null
try {
    $mutex = Enter-LifecycleMutex
    Assert-CandidatePackage
    Assert-SetupDone
    $instance = Get-DemoInstance
    $owned = Get-OwnedDemoProcesses
    if ($null -ne $owned.Client -or $null -ne $owned.Backend -or $null -ne $owned.BackendInner) {
        throw 'The Demo is running. Run Stop-DEMO first.'
    }
    if (Test-LoopbackPortOpen ([int]$instance.backend_port)) {
        throw "Something listens on 127.0.0.1:$($instance.backend_port). Stop it before resetting."
    }

    $phrase = "RESET $DemoDatabase"
    Write-Host 'This will ERASE every Factory, Product, Batch, Fixed Field, scan, History row and' -ForegroundColor Red
    Write-Host 'Reject Request in the Demo database, and restore the approved synthetic data:' -ForegroundColor Red
    Write-Host "   database  $DemoDatabase  on 127.0.0.1:$($instance.db_port)" -ForegroundColor Red
    Write-Host "   instance  $($instance.instance_id)" -ForegroundColor Red
    Write-Host 'No other database is touched. Nothing is dropped.' -ForegroundColor Red
    Write-Host ''
    $typed = Read-Host "Type exactly '$phrase' to continue (anything else cancels)"
    if ($typed -cne $phrase) {
        Write-Ok 'Cancelled. Nothing was changed.'
        exit 0
    }

    $password = Get-DemoPassword
    $result = Invoke-DemoPython 'demo_reset.py' ("--confirm-database $DemoDatabase --confirm-instance " + $instance.instance_id) $password
    $password = $null
    if ($result.ExitCode -ne 0) { throw 'The reset was refused or failed (see the REFUSED line above).' }

    if (Test-Path -LiteralPath $ClientStateDir) {
        $items = @(Get-ChildItem -LiteralPath $ClientStateDir -Force)
        if ($items.Count -gt 0) {
            $target = Join-Path $BackupDir ('client-state-{0:yyyyMMdd-HHmmss}' -f (Get-Date))
            New-Item -ItemType Directory -Force -Path $target | Out-Null
            foreach ($item in $items) { Move-Item -LiteralPath $item.FullName -Destination $target }
            Write-Ok "The Demo client's local state was moved to $target"
        }
    }
    Write-Ok 'Demo data reset to the approved synthetic data.'
    exit 0
} catch {
    Write-Fail $_.Exception.Message
    exit 1
} finally {
    Exit-LifecycleMutex $mutex
}
