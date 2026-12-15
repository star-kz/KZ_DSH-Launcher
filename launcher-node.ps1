# Select the same Node for npm, the launcher and DSH child processes.
function Use-LauncherNode([string]$Root, [string]$RequiredRange) {
    $parent = Join-Path $Root 'launcher-runtime'
    $private = Join-Path $parent 'node-v24.22.3-win-x64'
    $check = Join-Path $Root 'launcher-preflight.mjs'
    $system = (Get-Command node.exe -ErrorAction Stop).Source
    foreach ($candidate in @((Join-Path $private 'node.exe'), $system)) {
        if (!(Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
        if ($RequiredRange) { & $candidate $check $Root engine $RequiredRange } else { & $candidate $check $Root engine }
        if ($LASTEXITCODE -eq 0) {
            $env:Path = (Split-Path $candidate) + ';' + $env:Path
            return
        }
    }
    if (![Environment]::Is64BitOperatingSystem -or $env:PROCESSOR_ARCHITECTURE -notmatch 'AMD64') { throw 'Install a Node version matching the reported engine range for this architecture.' }
    $stage = Join-Path $parent ([guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $stage -Force
    $archive = Join-Path $stage 'node.zip'
    try {
        Write-Host 'Downloading official app-local Node v24.22.3 (x64)...'
        $ProgressPreference = 'SilentlyContinue'
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -UseBasicParsing -Uri 'https://nodejs.org/dist/v24.22.3/node-v24.22.3-win-x64.zip' -OutFile $archive
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne 'e612af99f626ab415ea225af6bce5c971feb448cb5cae250bb1c3fa50c5f7d9f') {
            throw 'Downloaded Node archive failed SHA-256 verification.'
        }
        Expand-Archive -LiteralPath $archive -DestinationPath $stage
        $extracted = Join-Path $stage 'node-v24.22.3-win-x64'
        $candidate = Join-Path $extracted 'node.exe'
        if ($RequiredRange) { & $candidate $check $Root engine $RequiredRange } else { & $candidate $check $Root engine }
        if ($LASTEXITCODE) { throw 'Install a newer Node satisfying the DSH engine requirement.' }
        [IO.Directory]::Move($extracted, $private)
        $env:Path = $private + ';' + $env:Path
    } finally { Remove-Item -LiteralPath $stage -Recurse -Force }
}
