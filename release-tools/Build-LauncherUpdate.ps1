[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BuildDir,
    [Parameter(Mandatory)][string]$OutDir,
    [string]$CertificateThumbprint = '7280CF4342566A3957566851B819987D1EAB9ED1'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$files = @('DSH-Launcher.exe','DSH-Launcher.dll','DSH-Launcher.deps.json','DSH-Launcher.runtimeconfig.json','launcher-node.ps1','launcher-prepare.ps1','launcher-preflight.mjs','start-dsh-webui.ps1','update-dsh.ps1','migrate-sessions.mjs','repair-dsh-install.ps1','dsh-compat-patch.mjs','session-states.mjs')
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
$pub = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
if ($pub.ToXmlString($false) -ne [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'release-public.xml')).Trim()) { throw 'Signing key does not match launcher public key' }
$tag = 'v' + [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $BuildDir 'DSH-Launcher.dll')).ProductVersion.Split('+')[0]
if ($tag -notmatch '^v\d+\.\d+\.\d+$') { throw "Invalid build version $tag" }
$null = New-Item -ItemType Directory -Force -Path $OutDir
$zipPath = Join-Path $OutDir 'launcher-win-x64.zip'
if (Test-Path -LiteralPath $zipPath) { throw "Use an empty output directory: $zipPath" }
$zip = [IO.Compression.ZipFile]::Open($zipPath, 'Create')
try { foreach ($name in $files) { $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Join-Path $BuildDir $name),$name) } } finally { $zip.Dispose() }
$manifest = [ordered]@{Version=$tag;Sha256=(Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash;Bytes=(Get-Item -LiteralPath $zipPath).Length}
$bytes = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
try { $sig = $key.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1) } finally { $key.Dispose() }
[IO.File]::WriteAllBytes((Join-Path $OutDir 'launcher-update.sig'),$sig)
[IO.File]::WriteAllBytes((Join-Path $OutDir 'launcher-update.json'),$bytes)
$manifest | ConvertTo-Json -Compress
