# start-dsh-webui.ps1 - 启动 DeepSeek Harness Web UI（先检查更新，再做完整性检测，最后启动）
[CmdletBinding()]
param(
  [switch]$SkipUpdateCheck,   # 跳过更新检查直接启动
  [string[]]$AppArgs          # 透传给 web 的额外参数
)

$ErrorActionPreference = 'Continue'
$root = $PSScriptRoot
if ([string]::IsNullOrEmpty($root)) { $root = Split-Path -Parent $MyInvocation.MyCommand.Path }
$dshHome  = if ($env:DSH_HOME) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }
$profRoot = Join-Path $dshHome 'profiles'
$profAi   = Join-Path $profRoot 'node_modules\@deepseek-ai'
$profileWeb = Join-Path $profRoot 'web'


# ---------- 日志记录（每次启动生成新日志，不覆盖，全部保留） ----------
$logFile = Join-Path $root "DSH-Log.log"
try { Start-Transcript -Path $logFile -Append | Out-Null } catch {}
Write-Host "日志文件: $logFile" -ForegroundColor DarkGray

function Exit-Script([int]$code = 0) {
  try { Stop-Transcript | Out-Null } catch {}
  exit $code
}

# 用 UTF-8 读取 JSON 文件（避免中文/特殊字符导致 ConvertFrom-Json 失败）
function Read-JsonFile([string]$Path) {
  if (-not (Test-Path $Path)) { return $null }
  $text = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
  return ($text | ConvertFrom-Json)
}

function Get-NodeBin { (Get-Command node.exe -ErrorAction SilentlyContinue).Source }
function Get-NpmCli {
  $node = Get-NodeBin
  if (-not $node) { return $null }
  $cli = Join-Path (Split-Path $node) 'node_modules\npm\bin\npm-cli.js'
  if (Test-Path $cli) { return $cli } else { return $null }
}

# ---------- 完整性检测 ----------
function Test-Integrity {
  $problems = @()

  # E 盘关键文件
  $eCritical = @(
    'package.json',
    'package-lock.json',
    'dsh.cmd',
    '启动DSH-WebUI.bat',
    'update-dsh.ps1',
    'start-dsh-webui.ps1',
    'node_modules\.bin\dsh.cmd',
    'node_modules\@deepseek-ai\dsh\package.json',
    'node_modules\@deepseek-ai\dsh\lib\bin.js'
  )
  foreach ($rel in $eCritical) {
    $f = Join-Path $root $rel
    if (-not (Test-Path $f)) { $problems += "[E] 缺失: $rel" }
  }

  # C 盘 profile 关键文件（全新安装时 profile 尚未生成，跳过避免首启误报）
  $cCritical = if (Test-Path $profRoot) { @(
    'profiles\web\package.json',
    'profiles\web\cordis.yml',
    'profiles\web\pnpm-workspace.yaml',
    'profiles\web\pnpm-lock.yaml',
    'profiles\node_modules\@deepseek-ai\dsh\package.json',
    'profiles\node_modules\@deepseek-ai\dsh\lib\bin.js'
  ) } else { @() }
  foreach ($rel in $cCritical) {
    $f = Join-Path $dshHome $rel
    if (-not (Test-Path $f)) { $problems += "[C] 缺失: $rel" }
  }

  # JS 语法检测（损坏检测）
  $jsChecks = @(
    'node_modules\@deepseek-ai\dsh\lib\bin.js'
  )
  foreach ($rel in $jsChecks) {
    $f = Join-Path $root $rel
    if (Test-Path $f) {
      $null = & node --check $f 2>&1
      if ($LASTEXITCODE -ne 0) { $problems += "[E] 损坏(JS语法错误): $rel" }
    }
  }

  # 版本一致性：E 盘 vs profile
  $ev = $null; $cv = $null
  $ep = Join-Path $root 'node_modules\@deepseek-ai\dsh\package.json'
  $cp = Join-Path $profAi 'dsh\package.json'
  if (Test-Path $ep) { try { $ev = (Read-JsonFile $ep).version } catch {} }
  if (Test-Path $cp) { try { $cv = (Read-JsonFile $cp).version } catch {} }
  if ($ev -and $cv -and $ev -ne $cv) {
    $problems += "[版本不一致] E盘=$ev / profile=$cv"
  }

  # 插件兼容性：dshmarket 与新版 dsh-settings
  $dsPkg = Join-Path $profAi 'dsh-settings\package.json'
  $dmPkg = Join-Path $profileWeb 'node_modules\dshmarket\package.json'
  if ((Test-Path $dsPkg) -and (Test-Path $dmPkg)) {
    $dsv = (Read-JsonFile $dsPkg).version
    $dmv = (Read-JsonFile $dmPkg).version
    $newSettings = ($dsv -match '^0\.1\.2-')
    $dmOld = ($dmv -match '^1\.(3[0-7]|38\.0)')
    if ($newSettings -and $dmOld) {
      $problems += "[插件不兼容] dsh-settings=$dsv 已删除 installSettingsSection，但 dshmarket=$dmv 仍依赖它，需升级 dshmarket"
    }
  }

  return $problems
}

