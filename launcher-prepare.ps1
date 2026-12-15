param([Parameter(Mandatory=$true)][string]$Root)
$ErrorActionPreference = 'Stop'
. (Join-Path $Root 'launcher-node.ps1')
Use-LauncherNode $Root
$check = Join-Path $Root 'launcher-preflight.mjs'
& node $check $Root required
if ($LASTEXITCODE) { throw 'Required launcher dependency configuration failed.' }
$packages = @(& node $check $Root alignment)
if ($LASTEXITCODE) { throw 'Could not read profile dependencies.' }
if ($packages.Count) {
    $profileHome = if ($env:DSH_HOME) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }
    $web = Join-Path $profileHome 'profiles\web'
    Write-Host ('Aligning profile dependencies: ' + ($packages -join ', '))
    Push-Location $web
    try {
        & pnpm.cmd add --save-exact @packages
        if ($LASTEXITCODE) { throw 'Could not align the web profile dependencies.' }
    } finally { Pop-Location }
}
& node $check $Root prepare
exit $LASTEXITCODE
