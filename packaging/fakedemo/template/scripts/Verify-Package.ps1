# Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
# Read-only checks. Changes nothing, starts nothing.
#   - package files against SHA256SUMS.txt, no .env in the package;
#   - whether Setup was completed for this Windows account;
#   - with -CheckDatabase: the exact Demo database identity and schema (read-only).
[CmdletBinding()]
param([switch]$CheckDatabase)

. (Join-Path $PSScriptRoot 'DemoCommon.ps1')
Write-Banner 'Verify Demo package'

try {
    $manifest = Get-Content -LiteralPath (Join-Path $CandidateRoot 'RELEASE_MANIFEST.json') -Raw | ConvertFrom-Json
    Write-Host ("  package        {0}" -f $manifest.package)
    Write-Host ("  version        {0} ({1})" -f $manifest.version, $manifest.channel)
    Write-Host ("  source commit  {0}" -f $manifest.source.commit)
    Write-Host ("  label          {0}" -f $manifest.label)
    Write-Host ''
    Assert-CandidatePackage
    $sumsHash = (Get-FileHash -LiteralPath $SumsFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sumsHash -ne $manifest.checksums.sha256sums_txt_sha256) { throw 'SHA256SUMS.txt does not match RELEASE_MANIFEST.json.' }
    Write-Ok 'SHA256SUMS.txt matches RELEASE_MANIFEST.json.'

    $setup = (Test-Path -LiteralPath $VenvPython) -and (Test-Path -LiteralPath $InstanceFile) -and (Test-Path -LiteralPath $SecretFile)
    if ($setup) { Write-Ok "Setup completed for this Windows account ($StateDir)." } else { Write-Warn2 'Setup has not been completed for this Windows account. Run Setup-DEMO.cmd.' }

    if ($CheckDatabase) {
        if (-not $setup) { throw 'Cannot check the database before Setup.' }
        $password = Get-DemoPassword
        $check = Invoke-DemoPython 'demo_check.py' '' $password
        $password = $null
        if ($check.ExitCode -ne 0) { throw 'The Demo database check failed.' }
        Write-Ok 'Demo database identity and schema verified (read-only).'
    }
    exit 0
} catch {
    Write-Fail $_.Exception.Message
    exit 1
}
