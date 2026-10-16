# Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
# One-click start. Never proceeds unless every check passes:
#   package files -> Setup done -> not already running -> exact Demo database
#   identity and schema -> Fake-only backend healthy and ready -> client.
# Keep this window open while demonstrating. Closing the Smart Track window
# stops the Demo backend too. Stop-DEMO.cmd stops everything from elsewhere.
[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'DemoCommon.ps1')
Write-Banner 'Start Demo'

$mutex = $null
$exitCode = 1
$transcript = $null
try {
    $mutex = Enter-LifecycleMutex

    New-Item -ItemType Directory -Force -Path $RunLogDir | Out-Null
    $transcript = Join-Path $RunLogDir ('start-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))
    try { Start-Transcript -LiteralPath $transcript -Append | Out-Null } catch { $transcript = $null }

    Assert-CandidatePackage
    Assert-SetupDone
    $instance = Get-DemoInstance
    $port = [int]$instance.backend_port
    $baseUrl = "http://127.0.0.1:$port"

    # --- duplicate start ---------------------------------------------------------
    $owned = Get-OwnedDemoProcesses
    if ($null -ne $owned.Client -or $null -ne $owned.Backend -or $null -ne $owned.BackendInner) {
        throw 'The Demo is already running (see the Smart Track V2 window). Use Stop-DEMO.cmd to stop it first.'
    }
    if ($null -ne $owned.State) {
        Write-Warn2 'A previous Demo run did not end cleanly; its processes are gone. Continuing.'
        Remove-Item -LiteralPath $RunStateFile -Force
    }
    if (Test-LoopbackPortOpen $port) {
        throw "Another program already listens on 127.0.0.1:$port. The Demo will not share or reuse it. Close that program (or re-run Setup-DEMO with -BackendPort <other>)."
    }
    $running = @(Get-Process -Name 'SmartTrack.Client' -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        Write-Warn2 'Another SmartTrack.Client.exe is running (not started by this Demo). It is left alone; make sure you demonstrate in the window this script opens.'
    }

    # --- exact Demo database identity and schema ---------------------------------
    Write-Step "Verifying the Demo database identity and schema ($DemoDatabase on 127.0.0.1:$($instance.db_port)) ..."
    $password = Get-DemoPassword
    $check = Invoke-DemoPython 'demo_check.py' '' $password
    if ($check.ExitCode -ne 0) {
        $password = $null
        throw 'The Demo database identity or schema could not be verified. Nothing was started.'
    }
    Write-Ok 'Demo database identity and schema verified.'

    # --- Fake-only backend --------------------------------------------------------
    Write-Step "Starting the Fake-only backend on $baseUrl ..."
    Remove-Item -LiteralPath $StatusFile, $StopFile -Force -ErrorAction SilentlyContinue
    $psi = New-CleanStartInfo $VenvPython ("-I -B `"" + (Join-Path $DemoDir 'demo_backend.py') + "`" --run-dir `"$RunDir`"") $CandidateRoot
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $backend = [System.Diagnostics.Process]::Start($psi)
    $state = [ordered]@{
        label = $Label; candidate_root = $CandidateRoot; started_at = (Get-Date).ToUniversalTime().ToString('o')
        backend = (Get-ProcessRecord $backend); backend_inner = $null; client = $null
    }
    Write-RunState $state
    $backend.StandardInput.WriteLine($password)
    $backend.StandardInput.Close()
    $password = $null

    $deadline = (Get-Date).AddSeconds(60)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        $status = Read-BackendStatus
        if ($null -ne $status -and $status.state -eq 'refused') {
            $reason = ''
            if ($status.PSObject.Properties.Name -contains 'reason') { $reason = $status.reason }
            throw "The Demo backend refused to start: $reason"
        }
        if ($backend.HasExited) { throw ('The Demo backend exited during startup with code {0}. See {1}' -f (Format-ExitCode $backend.ExitCode), $RunLogDir) }
        if ($null -ne $status -and $status.state -eq 'serving' -and $null -eq $state.backend_inner) {
            $inner = Get-Process -Id ([int]$status.pid) -ErrorAction SilentlyContinue
            $cim = Get-CimInstance Win32_Process -Filter ("ProcessId={0}" -f [int]$status.pid) -ErrorAction SilentlyContinue
            if ($null -ne $inner -and $null -ne $cim -and $cim.CommandLine -like '*demo_backend.py*') {
                $state.backend_inner = Get-ProcessRecord $inner
                Write-RunState $state
            }
        }
        if ($null -ne $status -and $status.state -eq 'serving') {
            if ((Invoke-LoopbackGet "$baseUrl/api/v1/health") -eq 200 -and
                (Invoke-LoopbackGet "$baseUrl/api/v1/health/ready") -eq 200 -and
                (Invoke-LoopbackGet "$baseUrl/api/v1/internal/fake/history-setting") -eq 200) {
                $ready = $true; break
            }
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) { throw 'The Demo backend did not become healthy and ready within 60 s.' }
    Write-Ok 'Backend healthy, database ready, Fake endpoints mounted (Fake mode).'

    # --- Windows client -----------------------------------------------------------
    Write-Step 'Starting the Smart Track V2 client (Fake mode) ...'
    New-Item -ItemType Directory -Force -Path $ClientStateDir | Out-Null
    $cpsi = New-CleanStartInfo $ClientExe '' (Split-Path -Parent $ClientExe)
    $cpsi.EnvironmentVariables['DOTNET_ENVIRONMENT'] = 'Development'
    $cpsi.EnvironmentVariables['SmartTrack__ApiBaseUrl'] = $baseUrl
    $cpsi.EnvironmentVariables['SmartTrack__FakeScanEnabled'] = 'true'
    $cpsi.EnvironmentVariables['SmartTrack__StateDirectory'] = $ClientStateDir
    $client = [System.Diagnostics.Process]::Start($cpsi)
    $state.client = Get-ProcessRecord $client
    Write-RunState $state
    Write-Ok ('Client started (PID {0}).' -f $client.Id)

    Write-Host ''
    Write-Host '------------------------------------------------------------------' -ForegroundColor Cyan
    Write-Host '  DEMO RUNNING. Demonstrate in the "Smart Track V2" window.' -ForegroundColor Cyan
    Write-Host '  Keep THIS window open. Closing the Smart Track window ends the' -ForegroundColor Cyan
    Write-Host '  Demo and stops the backend. Logs:' -ForegroundColor Cyan
    Write-Host "    $RunLogDir" -ForegroundColor Cyan
    Write-Host "    $env:LOCALAPPDATA\SmartTrackV2\logs   (client)" -ForegroundColor Cyan
    Write-Host '------------------------------------------------------------------' -ForegroundColor Cyan

    $client.WaitForExit()
    $code = $client.ExitCode
    if ($code -eq 0) {
        Write-Ok 'The client was closed normally.'
        $exitCode = 0
    } elseif ($code -eq $AccessViolation) {
        Write-Fail ('The client CRASHED with exit code {0} = ACCESS VIOLATION (the known, unresolved 0xC0000005 crash).' -f (Format-ExitCode $code))
        Write-Fail 'Please record: time, what was on screen, the last action, this window, the client log folder and Windows Event Viewer > Application (Application Error / .NET Runtime).'
        $exitCode = 2
    } else {
        Write-Fail ('The client ended with exit code {0}.' -f (Format-ExitCode $code))
        $exitCode = 2
    }
    if (Stop-OwnedBackend) { Remove-Item -LiteralPath $RunStateFile -Force -ErrorAction SilentlyContinue }
} catch {
    Write-Fail $_.Exception.Message
    # Clean up only what this run started, and only a backend: never a client
    # the operator is using, never a database.
    $owned = Get-OwnedDemoProcesses
    if ($null -eq $owned.Client) {
        if (Stop-OwnedBackend) { Remove-Item -LiteralPath $RunStateFile -Force -ErrorAction SilentlyContinue }
    }
    Write-Fail 'The Demo did not start (or did not end cleanly). Nothing in any database was changed by this script.'
    $exitCode = 1
} finally {
    if ($transcript) { try { Stop-Transcript | Out-Null } catch { } }
    Exit-LifecycleMutex $mutex
}
exit $exitCode
