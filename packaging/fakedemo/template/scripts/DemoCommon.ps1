# Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
# Shared helpers, dot-sourced by the Setup/Start/Stop/Reset/Verify scripts.
# Windows PowerShell 5.1 compatible. ASCII only.

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$script:Label          = 'INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY'
$script:CandidateRoot  = Split-Path -Parent $PSScriptRoot
$script:DemoDir        = Join-Path $CandidateRoot 'demo'
$script:ClientExe      = Join-Path $CandidateRoot 'client\SmartTrack.Client.exe'
$script:WheelDir       = Join-Path $CandidateRoot 'wheels'
$script:LockFile       = Join-Path $CandidateRoot 'backend\requirements-demo.lock.txt'
$script:SumsFile       = Join-Path $CandidateRoot 'SHA256SUMS.txt'

if (-not $env:LOCALAPPDATA -or -not [System.IO.Path]::IsPathRooted($env:LOCALAPPDATA)) {
    throw 'LOCALAPPDATA is not set to an absolute path.'
}
$script:StateDir       = Join-Path $env:LOCALAPPDATA 'SmartTrackV2-FakeDemo'
$script:VenvDir        = Join-Path $StateDir 'venv'
$script:VenvPython     = Join-Path $VenvDir 'Scripts\python.exe'
$script:InstanceFile   = Join-Path $StateDir 'instance.json'
$script:SecretDir      = Join-Path $StateDir 'secret'
$script:SecretFile     = Join-Path $SecretDir 'demo-db-password.dpapi'
$script:RunDir         = Join-Path $StateDir 'run'
$script:RunLogDir      = Join-Path $RunDir 'logs'
$script:RunStateFile   = Join-Path $RunDir 'run-state.json'
$script:StatusFile     = Join-Path $RunDir 'backend-status.json'
$script:StopFile       = Join-Path $RunDir 'backend.stop'
$script:ClientStateDir = Join-Path $StateDir 'client-state'
$script:BackupDir      = Join-Path $StateDir 'reset-backups'

$script:DemoDatabase   = 'smarttrack_fakedemo'
$script:DemoRole       = 'smarttrack_fakedemo_user'
$script:AccessViolation = -1073741819   # 0xC0000005

function Write-Banner([string]$Title) {
    Write-Host ''
    Write-Host '==================================================================' -ForegroundColor Yellow
    Write-Host "  Smart Track V2 - $Title" -ForegroundColor Yellow
    Write-Host "  $Label" -ForegroundColor Yellow
    Write-Host '  FakeCamera / FakePLC only. No real device is ever contacted.' -ForegroundColor Yellow
    Write-Host '==================================================================' -ForegroundColor Yellow
    Write-Host ''
}

function Write-Step([string]$Text) { Write-Host "[..] $Text" }
function Write-Ok([string]$Text)   { Write-Host "[OK] $Text" -ForegroundColor Green }
function Write-Warn2([string]$Text) { Write-Host "[!!] $Text" -ForegroundColor Yellow }
function Write-Fail([string]$Text) { Write-Host "[XX] $Text" -ForegroundColor Red }

# --- package integrity -------------------------------------------------------

function Test-CandidatePackage {
    # Every file listed in SHA256SUMS.txt must exist with that hash; no .env may exist.
    $problems = New-Object System.Collections.Generic.List[string]
    foreach ($name in @('.env', 'backend\.env')) {
        if (Test-Path -LiteralPath (Join-Path $CandidateRoot $name)) {
            $problems.Add("a '$name' file exists in the package; the Demo never reads one - remove it")
        }
    }
    if (-not (Test-Path -LiteralPath $SumsFile)) {
        $problems.Add('SHA256SUMS.txt is missing')
        return ,$problems
    }
    $count = 0
    foreach ($line in [System.IO.File]::ReadAllLines($SumsFile)) {
        if ($line.Trim().Length -eq 0) { continue }
        if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { $problems.Add('SHA256SUMS.txt has a malformed line'); continue }
        $expected = $Matches[1]; $relative = $Matches[2]
        if ($relative.Contains('..') -or [System.IO.Path]::IsPathRooted($relative)) { $problems.Add("unsafe path in SHA256SUMS.txt"); continue }
        $path = Join-Path $CandidateRoot ($relative -replace '/', '\')
        $count++
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $problems.Add("missing: $relative"); continue }
        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { $problems.Add("modified: $relative") }
    }
    if ($count -lt 50) { $problems.Add('SHA256SUMS.txt lists too few files') }
    return ,$problems
}

function Assert-CandidatePackage {
    Write-Step 'Verifying package files against SHA256SUMS.txt ...'
    $problems = Test-CandidatePackage
    if ($problems.Count -gt 0) {
        foreach ($p in ($problems | Select-Object -First 15)) { Write-Fail $p }
        throw 'The Demo package is incomplete or was modified. Use a fresh copy of the package.'
    }
    Write-Ok 'Package files verified.'
}