# pnpm-workspace.yaml 列表键的幂等 upsert（没有键时整键追加——旧正则实现要求空键行已存在，否则假成功）
function Add-PnpmWsListItem([string]$WsPath, [string]$Key, [string]$Item) {
  $c = ''
  if (Test-Path $WsPath) { $c = [System.IO.File]::ReadAllText($WsPath, [System.Text.Encoding]::UTF8) }
  else {
    New-Item -ItemType Directory -Path (Split-Path $WsPath -Parent) -Force | Out-Null
    $c = "packages:`n  - .`n`nnodeLinker: hoisted`nautoInstallPeers: false`n"
  }
  if ($c -match "(?m)^\s*-\s*$([regex]::Escape($Item))\s*$") { return $false }
  if ($c -match "(?m)^$([regex]::Escape($Key))\s*:\s*$") {
    $c = $c -replace "(?m)^($([regex]::Escape($Key))\s*:\s*)$", ('$1' + "`n  - " + $Item)
  } else {
    if (($c.Length -gt 0) -and -not $c.EndsWith("`n")) { $c += "`n" }
    $c += $Key + ":`n  - " + $Item + "`n"
  }
  [System.IO.File]::WriteAllText($WsPath, $c, (New-Object System.Text.UTF8Encoding($false)))
  return $true
}

# ---------- 修复 ----------
function Repair-E {
  Write-Host "正在修复 E 盘主程序依赖（npm install）..." -ForegroundColor Yellow
  $node = Get-NodeBin; $cli = Get-NpmCli
  if ($cli) {
    Push-Location $root
    & $node $cli install --no-audit --no-fund 2>&1 | ForEach-Object {
      $rl = [string]$_
      if ($rl -match 'npm warn install-scripts|not yet covered by allowScripts') { return }
      Write-Host $rl
    }
    Pop-Location
  }
}
function Repair-C {
  Write-Host "正在修复 C 盘 profile 依赖（pnpm install）..." -ForegroundColor Yellow
  $pnpm = (Get-Command pnpm.cmd -ErrorAction SilentlyContinue).Source
  if (-not $pnpm) { $pnpm = 'pnpm' }
  if (Test-Path $profileWeb) {
    Push-Location $profileWeb
    & $pnpm install 2>&1 | ForEach-Object { Write-Host $_ }
    Pop-Location
  }
  & node (Join-Path $root 'launcher-preflight.mjs') $root mirror
  if ($LASTEXITCODE) { throw 'DSH profile mirror failed' }
  # 插件兼容性：升级 dshmarket
  $dsPkg = Join-Path $profAi 'dsh-settings\package.json'
  $dmPkg = Join-Path $profileWeb 'node_modules\dshmarket\package.json'
  if ((Test-Path $dsPkg) -and (Test-Path $dmPkg)) {
    $dsv = (Read-JsonFile $dsPkg).version
    if ($dsv -match '^0\.1\.2-') {
      Write-Host "升级 dshmarket 以兼容新版 dsh-settings..." -ForegroundColor Yellow
      Add-PnpmWsListItem (Join-Path $profileWeb 'pnpm-workspace.yaml') 'minimumReleaseAgeExclude' 'dshmarket' | Out-Null
      Push-Location $profileWeb
      & $pnpm add dshmarket@latest 2>&1 | ForEach-Object { Write-Host $_ }
      Pop-Location
      Write-Host "dshmarket 升级完成。" -ForegroundColor Green
    }
  }
}

# 新版本预检：dump-config 检查插件树能否正常加载
function Test-NewVersionPreflight {
  $bin = Join-Path $root 'node_modules\@deepseek-ai\dsh\lib\bin.js'
  if (-not (Test-Path $bin)) { return $false }
  Push-Location $root
  $out = & node $bin --profile web --dump-config 2>&1 | Out-String
  $code = $LASTEXITCODE
  Pop-Location
  if ($code -ne 0) { return $false }
  if ($out -match 'SyntaxError|failed to load|does not provide an export|plugin tree failed|Error:') { return $false }
  return $true
}


