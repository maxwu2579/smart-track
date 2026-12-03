# Smart Track V2 - same-machine deployment: start the backend and the client together; closing the client
# stops the backend gracefully.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File Start-SmartTrack.ps1 -Kind production
#
# 1. starts the client first, in the Production environment with the station API (the client reads its DPAPI
#    station credential itself) and its own state folder; production always supplies Camera and PLC
#    startup approvals. Saved settings still decide whether a real device is selected, and every other
#    PLC write gate remains in force. Its start screen shows at once and stays until the backend is ready
#    (SmartTrack__StartupWaitSeconds), so the operator sees the start right after the double-click;
# 2. meanwhile starts the backend on 127.0.0.1 only (serve --migrate: in that same process it first applies the
#    packaged migrations, idempotent, after verifying the database identity, so the backend starts once, not twice),
#    records it as this launcher's process and waits for health and database readiness. If the backend
#    fails, the client (still on its start screen) is closed and the error is shown;
# 3. when the client exits, writes the stop file and waits for
#    the backend to finish its requests and close its database pool. Only the recorded backend process is
#    ever terminated, and only if it does not stop in time.
#
# -NoClient: the backend only (for clients started separately); it runs until Stop-SmartTrack.ps1.
#
# -TestBench: the separate test entry. The client window also offers the Maintenance and Test Bench (FakeCamera /
# FakePLC controls); without it the window has none. Device modes, approvals and gates are unchanged.
#
# Production always supplies the real-device startup approval values. A real Camera or PLC is used only
# when its saved/configured mode selects it. PLC writes still require FieldInterfaceConfirmed,
# RejectTimeWindowMilliseconds, an unlatched interlock and every other existing write gate.
# Acceptance keeps the explicit -ApproveRealCameraConnection and -ApproveRealPlcWrite switches.
#
# -Gui: started from the desktop shortcut of an installed computer (SmartTrackV2-Setup.exe). Errors are shown in a
# message box, and on the first start of this Windows account a short wizard asks for the Factory and the station;
# the product-managed database (installed by the setup) is then taken over by THIS account (claim-managed), so the
# station credential and database key belong to the daily user, never to the installing administrator.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('production', 'acceptance')][string]$Kind,
    [string]$InstanceName = '',
    [switch]$NoClient,
    [switch]$ApproveRealCameraConnection,
    [switch]$ApproveRealPlcWrite,
    [switch]$TestBench,
    [switch]$Gui,
    [switch]$AutoStart
)

if ($AutoStart -and -not $Gui) { throw '-AutoStart can only be used together with -Gui.' }

. (Join-Path $PSScriptRoot 'SmartTrack.Common.ps1')
if ($Gui) { . (Join-Path $PSScriptRoot 'SmartTrack.Wizard.ps1') }

# The camera image folder that camera-ftp\Setup-CameraFtp.ps1 set up: the one it recorded (for example on D:,
# when C: is short of space), else the default C:\SmartTrackImages. Null when neither exists.
function Get-CameraImageFolder {
    $record = Join-Path $env:ProgramData 'SmartTrackV2\camera-image-folder.txt'
    if (Test-Path -LiteralPath $record -PathType Leaf) {
        try {
            $recorded = ([System.IO.File]::ReadAllText($record)).Trim()
            if ($recorded -and [System.IO.Path]::IsPathRooted($recorded) -and (Test-Path -LiteralPath $recorded -PathType Container)) {
                return $recorded
            }
        } catch {
            # An unreadable record falls back to the default folder.
        }
    }
    if (Test-Path -LiteralPath 'C:\SmartTrackImages' -PathType Container) { return 'C:\SmartTrackImages' }
    return $null
}

