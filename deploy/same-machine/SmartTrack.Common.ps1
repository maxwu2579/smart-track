# Smart Track V2 - same-machine deployment: shared launcher logic (dot-sourced by the other scripts).
#
# One installation per kind and Windows account:
#   production  -> %LOCALAPPDATA%\SmartTrackV2\instance             database smarttrack_v2
#   acceptance  -> %LOCALAPPDATA%\SmartTrackV2-Acceptance\instance  database smarttrack_v2_acceptance (Fake acceptance only)
#
# The backend and the client are found next to these scripts (installed layout) or in the repository
# (development build). Nothing here reads or prints a password or credential: the backend's management
# command reads the DPAPI-protected database password itself, and the client reads its station credential
# file itself.

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:DefaultBackendPort = @{ production = 18090; acceptance = 18091 }

function Write-Step([string]$Text) { Write-Host "[..] $Text" }
function Write-Ok([string]$Text) { Write-Host "[OK] $Text" -ForegroundColor Green }
function Write-Warn2([string]$Text) { Write-Host "[!!] $Text" -ForegroundColor Yellow }

function Assert-NotPackaged {
    # A process inside a packaged (MSIX) app sees a private, redirected %LOCALAPPDATA%: the instance files would
    # be written into that app's own storage, invisible to every other program, while the database is created
    # for real. Refused, so the installation never splits.
    if (-not ('SmartTrack.PackageIdentity' -as [type])) {
        Add-Type -Namespace SmartTrack -Name PackageIdentity -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern int GetCurrentPackageFullName(ref int length, System.Text.StringBuilder name);
'@
    }
    $length = 0
    $result = [SmartTrack.PackageIdentity]::GetCurrentPackageFullName([ref]$length, $null)
    if ($result -ne 15700) {  # APPMODEL_ERROR_NO_PACKAGE: a normal desktop process
        throw 'This launcher runs inside a packaged app, where Windows redirects the instance folder into that app''s private storage. Run it from a normal PowerShell window.'
    }
}

function Test-InstanceName([string]$Name) {
    if ($Name -and $Name -cnotmatch '^[a-z0-9]{1,16}$') { throw 'InstanceName must be 1 to 16 lowercase letters or digits.' }
}

function Get-InstanceRoot([string]$Kind, [string]$Name = '') {
    Assert-NotPackaged
    Test-InstanceName $Name
    if (-not $env:LOCALAPPDATA -or -not [System.IO.Path]::IsPathRooted($env:LOCALAPPDATA)) { throw 'LOCALAPPDATA is not an absolute path.' }
    $folder = if ($Kind -eq 'production') { 'SmartTrackV2' } else { 'SmartTrackV2-Acceptance' }
    if ($Name) { $folder = "$folder-$Name" }
    return Join-Path (Join-Path $env:LOCALAPPDATA $folder) 'instance'
}

function Get-Layout {
    # Installed layout: backend\SmartTrack.Backend\SmartTrack.Backend.exe and client\SmartTrack.Client.exe next to the scripts.
    $installed = Join-Path $PSScriptRoot 'backend\SmartTrack.Backend\SmartTrack.Backend.exe'
    if (Test-Path -LiteralPath $installed) {
        return [pscustomobject]@{
            Mode = 'installed'; BackendExe = $installed; BackendArgs = @('ops'); BackendDir = Split-Path $installed
            ClientExe = Join-Path $PSScriptRoot 'client\SmartTrack.Client.exe'; DotnetRoot = $null
        }
    }
    $repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
    $python = Join-Path $repo 'backend\.venv\Scripts\python.exe'
    $client = Join-Path $repo 'client\SmartTrack.Client\bin\Debug\net10.0-windows\SmartTrack.Client.exe'
    if (-not (Test-Path -LiteralPath $python)) { throw 'Backend not found (no installed backend and no development environment).' }
    $dotnet = Join-Path $repo '.dotnet'
    return [pscustomobject]@{
        Mode = 'development'; BackendExe = $python; BackendArgs = @('-B', '-m', 'app.ops'); BackendDir = Join-Path $repo 'backend'
        ClientExe = $client; DotnetRoot = $(if (Test-Path -LiteralPath $dotnet) { $dotnet } else { $null })
    }
}

