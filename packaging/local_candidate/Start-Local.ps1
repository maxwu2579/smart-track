# Packaging candidate only. Does not install, create, migrate or reset databases.
$ErrorActionPreference = 'Stop'
$backend = $null
try {
    Write-Host 'PACKAGING CANDIDATE - NOT PRODUCTION READY. Production scan API unavailable.' -ForegroundColor Yellow
    $exe = Join-Path $PSScriptRoot 'backend\SmartTrack.Backend\SmartTrack.Backend.exe'
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $exe
    $psi.WorkingDirectory = $PSScriptRoot
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    foreach ($key in @($psi.EnvironmentVariables.Keys)) {
        if ($key -match '^(SMARTTRACK|STV2_|PLC__|CAMERA__|PYTHON|DOTNET_|ASPNETCORE_)') {
            $psi.EnvironmentVariables.Remove($key)
        }
    }
    # Only the explicitly supplied local database URL is forwarded; never written to a file.
    if ($env:SMARTTRACK_DATABASE_URL) {
        $db = [uri]$env:SMARTTRACK_DATABASE_URL
        if ($db.Scheme -notin @('postgresql', 'postgresql+psycopg') -or $db.Host -ne '127.0.0.1' -or $db.Query) {
            throw 'Only a PostgreSQL URL on 127.0.0.1 without query options is supported.'
        }
        $psi.EnvironmentVariables['SMARTTRACK_DATABASE_URL'] = $env:SMARTTRACK_DATABASE_URL
    }
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 18081)
    try { $listener.Start() } finally { $listener.Stop() }
    $backend = [System.Diagnostics.Process]::Start($psi)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    $ready = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($backend.HasExited) { throw 'Packaged backend exited. Run its --self-check command for diagnostics.' }
        try {
            $health = Invoke-RestMethod 'http://127.0.0.1:18081/api/v1/health' -TimeoutSec 2
            $ready = $true
            break
        } catch { Start-Sleep -Milliseconds 250 }
    }
    if (-not $ready) { throw 'Backend startup timed out.' }
    $clientInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $clientInfo.FileName = Join-Path $PSScriptRoot 'client\SmartTrack.Client.exe'
    $clientInfo.WorkingDirectory = Join-Path $PSScriptRoot 'client'
    $clientInfo.UseShellExecute = $false
    foreach ($key in @($clientInfo.EnvironmentVariables.Keys)) {
        if ($key -match '^(SMARTTRACK|STV2_|PLC__|CAMERA__|DOTNET_|ASPNETCORE_)') {
            $clientInfo.EnvironmentVariables.Remove($key)
        }
    }
    # Candidate UI only: current Production client requires HTTPS. Backend stays production,
    # with all Fake/configuration routes absent; do not relax application validation.
    $clientInfo.EnvironmentVariables['DOTNET_ENVIRONMENT'] = 'Test'
    $clientInfo.EnvironmentVariables['Plc__Mode'] = 'Fake'
    $clientInfo.EnvironmentVariables['Camera__Mode'] = 'Fake'
    $clientInfo.EnvironmentVariables['SmartTrack__StateDirectory'] = Join-Path $env:LOCALAPPDATA 'SmartTrackV2-LocalPackageCandidate\client-state'
    $client = [System.Diagnostics.Process]::Start($clientInfo)
    $client.WaitForExit()
} finally {
    # Only the process created here is terminated. No global process-name cleanup.
    if ($backend -and -not $backend.HasExited) { $backend.Kill(); $backend.WaitForExit(5000) | Out-Null }
    if ($backend) { $backend.Dispose() }
}
