# update-dsh.ps1 - 将 @deepseek-ai/dsh 更新到本目录（E:\DeepSeek Harness GUI）并同步 C 盘 profile
[CmdletBinding()]
param(
  [switch]$Force,      # 跳过版本检查，强制安装 npm 上的最新版
  [switch]$CheckOnly,  # 只检查版本，不安装
  [switch]$Ask,        # 检测到新版本时询问 y/n 再决定是否更新
  [string]$TargetVersion,   # 指定要安装的目标版本（供 DSH-Launcher 调用）
  [switch]$Reinstall   # 重装：先卸载当前版本，再装回同一版本（TargetVersion 可覆盖目标版本）
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if ([string]::IsNullOrEmpty($root)) { $root = Split-Path -Parent $MyInvocation.MyCommand.Path }
$log = Join-Path $root 'update-dsh.log'
$dshHome  = if ($env:DSH_HOME) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }
$profRoot = Join-Path $dshHome 'profiles'
$profAi   = Join-Path $profRoot 'node_modules\@deepseek-ai'
$profileWeb = Join-Path $profRoot 'web'

function Write-Log([string]$m) {
  $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
  Write-Host $line
  try { Add-Content -Path $log -Value $line -Encoding UTF8 } catch {}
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

# 带进度地执行 npm install（显示百分比 + 当前正在下载/安装的文件）
function Invoke-NpmWithProgress {
  param([string]$Label, [string[]]$NpmArgs)
  $node = Get-NodeBin
  $cli  = Get-NpmCli
  if (-not $cli) { throw "未找到 npm-cli.js" }
  # PS 5.1：2>&1 会把 npm 写到 stderr 的 warning（如 npm warn ERESOLVE ...）包装成 ErrorRecord，
  # 沿用脚本级 $ErrorActionPreference='Stop' 时，第一行 warning 就会抛 NativeCommandError 把更新炸断。
  # 本函数内降为 Continue（函数级作用域，返回后调用方仍是 Stop）：
  # warning 照常透传显示，npm 成败一律以 $LASTEXITCODE 判定（npm 真失败时退出码非 0）。
  $ErrorActionPreference = 'Continue'
  $total = 0
  try {
    $dry = (& $node $cli install @NpmArgs --dry-run --json --no-audit --no-fund 2>$null | Out-String)
    if ($dry) { $j = $dry | ConvertFrom-Json; $total = [int]$j.added }
  } catch { $total = 0 }
  Write-Log "[$Label] 开始安装（预计新增包: $total）..."
  $fetchCount = 0; $lastPct = -1
  & $node $cli install @NpmArgs --no-audit --no-fund 2>&1 | ForEach-Object {
    $line = [string]$_
    if ($line -match 'npm warn install-scripts|not yet covered by allowScripts') { return }
    if ($line -match 'Progress: resolved (\d+), reused (\d+), downloaded (\d+), added (\d+)') {
      $res = [int]$Matches[1]; $add = [int]$Matches[4]
      $pct = if ($res -gt 0) { [math]::Round($add * 100 / $res) } else { 0 }
      if ($pct -ne $lastPct) { Write-Host ("[{0}] 进度 {1}%  (已处理 {2}/{3})" -f $Label,$pct,$add,$res) -ForegroundColor Cyan; $lastPct = $pct }
    } elseif ($line -match '^\+?\s*(@?[A-Za-z0-9_\-\.\/]+)@') {
      Write-Host ("[{0}] 正在安装: {1}" -f $Label, $Matches[1]) -ForegroundColor Green
    } elseif ($line -match 'http fetch GET \d+ \S*/([^/]+\.tgz)') {
      $fetchCount++
      if ($total -gt 0 -and $fetchCount -le $total) {
        $pct = [math]::Round($fetchCount * 100 / $total)
        Write-Host ("[{0}] 进度 {1}%  正在下载: {2}  ({3}/{4})" -f $Label,$pct,$Matches[1],$fetchCount,$total) -ForegroundColor Green
      } else {
        Write-Host ("[{0}] 正在下载: {1}  (已下载 {2})" -f $Label,$Matches[1],$fetchCount) -ForegroundColor Green
      }
    } elseif ($line -match '^added (\d+) packages') {
      Write-Host ("[{0}] 完成: {1}" -f $Label,$line.Trim()) -ForegroundColor Green
    } else {
      Write-Host $line
    }
  }
  return $LASTEXITCODE
}

# 检测 dsh web 是否在运行（默认监听 3080；监听中说明 profile 下的文件可能被其占用）
function Test-DshWebRunning {
  try {
    $conns = Get-NetTCPConnection -LocalPort 3080 -State Listen -ErrorAction SilentlyContinue
    if ($conns) { return $true }
  } catch {}
  try {
    $listeners = [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
    foreach ($l in $listeners) { if ($l.Port -eq 3080) { return $true } }
  } catch {}
  return $false
}

# pnpm-workspace.yaml 列表键的幂等 upsert：
# 旧实现用正则要求文件里已存在空键行才能插入，播种文件没有该行时静默 no-op 却报"已放行"（假成功）。
function Add-PnpmWsListItem([string]$WsPath, [string]$Key, [string]$Item) {
  $c = ''
  if (Test-Path $WsPath) { $c = [System.IO.File]::ReadAllText($WsPath, [System.Text.Encoding]::UTF8) }
  else {
    New-Item -ItemType Directory -Path (Split-Path $WsPath -Parent) -Force | Out-Null
    $c = "packages:`n  - .`n`nnodeLinker: hoisted`nautoInstallPeers: false`n"
  }
  if ($c -match "(?m)^\s*-\s*$([regex]::Escape($Item))\s*$") { return $false }   # 已有该项
  if ($c -match "(?m)^$([regex]::Escape($Key))\s*:\s*$") {
    $c = $c -replace "(?m)^($([regex]::Escape($Key))\s*:\s*)$", ('$1' + "`n  - " + $Item)   # 键下插入
  } else {
    if (($c.Length -gt 0) -and -not $c.EndsWith("`n")) { $c += "`n" }
    $c += $Key + ":`n  - " + $Item + "`n"                                                  # 追加整个键
  }
  [System.IO.File]::WriteAllText($WsPath, $c, (New-Object System.Text.UTF8Encoding($false)))
  return $true
}

# 同步 C 盘 profile 的 @deepseek-ai 依赖（用 E 盘新版覆盖），带进度
function Sync-ProfileAi {
  $src = Join-Path $root 'node_modules\@deepseek-ai'
  if (-not (Test-Path $src)) { Write-Log "E 盘 @deepseek-ai 不存在，跳过 profile 同步"; return }
  if (-not (Test-Path $profRoot)) { Write-Log "profile 目录不存在: $profRoot，跳过同步"; return }
  if (Test-DshWebRunning) { throw 'Stop the running Web service before updating its profile.' }
  & node (Join-Path $root 'launcher-preflight.mjs') $root mirror
  if ($LASTEXITCODE) { throw 'DSH profile mirror failed' }
}
# 插件兼容性修复：新版 dsh-settings 删除 installSettingsSection 后，需同步升级 dshmarket
# （版本备份/回滚功能已按需求移除：不再产生 *+Backup 目录）
function Ensure-PluginCompatibility {
  if (-not (Test-Path $profileWeb)) { return }
  $dshSettingsPkg = Join-Path $profAi 'dsh-settings\package.json'
  $dshmarketPkg   = Join-Path $profileWeb 'node_modules\dshmarket\package.json'
  if (-not (Test-Path $dshSettingsPkg) -or -not (Test-Path $dshmarketPkg)) { return }

  $settingsVer = (Read-JsonFile $dshSettingsPkg).version
  # 旧版 dsh-settings（0.1.1-rc.x 及更早）仍导出 installSettingsSection；0.1.2-alpha.x 已删除
  $newSettings = ($settingsVer -match '^0\.1\.2-')
  if (-not $newSettings) { return }

  $mktVer = (Read-JsonFile $dshmarketPkg).version
  Write-Log "检测到 dsh-settings $settingsVer 已移除 installSettingsSection，需同步升级 dshmarket（当前 $mktVer）..."
  # 放行 dshmarket 的发布年龄门禁（幂等 upsert：没有 minimumReleaseAgeExclude 键时整键追加，不再假成功）
  $ws = Join-Path $profileWeb 'pnpm-workspace.yaml'
  if (Add-PnpmWsListItem $ws 'minimumReleaseAgeExclude' 'dshmarket') {
    Write-Log "已放行 dshmarket 的发布年龄门禁。"
  } else {
    Write-Log "dshmarket 已在发布年龄门禁放行列表中。"
  }
  Push-Location $profileWeb
  try {
    # 同理：pnpm 的 stderr warning 在 EAP=Stop + 2>&1 下会误抛 NativeCommandError；
    # 本函数内降为 Continue，按 $LASTEXITCODE 判定成败。
    $ErrorActionPreference = 'Continue'
    & pnpm add dshmarket@latest 2>&1 | ForEach-Object { Write-Host ([string]$_) }
    if ($LASTEXITCODE -eq 0) {
      Write-Log "dshmarket 已升级到最新兼容版。"
    } else {
      Write-Log "dshmarket 升级失败 (exit code $LASTEXITCODE)。"
    }
  } catch {
    Write-Log "dshmarket 升级失败: $($_.Exception.Message)"
  } finally { Pop-Location }
}

Write-Log "==== DeepSeek Harness dsh 更新 ===="
Write-Log "目标目录: $root"
Write-Log "DSH 用户目录: $dshHome"
Write-Log "提示: 更新前请先关闭正在运行的 DSH 窗口。"

# 代理感知（命令行工具不读系统代理：npm/pnpm 只看 HTTP(S)_PROXY）——
# 代理环境下没有这一步，npm view 直接失败 → 误报"已是最新"。
try {
  $proxyUrl = $null
  try {
    $rk = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction Stop
    if ($rk.ProxyEnable -eq 1 -and -not [string]::IsNullOrWhiteSpace([string]$rk.ProxyServer)) {
      $raw = [string]$rk.ProxyServer
      if ($raw -match 'https=([^;]+)')    { $proxyUrl = 'http://' + $Matches[1].Trim() }
      elseif ($raw -match 'http=([^;]+)') { $proxyUrl = 'http://' + $Matches[1].Trim() }
      else                                { $proxyUrl = 'http://' + $raw.Trim() }
    }
  } catch { }
  if ($null -eq $proxyUrl) {
    try {
      $u = [System.Net.WebRequest]::GetSystemWebProxy().GetProxy([Uri]'https://api.github.com')
      if ($u.Host -ne 'api.github.com') { $proxyUrl = $u.AbsoluteUri.TrimEnd('/') }
    } catch { }
  }
  if ($null -ne $proxyUrl) {
    $env:HTTP_PROXY = $proxyUrl; $env:HTTPS_PROXY = $proxyUrl
    $env:http_proxy = $proxyUrl; $env:https_proxy = $proxyUrl
    Write-Log "检测到系统代理 $proxyUrl，已注入 HTTP(S)_PROXY。"
  }
} catch { }

# 1. 本地已安装版本
$pkgPath = Join-Path $root 'node_modules\@deepseek-ai\dsh\package.json'
$local = $null
if (Test-Path $pkgPath) {
  try { $local = (Read-JsonFile $pkgPath).version } catch {}
}
if ($local) { Write-Log "本地版本: $local" } else { Write-Log "本地版本: 未知（可能未安装）" }

# 2. node / npm 可用性
if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw "未找到 node，请先安装 Node.js" }
if (-not (Get-Command npm -ErrorAction SilentlyContinue))  { throw "未找到 npm，请先安装 Node.js/npm" }

# 3. 查询远程最新版本（含 alpha/beta/rc 预发布）
$remote = $null
try {
  Write-Log "正在查询 npm 上的 @deepseek-ai/dsh 全部版本（含预发布）..."
  $versionsJson = (& npm view @deepseek-ai/dsh versions --json 2>$null | Out-String).Trim()
  if ($versionsJson) {
    $tmpFile = Join-Path $env:TEMP ("dsh_versions_" + $PID + ".json")
    [System.IO.File]::WriteAllText($tmpFile, $versionsJson, (New-Object System.Text.UTF8Encoding($false)))
    $code = "const fs=require('fs');const s=require('semver');const v=JSON.parse(fs.readFileSync(process.argv[1],'utf8'));const m=s.rsort(v)[0];process.stdout.write(m||'')"
    Push-Location $root
    $remote = (& node -e $code $tmpFile 2>$null | Out-String).Trim()
    Pop-Location
    Remove-Item $tmpFile -Force -ErrorAction SilentlyContinue
  }
  if ($remote -is [array]) { $remote = $remote[-1] }
  $remote = ([string]$remote).Trim()
} catch {
  Write-Log "查询 npm 失败: $($_.Exception.Message)"
}

if (-not [string]::IsNullOrEmpty($TargetVersion)) { Write-Log "使用指定目标版本: $TargetVersion"; $remote = $TargetVersion }
# 重装模式：目标 = 当前安装版本（或被 TargetVersion 覆盖）；总是执行
if ($Reinstall -and [string]::IsNullOrEmpty($TargetVersion)) {
  if ([string]::IsNullOrEmpty($local)) { Write-Log "重装模式但本地未安装 dsh，无法确定重装版本。退出。"; exit 1 }
  $remote = $local
  Write-Log "重装模式：目标版本 = 当前安装版本 $local"
}
if ([string]::IsNullOrEmpty($remote)) {
  Write-Log "无法获取远程最新版本（需要联网访问 npm registry）。"
  if (-not $Force) {
    Write-Log "未更新。如要离线强制安装（可能因无网络而失败），请运行:  .\update-dsh.ps1 -Force"
    if ($CheckOnly) { exit 0 }
    exit 1
  }
  Write-Log "检测到 -Force，继续尝试 npm install（需要网络）。"
} else {
  Write-Log "远程最新版本: $remote"
}

# 4. 判断是否需要更新
$need = $false
if ($Force) {
  $need = $true
} elseif (-not $local -and $remote) {
  $need = $true
} elseif ($local -and $remote) {
  $cmp = -1
  try {
    Push-Location $root
    & node -e "const s=require('semver');process.exit(s.gt(process.argv[1],process.argv[2])?0:1)" $remote $local 2>$null
    $cmp = $LASTEXITCODE
  } catch { $cmp = -1 } finally { Pop-Location }
  if ($cmp -eq 0) { $need = $true }
  elseif ($cmp -eq 1) { $need = $false }
  else { $need = $true }
}

if (-not [string]::IsNullOrEmpty($TargetVersion)) { $need = $true }
if ($Reinstall) { $need = $true }
if (-not $need) {
  Write-Log "当前已是最新版本: $local。无需更新。"
  Write-Log "==== 结束 ===="
  exit 0
}

if ($CheckOnly) {
  Write-Log "检查结果: 本地=$local, 远程=$remote, 需要更新=$need"
  exit 0
}

if ($Ask) {
  Write-Host ""
  $ans = Read-Host "检测到新版本 $remote（当前 $local）。是否立即更新? [y=更新并继续 / n=跳过，使用当前版本]"
  if ($ans -notmatch '^[yY]') {
    Write-Log "用户选择跳过更新，继续使用当前版本 $local。"
    Write-Log "==== 结束 ===="
    exit 2
  }
  Write-Log "用户确认更新。"
}

# Query the exact target before uninstalling or writing the current installation.
$targetSpec = if ($remote) { "@deepseek-ai/dsh@$remote" } else { '@deepseek-ai/dsh@latest' }
$meta = & (Get-NodeBin) (Get-NpmCli) view $targetSpec version engines --json
if ($LASTEXITCODE) { throw "Cannot query $targetSpec engine requirements" }
$metadata = ($meta | Out-String) | ConvertFrom-Json
if ($metadata -is [string]) { $remote = $metadata } else { $remote = $metadata.version }
if (!$remote) { throw "Cannot determine version of $targetSpec" }
. (Join-Path $root 'launcher-node.ps1')
Use-LauncherNode $root ([string]$metadata.engines.node)
# 5. 规范 package.json（无 name/version 时 npm install 会警告）
Push-Location $root
try {
  $pkg = Read-JsonFile 'package.json'
  if (-not $pkg.name -or -not $pkg.version) {
    Write-Log "为 package.json 补充 name/version/private 字段 ..."
    & npm pkg set name="deepseek-harness-gui" version="1.0.0" private=true
  }
  if (-not $pkg.scripts -or -not $pkg.scripts.start) {
    & npm pkg set scripts.start="dsh web"
  }
} catch {
  Write-Log "补充 package.json 字段失败（可忽略）: $($_.Exception.Message)"
} finally { Pop-Location }

# 6. 安装到 E 盘主程序（带进度）
$installSpec = if ($remote) { "@deepseek-ai/dsh@$remote" } else { "@deepseek-ai/dsh@latest" }
# 重装模式：先卸载当前版本（清掉残留文件），再装回同一版本
if ($Reinstall) {
  Write-Log "重装模式：先卸载当前 @deepseek-ai/dsh ..."
  Push-Location $root
  $unCode = Invoke-NpmWithProgress -Label "卸载" -NpmArgs @('uninstall', '@deepseek-ai/dsh', '--no-audit', '--no-fund')
  Pop-Location
  if ($unCode -ne 0) { Write-Log "[警告] 卸载返回码 $unCode，继续重装（覆盖安装）。" }
}
Write-Log "开始安装 E 盘主程序 $installSpec ..."
Push-Location $root
$npmCode = Invoke-NpmWithProgress -Label "E盘主程序" -NpmArgs @($installSpec, '--save', '--no-audit', '--no-fund')
Pop-Location
if ($npmCode -ne 0) { throw "npm install 失败 (exit code $npmCode)" }
# npm 刚改写过 node_modules——兼容补丁版本戳立即作废（否则快路径误判"已打补丁"，补丁静默丢失）
Remove-Item (Join-Path $root '.dsh-compat-stamp') -Force -ErrorAction SilentlyContinue

# 6.5 Sync @deepseek-ai/dsh-* family to the same target version as the dsh main package
# npm install @deepseek-ai/dsh@<ver> only updates the dsh entry; transitive dsh-* packages
# are declared with ranges like ^0.1.2-alpha.x, so rc.1 also satisfies them and stays stale.
function Sync-DshFamily {
  param([string]$Version)
  $dir = Join-Path $root 'node_modules\@deepseek-ai'
  if (-not (Test-Path $dir)) { Write-Log "E drive @deepseek-ai missing; skip family sync"; return 0 }
  $pkgs = @(Get-ChildItem $dir -Directory | Where-Object { $_.Name -like 'dsh-*' } | ForEach-Object { $_.Name } | Sort-Object)
  if ($pkgs.Count -eq 0) { Write-Log "No dsh-* core packages found; skip family sync"; return 0 }
  $specs = @($pkgs | ForEach-Object { "@deepseek-ai/$_@$Version" })
  Write-Log "Sync @deepseek-ai/dsh-* core packages to $Version ($($specs.Count) packages)..."
  Push-Location $root
  try {
    $allArgs = @($specs)
    $allArgs += '--no-save'
    $allArgs += '--no-audit'
    $allArgs += '--no-fund'
    $code = Invoke-NpmWithProgress -Label "CorePackages" -NpmArgs $allArgs
    return $code
  } finally { Pop-Location }
}

# 6.6 Sync family after main dsh install (fix dsh-subagent etc. staying at rc.1)
$familyTarget = if ($remote) { $remote } else { 'latest' }
$familyCode = Sync-DshFamily -Version $familyTarget
if ($familyCode -ne 0) {
  # 单包缺版本等局部失败不应让整链崩溃（主程序已装好），降级为告警并继续 profile 同步
  Write-Log "[警告] 核心包族同步不完整 (exit code $familyCode)，主程序已更新；继续执行 profile 同步。若启动异常请重试更新。"
}
# 家族同步同样改写了 node_modules → 再次确保版本戳作废
Remove-Item (Join-Path $root '.dsh-compat-stamp') -Force -ErrorAction SilentlyContinue


# 7. 同步 C 盘 profile 的 @deepseek-ai 依赖（带进度）
Sync-ProfileAi

& (Join-Path $root 'launcher-prepare.ps1') -Root $root
if ($LASTEXITCODE) { throw 'DSH runtime preflight failed' }

# 8. 插件兼容性修复（dshmarket 等与新版 dsh-settings 的兼容）
Ensure-PluginCompatibility

# 8.5 版本门禁豁免预授：dsh 升级后，engines.dsh 未覆盖新宿主的插件旧豁免全部失效——
# 在下次启动前重授（不升级插件：升级归启动器更新流程管）。幂等、离线可用。
$repairScript = Join-Path $root 'repair-dsh-install.ps1'
if (Test-Path $repairScript) {
  try { & $repairScript -TargetDir $root -NoUpgrade } catch { Write-Log ("[提示] 版本豁免预授异常（启动时启动器会兜底）: " + $_.Exception.Message) }
}

# 8.6 会话格式离线迁移（手动 update-dsh.cmd 路径也闭环；启动器路径由启动器另行执行，幂等）
$migScript = Join-Path $root 'migrate-sessions.mjs'
$sessDir = Join-Path $dshHome 'sessions'
if ((Test-Path $migScript) -and (Test-Path $sessDir)) {
  Write-Log "迁移历史会话到当前格式 ..."
  Push-Location $root
  try { & node $migScript $sessDir 2>&1 | ForEach-Object { Write-Log ([string]$_) } } finally { Pop-Location }
  if ($LASTEXITCODE -eq 0) { Write-Log "会话迁移完成。" } else { Write-Log "[提示] 个别会话迁移失败（不影响使用）。" }
}

# 9. 验证
$bin = Join-Path $root 'node_modules\@deepseek-ai\dsh\lib\bin.js'
$newVer = '未知'
if (Test-Path $bin) {
  $newVer = (& node $bin --version | Select-Object -Last 1)
}
if ($LASTEXITCODE -ne 0 -or $newVer -ne $remote) { throw "DSH verification failed: expected $remote, got $newVer" }
Write-Log "更新完成。E 盘主程序版本: $newVer"
if (Test-Path (Join-Path $profAi 'dsh\package.json')) {
  try {
    $pv = (Read-JsonFile (Join-Path $profAi 'dsh\package.json')).version
    Write-Log "profile 层 dsh 版本: $pv"
  } catch {}
}
Write-Log "==== 结束 ===="
exit 0
