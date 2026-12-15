$ErrorActionPreference = 'Stop'
$tmp = Join-Path $env:TEMP ('binding-test-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
$results = @()

# ---------- A. Pack-DSH.ps1 symlink resolution ----------
$realPlugin = Join-Path $tmp 'real-plugin'
New-Item -ItemType Directory -Path $realPlugin -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $realPlugin 'package.json'), '{"name":"@k-launcher/dsh-launcher-adapter","version":"1.0.0"}', (New-Object System.Text.UTF8Encoding($false)))
[IO.File]::WriteAllText((Join-Path $realPlugin 'index.js'), '// real', (New-Object System.Text.UTF8Encoding($false)))
$fakeNm = Join-Path $tmp 'fake-profile-nm\@k-launcher'
New-Item -ItemType Directory -Path $fakeNm -Force | Out-Null
New-Item -ItemType SymbolicLink -Path (Join-Path $fakeNm 'dsh-launcher-adapter') -Target $realPlugin | Out-Null

# exact copy of the resolution block in Pack-DSH.ps1
$pkgDirSrc = Join-Path $fakeNm 'dsh-launcher-adapter'
try {
    $srcItem = Get-Item $pkgDirSrc -Force
    if ($srcItem.LinkType) {
        $tg = $srcItem.Target
        if ($tg -and -not [IO.Path]::IsPathRooted($tg)) { $tg = Join-Path $srcItem.Directory.FullName $tg }
        if ($tg -and (Test-Path $tg)) { $pkgDirSrc = $tg }
    }
} catch { }
$copyOut = Join-Path $tmp 'pack-out\@k-launcher\dsh-launcher-adapter'
New-Item -ItemType Directory -Path (Split-Path $copyOut -Parent) -Force | Out-Null
Copy-Item $pkgDirSrc $copyOut -Recurse -Force
$resolvedOk = $pkgDirSrc -eq $realPlugin
$contentOk = (Test-Path (Join-Path $copyOut 'index.js')) -and ((Get-Content (Join-Path $copyOut 'package.json') -Raw) -match '1.0.0')
$notLink = -not (Get-Item $copyOut -Force).LinkType
$results += "[A] resolved-to-real=$resolvedOk copied-real-files=$contentOk copy-is-not-link=$notLink"

# ---------- B. install-extras.ps1 locked-plugin overwrite ----------
$targetDir = Join-Path $tmp 'TargetDir'
$bundledNm = Join-Path $targetDir 'bundled\plugins\node_modules\@k-launcher\dsh-launcher-adapter'
New-Item -ItemType Directory -Path $bundledNm -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $bundledNm 'package.json'), '{"name":"@k-launcher/dsh-launcher-adapter","version":"2.0.0"}', (New-Object System.Text.UTF8Encoding($false)))
[IO.File]::WriteAllText((Join-Path $bundledNm 'index.js'), '// v2 bundled', (New-Object System.Text.UTF8Encoding($false)))
[IO.File]::WriteAllText((Join-Path $targetDir 'bundled\manifest.json'), '{"plugins":[{"name":"@k-launcher/dsh-launcher-adapter","version":"2.0.0"}],"skills":[]}', (New-Object System.Text.UTF8Encoding($false)))

$fakeHome = Join-Path $tmp 'home'
$profNm = Join-Path $fakeHome 'profiles\web\node_modules\@k-launcher\dsh-launcher-adapter'
New-Item -ItemType Directory -Path $profNm -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $profNm 'package.json'), '{"name":"@k-launcher/dsh-launcher-adapter","version":"1.0.0-old"}', (New-Object System.Text.UTF8Encoding($false)))
$profDir = Join-Path $fakeHome 'profiles\web'
[IO.File]::WriteAllText((Join-Path $profDir 'package.json'), '{"name":"dsh-profile-web","dependencies":{},"dsh":{"profile":{"bundles":["@deepseek-ai/dsh-base"]}}}', (New-Object System.Text.UTF8Encoding($false)))

$env:DSH_HOME = $fakeHome
& 'D:\AI_Workplace\DSH Install\install-extras.ps1' -TargetDir $targetDir | Out-Null
$newVer = (Get-Content (Join-Path $profNm 'package.json') -Raw | ConvertFrom-Json).version
$bundles = (Get-Content (Join-Path $profDir 'package.json') -Raw | ConvertFrom-Json).dsh.profile.bundles
$results += "[B] old-version-overwritten-to-v2=$($newVer -eq '2.0.0') bundle-registered=$($bundles -contains '@k-launcher/dsh-launcher-adapter')"

# ---------- C. symlink target must survive overwrite ----------
$victimDir = Join-Path $tmp 'victim-source'
New-Item -ItemType Directory -Path $victimDir -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $victimDir 'index.js'), '// DEV-SOURCE-MUST-SURVIVE', (New-Object System.Text.UTF8Encoding($false)))
Remove-Item $profNm -Recurse -Force
New-Item -ItemType SymbolicLink -Path $profNm -Target $victimDir | Out-Null
& 'D:\AI_Workplace\DSH Install\install-extras.ps1' -TargetDir $targetDir | Out-Null
$victimAlive = (Get-Content (Join-Path $victimDir 'index.js') -Raw) -match 'MUST-SURVIVE'
$dstNowReal = -not (Get-Item $profNm -Force).LinkType -and ((Get-Content (Join-Path $profNm 'package.json') -Raw) -match '2.0.0')
$results += "[C] link-target-survived=$victimAlive dst-became-real-copy=$dstNowReal"

# ---------- D. real profile link types ----------
$realHome = Join-Path $env:USERPROFILE '.dsh'
$lt1 = (Get-Item (Join-Path $realHome 'profiles\web\node_modules\@k-launcher\dsh-launcher-adapter') -Force).LinkType
$lt2 = (Get-Item (Join-Path $realHome 'profiles\web\node_modules\@k-launcher\dsh-auto-continue') -Force).LinkType
$results += "[D] real profile link types: adapter=$lt1 auto-continue=$lt2"

Remove-Item $tmp -Recurse -Force
$results | ForEach-Object { Write-Host $_ }