# --- local secret ------------------------------------------------------------

function New-DemoPassword {
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return ([Convert]::ToBase64String($bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Save-DemoPassword([string]$Plain, [string]$Path) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    # DPAPI, CurrentUser scope: only this Windows account on this PC can decrypt it.
    $protected = ConvertTo-SecureString -String $Plain -AsPlainText -Force | ConvertFrom-SecureString
    [System.IO.File]::WriteAllText($Path, $protected, [System.Text.Encoding]::ASCII)
}

function Get-DemoPassword {
    if (-not (Test-Path -LiteralPath $SecretFile)) {
        throw 'The Demo database password is not stored for this Windows account. Run Setup-DEMO first.'
    }
    try {
        $secure = ConvertTo-SecureString -String ([System.IO.File]::ReadAllText($SecretFile).Trim())
        return [System.Net.NetworkCredential]::new('', $secure).Password
    } catch {
        throw 'The stored Demo database password cannot be decrypted by this Windows account. Run Setup-DEMO again.'
    }
}

function Assert-SetupDone {
    foreach ($item in @(@($VenvPython, 'the Demo Python environment'), @($InstanceFile, 'the Demo instance file'), @($SecretFile, 'the stored Demo password'))) {
        if (-not (Test-Path -LiteralPath $item[0])) { throw "Setup is not complete ($($item[1]) is missing). Run Setup-DEMO first." }
    }
    if (-not (Test-Path -LiteralPath $ClientExe)) { throw 'The packaged client is missing.' }
}

function Get-DemoInstance {
    $instance = Get-Content -LiteralPath $InstanceFile -Raw | ConvertFrom-Json
    if ($instance.marker -ne 'SMARTTRACK_V2_INTERNAL_FAKE_DEMO' -or $instance.database -ne $DemoDatabase -or $instance.role -ne $DemoRole -or $instance.db_host -ne '127.0.0.1') {
        throw 'The Demo instance file does not describe the Demo database. Run Setup-DEMO again.'
    }
    return $instance
}

# --- child processes ---------------------------------------------------------

function New-CleanStartInfo([string]$FileName, [string]$Arguments, [string]$WorkingDirectory) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FileName
    $psi.Arguments = $Arguments
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    # Nothing inherited may redirect the Demo: backend/test database settings,
    # client settings, PostgreSQL client defaults and Python import overrides.
    $remove = @()
    foreach ($key in @($psi.EnvironmentVariables.Keys)) {
        $k = $key.ToUpperInvariant()
        if ($k.StartsWith('SMARTTRACK') -or $k.StartsWith('STV2_') -or $k.StartsWith('PG') -or
            $k.StartsWith('PYTHON') -or $k -eq 'DOTNET_ENVIRONMENT' -or $k -eq 'ASPNETCORE_ENVIRONMENT' -or
            $k.StartsWith('DOTNET_') -or $k.StartsWith('ASPNETCORE_') -or $k -eq 'VIRTUAL_ENV') {
            $remove += $key
        }
    }
    foreach ($key in $remove) { $psi.EnvironmentVariables.Remove($key) }
    return $psi
}

function Invoke-DemoPython([string]$Script, [string]$Arguments, [string]$StdinText) {
    # Runs a demo\*.py tool isolated (-I: no PYTHON* variables, no user site;
    # -B: no bytecode written into the package). Secrets go on stdin only.
    $psi = New-CleanStartInfo $VenvPython ("-I -B `"" + (Join-Path $DemoDir $Script) + "`" " + $Arguments) $CandidateRoot
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.WriteLine($StdinText)
    $proc.StandardInput.Close()
    $lines = New-Object System.Collections.Generic.List[string]
    while (-not $proc.StandardOutput.EndOfStream) {
        $line = $proc.StandardOutput.ReadLine()
        $lines.Add($line)
        Write-Host "     $line"
    }
    $proc.WaitForExit()
    return [pscustomobject]@{ ExitCode = $proc.ExitCode; Lines = $lines }
}

function Get-ProcessRecord([System.Diagnostics.Process]$Process) {
    $Process.Refresh()
    return [ordered]@{ pid = $Process.Id; start = $Process.StartTime.ToUniversalTime().ToString('o'); path = $Process.Path }
}

function Get-OwnedProcess($Record) {
    # The recorded process, only if the PID still belongs to it (same start time and image).
    if ($null -eq $Record) { return $null }
    $p = Get-Process -Id ([int]$Record.pid) -ErrorAction SilentlyContinue
    if ($null -eq $p) { return $null }
    try {
        if ($p.StartTime.ToUniversalTime().ToString('o') -ne $Record.start) { return $null }
        if ($p.Path -ne $Record.path) { return $null }
    } catch { return $null }
    return $p
}

function Read-RunState {
    if (-not (Test-Path -LiteralPath $RunStateFile)) { return $null }
    try { return Get-Content -LiteralPath $RunStateFile -Raw | ConvertFrom-Json } catch { return $null }
}

function Write-RunState($State) {
    New-Item -ItemType Directory -Force -Path $RunDir | Out-Null
    $tmp = "$RunStateFile.tmp"
    [System.IO.File]::WriteAllText($tmp, ($State | ConvertTo-Json -Depth 5), [System.Text.Encoding]::UTF8)
    Move-Item -LiteralPath $tmp -Destination $RunStateFile -Force
}

function Get-RunStateMember($State, [string]$Name) {
    if ($null -eq $State) { return $null }
    if ($State.PSObject.Properties.Name -contains $Name) { return $State.$Name }
    return $null
}

function Get-OwnedDemoProcesses {
    $state = Read-RunState
    $result = [ordered]@{ State = $state; Client = $null; Backend = $null; BackendInner = $null }
    if ($null -eq $state) { return $result }
    if ((Get-RunStateMember $state 'candidate_root') -ne $CandidateRoot) {
        Write-Warn2 'The recorded Demo run belongs to another copy of the package; its processes are checked by identity only.'
    }
    $result.Client = Get-OwnedProcess (Get-RunStateMember $state 'client')
    $result.Backend = Get-OwnedProcess (Get-RunStateMember $state 'backend')
    $result.BackendInner = Get-OwnedProcess (Get-RunStateMember $state 'backend_inner')
    return $result
}

function Test-LoopbackPortOpen([int]$Port) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $async = $client.BeginConnect('127.0.0.1', $Port, $null, $null)
        if (-not $async.AsyncWaitHandle.WaitOne(500)) { return $false }
        try { $client.EndConnect($async) } catch { return $false }
        return $client.Connected
    } finally { $client.Close() }
}

function Invoke-LoopbackGet([string]$Url) {
    # Direct to 127.0.0.1: no proxy, short timeout. Returns status code (0 = no answer).
    try {
        $request = [System.Net.HttpWebRequest]::Create($Url)
        $request.Proxy = $null
        $request.Timeout = 3000
        $request.Method = 'GET'
        $response = $request.GetResponse()
        $code = [int]$response.StatusCode
        $response.Close()
        return $code
    } catch [System.Net.WebException] {
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode; $_.Exception.Response.Close(); return $code }
        return 0
    }
}

function Read-BackendStatus {
    if (-not (Test-Path -LiteralPath $StatusFile)) { return $null }
    try { return Get-Content -LiteralPath $StatusFile -Raw | ConvertFrom-Json } catch { return $null }
}

function Stop-OwnedBackend([int]$GraceSeconds = 20) {
    # Graceful: the stop file makes the launcher shut the server down and close
    # its pool. Forced termination only of the recorded processes, after the grace period.
    $owned = Get-OwnedDemoProcesses
    if ($null -eq $owned.Backend -and $null -eq $owned.BackendInner) { return $true }
    Write-Step 'Stopping the Demo backend (graceful) ...'
    New-Item -ItemType Directory -Force -Path $RunDir | Out-Null
    [System.IO.File]::WriteAllText($StopFile, 'stop', [System.Text.Encoding]::ASCII)
    $deadline = (Get-Date).AddSeconds($GraceSeconds)
    while ((Get-Date) -lt $deadline) {
        $owned = Get-OwnedDemoProcesses
        if ($null -eq $owned.Backend -and $null -eq $owned.BackendInner) { Write-Ok 'Demo backend stopped.'; return $true }
        Start-Sleep -Milliseconds 500
    }
    Write-Warn2 "The Demo backend did not stop within $GraceSeconds s; terminating only the recorded Demo backend processes."
    foreach ($p in @($owned.Backend, $owned.BackendInner)) {
        if ($null -ne $p) { try { $p.Kill(); $p.WaitForExit(5000) | Out-Null } catch { } }
    }
    $owned = Get-OwnedDemoProcesses
    if ($null -eq $owned.Backend -and $null -eq $owned.BackendInner) { Write-Ok 'Demo backend terminated.'; return $true }
    Write-Fail 'The Demo backend could not be stopped.'
    return $false
}

function Format-ExitCode([int]$Code) {
    return ('{0} (0x{1})' -f $Code, $Code.ToString('X8'))
}

# Held by Start for the whole Demo session, and by Setup and Reset while they
# run: none of them can overlap. Stop never takes it (it must work during a session).
$script:LifecycleMutexName = 'Local\SmartTrackV2-FakeDemo-Lifecycle'

function Enter-LifecycleMutex {
    $m = New-Object System.Threading.Mutex($false, $LifecycleMutexName)
    $got = $false
    try { $got = $m.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
    if (-not $got) { $m.Dispose(); throw 'The Demo is running, or being started, set up or reset in another window. Use Stop-DEMO.cmd first.' }
    return $m
}

function Exit-LifecycleMutex($Mutex) {
    if ($null -ne $Mutex) { try { $Mutex.ReleaseMutex() } catch { }; $Mutex.Dispose() }
}