try {
    $root = Get-InstanceRoot $Kind $InstanceName
    $mutex = Enter-LifecycleMutex $Kind $InstanceName
} catch {
    $alreadyRunning = $_.Exception.Message -eq "Another Smart Track $Kind launcher is running for this Windows account."
    if ($alreadyRunning -and $AutoStart) { exit 0 }
    if ($alreadyRunning -and $Gui) { Show-SmartTrackInfo $WizardText.AlreadyRunning; exit 0 }
    if ($Gui) { Show-SmartTrackError ($WizardText.StartFailed + "`r`n" + $_.Exception.Message); exit 1 }
    throw
}
$backend = $null
$process = $null  # the client, once started (closed again if the start fails)
try {
    $instanceFile = Join-Path $root 'instance.json'
    # Installed computer: the product-managed database of SmartTrackV2-Setup.exe.
    $machineFile = Join-Path $env:ProgramData 'SmartTrackV2\machine.json'
    if ((Get-Layout).Mode -eq 'installed' -and (Test-Path -LiteralPath $machineFile) -and $Kind -eq 'production' -and -not $InstanceName) {
        if ($AutoStart -and -not (Test-Path -LiteralPath $instanceFile)) {
            Write-LauncherLog $root 'autostart skipped: this Windows account has not completed first-time setup'
            return
        }
        $service = Get-Service -Name 'SmartTrackV2-PostgreSQL' -ErrorAction SilentlyContinue
        if ($AutoStart) {
            $serviceDeadline = [DateTime]::UtcNow.AddSeconds(120)
            while (($null -eq $service -or $service.Status -ne 'Running') -and [DateTime]::UtcNow -lt $serviceDeadline) {
                Start-Sleep -Seconds 2
                $service = Get-Service -Name 'SmartTrackV2-PostgreSQL' -ErrorAction SilentlyContinue
            }
        }
        if ($null -eq $service -or $service.Status -ne 'Running') {
            throw $(if ($Gui) { $WizardText.ServiceDown } else { 'The SmartTrackV2-PostgreSQL service is not running.' })
        }
        if (-not (Test-Path -LiteralPath $instanceFile)) {
            if ($AutoStart) {
                Write-LauncherLog $root 'autostart skipped: this Windows account has not completed first-time setup'
                return
            }
            if (-not $Gui) { throw 'First start of this Windows account: use the desktop shortcut (it asks for the Factory and the station).' }
            $answers = Show-SmartTrackWizard
            if ($null -eq $answers) { return }
            $code = Invoke-Backend (Get-Layout) $root @('claim-managed', '--program-data', (Split-Path $machineFile),
                '--factory-code', $answers.FactoryCode, '--factory-name', $answers.FactoryName,
                '--station-code', $answers.StationCode, '--station-name', $answers.StationName)
            Write-LauncherLog $root "claim-managed exit=$code"
            if ($code -ne 0) { throw ($WizardText.SetupFailed + "`r`n" + $(if ($script:LastBackendRefusal) { $script:LastBackendRefusal } else { "exit $code" })) }
        }
    }
    if (-not (Test-Path -LiteralPath $instanceFile)) {
        if ($AutoStart) {
            Write-LauncherLog $root 'autostart skipped: this Windows account has not completed first-time setup'
            return
        }
        throw "This $Kind installation is not set up (run Setup-SmartTrack.ps1 -Kind $Kind)."
    }
    $instance = Get-Content -LiteralPath $instanceFile -Raw | ConvertFrom-Json
    $port = [int]$instance.backend_port
    $layout = Get-Layout
    if ($Kind -eq 'acceptance') { Write-Warn2 'ACCEPTANCE installation: separate database, synthetic (Fake) scans accepted. Not production.' }
    if (Get-OwnedBackend $root) { throw 'The backend of this installation is already running (Stop-SmartTrack.ps1 stops it).' }

    # The client first: its start screen shows at once and waits for the backend's readiness (StartupWaitSeconds)
    # while the backend starts below.
    if (-not $NoClient) {
        if (-not (Test-Path -LiteralPath $layout.ClientExe)) { throw 'The client was not found.' }
        $state = Join-Path $root 'client-state'
        $clientArgs = @(); if ($TestBench) { $clientArgs = @('--test-bench') }
        $client = New-CleanStartInfo $layout.ClientExe $clientArgs (Split-Path $layout.ClientExe)
        $client.CreateNoWindow = $false
        if ($layout.DotnetRoot) { $client.EnvironmentVariables['DOTNET_ROOT'] = $layout.DotnetRoot }
        $client.EnvironmentVariables['DOTNET_ENVIRONMENT'] = 'Production'
        $client.EnvironmentVariables['SmartTrack__ApiBaseUrl'] = "http://127.0.0.1:$port"
        $client.EnvironmentVariables['SmartTrack__StateDirectory'] = $state
        $client.EnvironmentVariables['SmartTrack__StationCredentialFile'] = Join-Path $state 'station.credential'
        $client.EnvironmentVariables['SmartTrack__StartupWaitSeconds'] = '80'
        # Production always supplies startup approvals. Acceptance still requires its explicit switches.
        # The saved device modes and every other PLC write gate remain unchanged.
        $cameraApproved = $Kind -eq 'production' -or $ApproveRealCameraConnection
        $plcWriteApproved = $Kind -eq 'production' -or $ApproveRealPlcWrite
        if ($cameraApproved) {
            $client.EnvironmentVariables['Camera__RealDeviceConnectionApproved'] = 'true'
            if ($Kind -eq 'production') {
                Write-Warn2 'Production startup approval is present for the Camera; a connection still requires SICK TCP settings and production start.'
            } else {
                Write-Warn2 'Real Camera connection APPROVED for this start (used only if the Camera settings select SICK TCP).'
            }
        }
        if ($plcWriteApproved) {
            $client.EnvironmentVariables['Plc__RealDeviceWriteApproved'] = 'true'
            if ($Kind -eq 'production') {
                Write-Warn2 'Production startup approval is present for PLC writes; MX Component settings and every other write gate are still required.'
            } else {
                Write-Warn2 'Real PLC write APPROVED for this start (used only if the PLC settings select MX Component and every other write gate is met).'
            }
        }
        Write-LauncherLog $root "client approvals camera=$cameraApproved plcWrite=$plcWriteApproved testBench=$([bool]$TestBench)"
        $imageFolder = Get-CameraImageFolder
        if ($Kind -eq 'production' -and $imageFolder) {
            Write-LauncherLog $root "camera image folder $imageFolder"
            $client.EnvironmentVariables['Camera__ImagePreview__Folder'] = $imageFolder
            $client.EnvironmentVariables['Camera__ImagePreview__Match'] = 'ImageNumber'
            $client.EnvironmentVariables['Camera__ImagePreview__MatchTimeoutMilliseconds'] = '8000'
        }
        Write-Step 'Starting the client ...'
        $process = [System.Diagnostics.Process]::Start($client)
        Write-LauncherLog $root "client started pid=$($process.Id)"
    }

    # One backend process applies the packaged migrations (serve --migrate), then serves.
    Write-Step "Starting the backend on 127.0.0.1:$port (applying migrations first) ..."
    $info = New-CleanStartInfo $layout.BackendExe (@($layout.BackendArgs) + @('--instance-root', $root, 'serve', '--migrate', '--parent-pid', "$PID")) $layout.BackendDir
    $backend = [System.Diagnostics.Process]::Start($info)
    Write-Owned $root $backend
    Write-LauncherLog $root "backend started pid=$($backend.Id)"
    # 60 s to become ready, counted again while the migrations (and their pre-migration backup) are still running:
    # they take as long as they take, as the separate migrate step did before.
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while (-not (Test-Health $port '/api/v1/health/ready')) {
        if ($backend.HasExited) {
            $status = Read-BackendStatus $root
            throw ("The backend stopped during start-up" + $(if ($status -and $status.reason) { ": $($status.reason)" } else { '.' }))
        }
        $status = Read-BackendStatus $root
        if ($status -and $status.state -eq 'migrating') { $deadline = [DateTime]::UtcNow.AddSeconds(60) }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'The backend did not become ready in time.' }
        Start-Sleep -Milliseconds 200
    }
    Write-LauncherLog $root 'backend ready'
    Write-Ok "Backend ready ($Kind, installation $($instance.installation_id))"

    if ($NoClient) {
        Write-Ok "Backend running without a client. Stop it with: Stop-SmartTrack.ps1 -Kind $Kind"
        $backend.WaitForExit()
    } else {
        $process.WaitForExit()
        Write-LauncherLog $root "client exited code=$($process.ExitCode)"
        Write-Ok "Client closed (exit code $($process.ExitCode))."
    }
} catch {
    # A failed start: the client opened first is still on its start screen (nothing to save); close it before the message.
    if ($process -and -not $process.HasExited) {
        try { $process.Kill(); $process.WaitForExit(5000) | Out-Null; Write-LauncherLog $root 'client closed: the start failed' } catch { }
    }
    if (-not $Gui) { throw }
    Write-LauncherLog $root "start failed: $($_.Exception.Message)"
    Show-SmartTrackError $(if ($_.Exception.Message.StartsWith($WizardText.SetupFailed) -or $_.Exception.Message -eq $WizardText.ServiceDown) { $_.Exception.Message } else { $WizardText.StartFailed + "`r`n" + $_.Exception.Message })
} finally {
    try { $graceful = Stop-OwnedBackend $root; Write-LauncherLog $root "backend stop graceful=$graceful" } catch { Write-Warn2 $_.Exception.Message }
    $mutex.ReleaseMutex(); $mutex.Dispose()
}
