# Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
# One-time Setup for this Windows account. Safe to run again (it never drops anything).
#
#  1. verifies the package files;
#  2. creates the Demo Python environment in %LOCALAPPDATA%\SmartTrackV2-FakeDemo\venv
#     from the bundled, hash-locked wheels (offline);
#  3. asks once for a PostgreSQL administrator login (used only to create the
#     Demo role and database; never stored);
#  4. creates the plain login role smarttrack_fakedemo_user (random password,
#     stored DPAPI-protected for this Windows account only) and the database
#     smarttrack_fakedemo, applies migrations 0001-0008 and loads the approved
#     synthetic data.
[CmdletBinding()]
param(
    [string]$PythonExe = '',
    [int]$DbPort = 5432,
    [int]$BackendPort = 18080,
    [string]$AdminUser = ''
)

. (Join-Path $PSScriptRoot 'DemoCommon.ps1')
Write-Banner 'Demo Setup'

$mutex = $null
try {
    $mutex = Enter-LifecycleMutex
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'A 64-bit Windows is required.' }
    if ($BackendPort -lt 1024 -or $BackendPort -gt 65535 -or $BackendPort -eq $DbPort) { throw 'BackendPort must be 1024-65535 and differ from DbPort.' }
    if ($DbPort -lt 1 -or $DbPort -gt 65535) { throw 'DbPort must be 1-65535.' }
    Assert-CandidatePackage

    $owned = Get-OwnedDemoProcesses
    if ($null -ne $owned.Client -or $null -ne $owned.Backend -or $null -ne $owned.BackendInner) {
        throw 'The Demo is running. Run Stop-DEMO first.'
    }

    # --- Python 3.12 x64 -------------------------------------------------------
    Write-Step 'Looking for Python 3.12 (64-bit) ...'
    $candidates = @()
    if ($PythonExe) { $candidates += $PythonExe }
    $py = Get-Command py.exe -ErrorAction SilentlyContinue
    if ($py) {
        try { $found = & $py.Source -3.12 -I -c 'import sys; print(sys.executable)' 2>$null; if ($LASTEXITCODE -eq 0 -and $found) { $candidates += $found.Trim() } } catch { }
    }
    $candidates += (Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312\python.exe')
    $candidates += 'C:\Program Files\Python312\python.exe'
    $python = $null
    foreach ($c in $candidates) {
        if (-not $c -or -not (Test-Path -LiteralPath $c)) { continue }
        # No double quotes in -c code: Windows PowerShell 5.1 strips them from native arguments.
        try { $v = & $c -I -c 'import sys,struct; print(sys.version_info[0], sys.version_info[1], struct.calcsize(chr(80))*8)' 2>$null } catch { continue }
        if ($LASTEXITCODE -eq 0 -and $v -and "$v".Trim() -eq '3 12 64') { $python = $c; break }
    }
    if (-not $python) { throw 'Python 3.12 (64-bit) was not found. Install it from python.org, or pass -PythonExe <path to python.exe>.' }
    Write-Ok "Python 3.12 x64: $python"

    # --- Demo virtual environment (outside the package) -----------------------
    New-Item -ItemType Directory -Force -Path $StateDir | Out-Null
    $venvOk = $false
    if (Test-Path -LiteralPath $VenvPython) {
        try { $v = & $VenvPython -I -c 'import sys; print(sys.version_info[0], sys.version_info[1])' 2>$null } catch { $v = '' }
        $venvOk = ($LASTEXITCODE -eq 0 -and $v -and "$v".Trim() -eq '3 12')
        if (-not $venvOk) { throw "The existing Demo environment at $VenvDir is not Python 3.12. Rename or remove that folder, then run Setup-DEMO again." }
    }
    if (-not $venvOk) {
        Write-Step "Creating the Demo Python environment at $VenvDir ..."
        & $python -I -m venv $VenvDir
        if ($LASTEXITCODE -ne 0) { throw 'Creating the Python environment failed.' }
    }
    Write-Step 'Installing the pinned backend dependencies from the bundled wheels (offline, hash-checked) ...'
    & $VenvPython -I -m pip install --disable-pip-version-check --no-input --no-index --find-links $WheelDir --require-hashes --only-binary=:all: -r $LockFile -q
    if ($LASTEXITCODE -ne 0) { throw 'Installing the backend dependencies failed.' }
    & $VenvPython -I -m pip check --disable-pip-version-check
    if ($LASTEXITCODE -ne 0) { throw 'The backend dependencies are inconsistent.' }
    Write-Ok 'Backend dependencies installed.'

    # --- PostgreSQL ------------------------------------------------------------
    Write-Step "Checking PostgreSQL on 127.0.0.1:$DbPort ..."
    if (-not (Test-LoopbackPortOpen $DbPort)) { throw "Nothing answers on 127.0.0.1:$DbPort. Start the PostgreSQL service (for example postgresql-x64-18) and run Setup-DEMO again." }
    Write-Ok 'PostgreSQL answers.'

    Write-Host ''
    Write-Host 'Setup needs a PostgreSQL ADMINISTRATOR login ONCE, to create:' -ForegroundColor Cyan
    Write-Host "   role     $DemoRole   (plain login: no superuser, no createdb, no createrole)" -ForegroundColor Cyan
    Write-Host "   database $DemoDatabase   (owned by that role, UTF-8)" -ForegroundColor Cyan
    Write-Host 'Nothing else is created, and nothing is ever dropped. The administrator password is not stored.' -ForegroundColor Cyan
    if (-not $AdminUser) {
        $AdminUser = Read-Host 'PostgreSQL administrator role [postgres]'
        if (-not $AdminUser) { $AdminUser = 'postgres' }
    }
    $adminSecure = Read-Host "Password for PostgreSQL role '$AdminUser'" -AsSecureString
    $adminPlain = [System.Net.NetworkCredential]::new('', $adminSecure).Password

    $demoPassword = New-DemoPassword
    $pending = "$SecretFile.new"
    Save-DemoPassword $demoPassword $pending
    $request = [ordered]@{ admin_user = $AdminUser; admin_password = $adminPlain; demo_password = $demoPassword; db_port = $DbPort; backend_port = $BackendPort } | ConvertTo-Json -Compress
    Write-Step 'Creating / verifying the Demo role and database, migrating, loading synthetic data ...'
    $result = Invoke-DemoPython 'demo_setup_db.py' '' $request
    $request = $null; $adminPlain = $null; $demoPassword = $null
    if ($result.ExitCode -ne 0) {
        Remove-Item -LiteralPath $pending -Force -ErrorAction SilentlyContinue
        throw 'Database setup was refused or failed (see the REFUSED line above). Nothing was dropped.'
    }
    Move-Item -LiteralPath $pending -Destination $SecretFile -Force
    New-Item -ItemType Directory -Force -Path $ClientStateDir, $RunLogDir | Out-Null
    Write-Ok 'Demo database ready. The Demo password is stored DPAPI-protected for this Windows account only.'

    Write-Host ''
    Write-Ok 'Setup complete. Double-click Start-DEMO.cmd to start the Demo.'
    exit 0
} catch {
    Write-Fail $_.Exception.Message
    Write-Fail 'Setup did not complete.'
    exit 1
} finally {
    Exit-LifecycleMutex $mutex
}