function Join-Arguments([string[]]$Arguments) {
    # Windows command-line quoting for ProcessStartInfo.Arguments. Never used for secrets.
    ($Arguments | ForEach-Object {
        if ($_ -match '[\s"]' -or $_ -eq '') { '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}

function New-CleanStartInfo([string]$FileName, [string[]]$Arguments, [string]$WorkingDirectory) {
    $info = [System.Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FileName
    $info.Arguments = Join-Arguments $Arguments
    $info.WorkingDirectory = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    # No configuration or secret is inherited from this shell.
    foreach ($key in @($info.EnvironmentVariables.Keys)) {
        if ($key -match '^(SMARTTRACK|STV2_|PLC__|CAMERA__|PYTHON|PG|DOTNET_|ASPNETCORE_)') { $info.EnvironmentVariables.Remove($key) }
    }
    return $info
}

function Invoke-Backend([pscustomobject]$Layout, [string]$Root, [string[]]$Command, [string]$StdinLine = $null) {
    # Runs one management command and returns its exit code; output lines are shown as they are (fixed text).
    $info = New-CleanStartInfo $Layout.BackendExe (@($Layout.BackendArgs) + @('--instance-root', $Root) + $Command) $Layout.BackendDir
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.RedirectStandardInput = $true
    # Factory and station names may be Chinese: the backend writes and reads UTF-8 on its pipes.
    $info.EnvironmentVariables['PYTHONIOENCODING'] = 'utf-8'
    $info.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $process = [System.Diagnostics.Process]::Start($info)
    try {
        if ($StdinLine) { $process.StandardInput.WriteLine($StdinLine) }
        $process.StandardInput.Close()
        $errors = $process.StandardError.ReadToEndAsync()
        $script:LastBackendRefusal = $null
        while (-not $process.StandardOutput.EndOfStream) {
            $line = $process.StandardOutput.ReadLine()
            if ($line.StartsWith('REFUSED ')) { $script:LastBackendRefusal = $line.Substring(8) }
            Write-Host ('    ' + $line)
        }
        $process.WaitForExit()
        if ($process.ExitCode -ne 0 -and $process.ExitCode -ne 3) {
            # Unexpected failure: only the last error line, never the whole output (it is the backend's own fixed text).
            $last = ($errors.Result -split "`r?`n" | Where-Object { $_ } | Select-Object -Last 1)
            if ($last) { Write-Warn2 "backend: $last" }
        }
        return $process.ExitCode
    } finally { $process.Dispose() }
}

function Enter-LifecycleMutex([string]$Kind, [string]$Name = '') {
    $mutex = [System.Threading.Mutex]::new($false, "Local\SmartTrackV2-SameMachine-$Kind-$Name")
    try {
        if (-not $mutex.WaitOne(0)) { throw "Another Smart Track $Kind launcher is running for this Windows account." }
    } catch [System.Threading.AbandonedMutexException] { }
    return $mutex
}

function Get-RunFile([string]$Root, [string]$Name) { Join-Path (Join-Path $Root 'run') $Name }

function Read-BackendStatus([string]$Root) {
    $path = Get-RunFile $Root 'backend-status.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try { return Get-Content -LiteralPath $path -Raw | ConvertFrom-Json } catch { return $null }
}

function Write-Owned([string]$Root, [System.Diagnostics.Process]$Process) {
    $record = @{ pid = $Process.Id; started = $Process.StartTime.ToUniversalTime().ToString('o') } | ConvertTo-Json -Compress
    New-Item -ItemType Directory -Force -Path (Join-Path $Root 'run') | Out-Null
    Set-Content -LiteralPath (Get-RunFile $Root 'backend-process.json') -Value $record -Encoding utf8
}

function Get-OwnedBackend([string]$Root) {
    # The backend process this launcher started, only if the PID still belongs to it (same start time).
    $path = Get-RunFile $Root 'backend-process.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try {
        $record = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        $process = Get-Process -Id ([int]$record.pid) -ErrorAction Stop
        if ($process.StartTime.ToUniversalTime().ToString('o') -eq $record.started) { return $process }
    } catch { }
    return $null
}

function Stop-OwnedBackend([string]$Root, [int]$GraceSeconds = 25) {
    $process = Get-OwnedBackend $Root
    if ($null -eq $process) { return $true }
    Write-Step 'Stopping the backend (graceful) ...'
    Set-Content -LiteralPath (Get-RunFile $Root 'backend.stop') -Value 'stop' -Encoding ascii
    if ($process.WaitForExit($GraceSeconds * 1000)) {
        $status = Read-BackendStatus $Root
        Write-Ok ("Backend stopped" + $(if ($status -and $status.state -eq 'stopped') { " ($($status.reason); graceful=$($status.graceful))" } else { '' }))
        return $true
    }
    Write-Warn2 "The backend did not stop within $GraceSeconds s; terminating only the recorded backend process."
    $process.Kill()
    $process.WaitForExit(5000) | Out-Null
    return $false
}

function Test-Health([int]$Port, [string]$Path) {
    try {
        $request = [System.Net.HttpWebRequest]::Create("http://127.0.0.1:$Port$Path")
        $request.Proxy = $null
        $request.Timeout = 2000
        $response = $request.GetResponse()
        $code = [int]$response.StatusCode
        $response.Close()
        return $code -eq 200
    } catch { return $false }
}

function Write-LauncherLog([string]$Root, [string]$Text) {
    $logs = Join-Path $Root 'logs'
    New-Item -ItemType Directory -Force -Path $logs | Out-Null
    Add-Content -LiteralPath (Join-Path $logs 'launcher.log') -Value ("{0:o} {1}" -f [DateTime]::UtcNow, $Text) -Encoding utf8
}