# ---------- 更新检查（原有流程） ----------
$updateScript = Join-Path $root 'update-dsh.ps1'
$updateCode = 0
if (-not $SkipUpdateCheck -and (Test-Path $updateScript)) {
  Write-Host ""
  Write-Host "==== 更新检查 ====" -ForegroundColor Cyan
  & $updateScript -Ask
  $updateCode = $LASTEXITCODE
  Write-Host ""
  if ($updateCode -eq 2) {
    Write-Host "已跳过更新，将使用当前版本启动。" -ForegroundColor Yellow
  } elseif ($updateCode -eq 1) {
    Write-Host "[警告] 更新检查/更新过程未完成（可能未联网或出错），将使用当前版本启动。" -ForegroundColor Yellow
  } else {
    Write-Host "更新检查完成。" -ForegroundColor Green
  }
} else {
  Write-Host "跳过更新检查，直接进入完整性检测。" -ForegroundColor DarkGray
}

. (Join-Path $root 'launcher-node.ps1')
Use-LauncherNode $root
& (Join-Path $root 'launcher-prepare.ps1') -Root $root
if ($LASTEXITCODE) { Exit-Script 1 }

# ---------- 完整性检测（启动前） ----------
Write-Host ""
Write-Host "==== 文件完整性检测 ====" -ForegroundColor Cyan
$problems = Test-Integrity
if ($problems.Count -gt 0) {
  Write-Host "发现 $($problems.Count) 个问题:" -ForegroundColor Red
  $problems | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
  $ans = Read-Host "是否立即修复? [y=修复并继续 / n=不修复直接启动]"
  if ($ans -match '^[yY]') {
    Write-Host ""
    Write-Host "==== 开始修复 ====" -ForegroundColor Cyan
    Repair-E
    Repair-C
    Write-Host ""
    Write-Host "修复完成，重新检测..." -ForegroundColor Cyan
    $problems2 = Test-Integrity
    if ($problems2.Count -gt 0) {
      Write-Host "仍有 $($problems2.Count) 个问题（可能需联网重装或手动处理）:" -ForegroundColor Red
      $problems2 | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
    } else {
      Write-Host "完整性检测通过。" -ForegroundColor Green
      # 修复后预检：插件树能否正常加载（失败则提示先别启动，避免带着坏树上路）
      if (-not (Test-NewVersionPreflight)) {
        Write-Host "[警告] 修复后插件树预检未通过——建议先别启动，重跑本脚本或改用 启动DSH.bat 让启动器兜底修复。" -ForegroundColor Yellow
        $ans2 = Read-Host "仍要启动吗? [y=强行启动 / 其它=退出]"
        if ($ans2 -notmatch '^[yY]') { Exit-Script 1 }
      }
    }
  } else {
    Write-Host "跳过修复，直接启动（可能报错）。" -ForegroundColor Yellow
  }
} else {
  Write-Host "完整性检测通过。" -ForegroundColor Green
}

# （版本备份/回滚功能已按需求移除：不再检测 *+Backup，也不做回滚询问）

# ---------- 启动前修复三件套（传统启动路径与启动器路径能力对齐） ----------
# 缺了这三步，走 bat 的用户在 dsh 升级后会撞上：旧格式会话 SessionFormatError、
# 版本门禁拦死 required bundle 启动失败（豁免随 dsh 升级全部失效）——全都在启动前就地修掉。
try {
  # 1) 兼容补丁（幂等，版本戳快路径，通常秒退）
  $patchScript = Join-Path $root 'dsh-compat-patch.mjs'
  if (Test-Path $patchScript) {
    & node $patchScript $root 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "[警告] 兼容补丁存在失败项（启动器启动时会重试）" -ForegroundColor Yellow }
  }
  # 2) 版本门禁豁免预授（不升级插件：启动路径不做非预期变更）
  $repairScript = Join-Path $root 'repair-dsh-install.ps1'
  if (Test-Path $repairScript) {
    & $repairScript -TargetDir $root -NoUpgrade -Quiet
  }
} catch {
  Write-Host ("[提示] 启动前修复步骤异常（不阻断启动）: " + $_.Exception.Message) -ForegroundColor Yellow
}


# ---------- 启动 Web UI ----------
$bin = Join-Path $root 'node_modules\@deepseek-ai\dsh\lib\bin.js'
if (-not (Test-Path $bin)) {
  Write-Host "[错误] 未找到 dsh 入口: $bin" -ForegroundColor Red
  Read-Host "按回车键退出"
  Exit-Script 1
}

Write-Host ""
Write-Host "正在启动 DeepSeek Harness Web UI ..." -ForegroundColor Green
& node $bin web @AppArgs
Exit-Script $LASTEXITCODE