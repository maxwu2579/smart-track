# Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
# Stops the Demo processes recorded by Start-DEMO, and nothing else:
#   1. the client: asked to close its window (as if the operator clicked X);
#   2. the backend: asked to shut down gracefully; terminated only after a grace
#      period, and only the recorded process.
# Never touches a database: no table or database is emptied, dropped or changed.
# -Force: if the client does not close within the grace period (for example a
# dialog is open), terminate it. Without -Force it is left open and reported.
[CmdletBinding()]
param([switch]$Force)

. (Join-Path $PSScriptRoot 'DemoCommon.ps1')
Write-Banner 'Stop Demo'

try {
    $owned = Get-OwnedDemoProcesses
    if ($null -eq $owned.State) {
        Write-Ok 'No Demo run is recorded. Nothing to stop.'
        try {
            $port = [int](Get-DemoInstance).backend_port
            if (Test-LoopbackPortOpen $port) {
                Write-Warn2 "Something listens on 127.0.0.1:$port but it was not recorded by Start-DEMO; it is left alone."
            }
        } catch { }
        exit 0
    }

    if ($null -ne $owned.Client) {
        Write-Step ('Asking the Demo client (PID {0}) to close ...' -f $owned.Client.Id)
        [void]$owned.Client.CloseMainWindow()
        if (-not $owned.Client.WaitForExit(20000)) {
            if ($Force) {
                Write-Warn2 'The client did not close within 20 s; terminating it (-Force).'
                try { $owned.Client.Kill(); [void]$owned.Client.WaitForExit(5000) } catch { }
            } else {
                Write-Fail 'The client did not close within 20 s (a dialog may be open). Close it by hand and run Stop-DEMO again, or run Stop-DEMO.cmd -Force.'
                Write-Fail 'The backend is left running so the open client keeps working.'
                exit 1
            }
        }
        Write-Ok 'Demo client closed.'
    } else {
        Write-Ok 'The Demo client is not running.'
    }

    if (-not (Stop-OwnedBackend)) { exit 1 }
    Remove-Item -LiteralPath $RunStateFile -Force -ErrorAction SilentlyContinue
    Write-Ok 'Demo stopped. No database was changed.'
    exit 0
} catch {
    Write-Fail $_.Exception.Message
    exit 1
}
