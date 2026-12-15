# repair-dsh-install.ps1 —— 版本门禁豁免预授（DSH 修复三件套之一）
#
# 背景判例：dsh 升级后，engines.dsh 未覆盖新宿主版本的插件在 web 启动时被门禁拦下
# （"skipping profile bundle / Plugin x@y is incompatible with dsh z"），豁免又按
# "插件版本 × dsh 版本" 精确绑定、随 dsh 升级全部失效，唯一自动重授路径曾死锁。
# 本脚本把 VM 判例里的手动修复（dsh plugin allow-version）自动化、前置化：
# 在 web 启动前扫描 profile 全部已装插件，engines.dsh 不满足当前 dsh 的一律处理——
# 有兼容新版则升级（可选），否则按精确版本授予豁免。
#
# 调用方：installer.ps1（安装/覆盖安装后）、update-dsh.ps1（更新后）、
#         start-dsh-webui.ps1（传统启动路径启动前）。
# 幂等；不依赖 web 运行；离线可用（升级探测失败自动回落为豁免，豁免本身不联网）。
# 永不以非零退出阻断调用方——修复是尽力而为，失败只告警。
#
# 用法：
#   powershell -File repair-dsh-install.ps1 -TargetDir <DSH安装目录> [-NoUpgrade] [-Quiet]
param(
  [Parameter(Mandatory = $true)][string]$TargetDir,
  [switch]$NoUpgrade,     # 只豁免不升级（update-dsh 链传入：插件升级归启动器更新流程管）
  [switch]$Quiet
)
$ErrorActionPreference = 'Continue'   # native 命令的 stderr 绝不能抛 NativeCommandError

function Log([string]$msg, [string]$color = 'Gray') { if (-not $Quiet) { Write-Host $msg -ForegroundColor $color } }
function Warn([string]$msg) { Write-Host $msg -ForegroundColor Yellow }

# --- 0. 解析目标 ---
$dshCmd = Join-Path $TargetDir 'dsh.cmd'
if (-not (Test-Path $dshCmd)) { Warn "[修复] 找不到 $dshCmd，跳过版本豁免预授。"; exit 0 }
$dshPkgFile = Join-Path $TargetDir 'node_modules\@deepseek-ai\dsh\package.json'
if (-not (Test-Path $dshPkgFile)) { Warn "[修复] 找不到 dsh 包清单，跳过版本豁免预授。"; exit 0 }
$dshVer = $null
try { $dshVer = [string](Get-Content $dshPkgFile -Raw -Encoding UTF8 | ConvertFrom-Json).version } catch { }
if ([string]::IsNullOrWhiteSpace($dshVer)) { Warn '[修复] 读不到 dsh 版本，跳过版本豁免预授。'; exit 0 }

$dshHome = if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }
$profileDir = Join-Path $dshHome 'profiles\web'
$profileNm  = Join-Path $profileDir 'node_modules'
if (-not (Test-Path $profileDir)) { Log "[修复] profile web 尚未创建，无需豁免。"; exit 0 }

# semver 模块：dsh 的传递依赖，随包安装在安装目录的扁平 node_modules 里
$semverDir = Join-Path $TargetDir 'node_modules\semver'
$nodeExe = 'node'
$hasSemver = Test-Path (Join-Path $semverDir 'package.json')
if (-not $hasSemver) { Warn '[修复] 安装目录缺少 semver 模块，无法评估 engines.dsh——跳过（启动器启动时兜底）。'; }
if ($null -eq (Get-Command node -ErrorAction SilentlyContinue)) { Warn '[修复] 找不到 node，跳过版本豁免预授。'; exit 0 }

# --- 1. 枚举已装插件（node_modules 顶层 + @scope 下一层） ---
$plugins = @()
foreach ($dir in Get-ChildItem $profileNm -Directory -ErrorAction SilentlyContinue) {
    if ($dir.Name.StartsWith('@')) {
        foreach ($sub in Get-ChildItem $dir.FullName -Directory -ErrorAction SilentlyContinue) {
            $pj = Join-Path $sub.FullName 'package.json'
            if (Test-Path $pj) { $plugins += ,@(($dir.Name + '/' + $sub.Name), $pj) }
        }
    } else {
        $pj = Join-Path $dir.FullName 'package.json'
        if (Test-Path $pj) { $plugins += ,@($dir.Name, $pj) }
    }
}
if ($plugins.Count -eq 0) { Log '[修复] 未安装任何插件，无需豁免。'; exit 0 }

# --- 2. 收集声明了 engines.dsh 的插件，交给 node+semver 批量评估 ---
# 评估语义与启动器 PluginHealthService.PassesPrereleaseGate 对齐：
# npm 同 tuple 预发布准入 + dsh 特有 "-0 结尾上界同主次即放行" 约定。
$checkList = @()
foreach ($p in $plugins) {
    $name = $p[0]; $pjFile = $p[1]
    try {
        $j = Get-Content $pjFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $range = [string]$j.engines.dsh
        if (-not [string]::IsNullOrWhiteSpace($range)) {
            $checkList += [ordered]@{ name = $name; version = [string]$j.version; range = $range }
        }
    } catch { }
}
if ($checkList.Count -eq 0) { Log '[修复] 没有声明 engines.dsh 的插件，无需豁免。'; exit 0 }

$failing = @()
if ($hasSemver) {
    $jsFile = Join-Path $env:TEMP ("dsh-engines-check-" + $PID + ".cjs")
    $jsonFile = Join-Path $env:TEMP ("dsh-engines-list-" + $PID + ".json")
    $js = @'
const fs = require('fs');
const semver = require(process.argv[2]);
const dshVer = process.argv[3];
// PS 5.1 的 ConvertTo-Json 对单元素数组会退化为对象输出——两种形态都容忍
const rawList = JSON.parse(fs.readFileSync(process.argv[4], 'utf8'));
const list = Array.isArray(rawList) ? rawList : [rawList];
function dshSatisfies(version, range) {
    const v = semver.parse(version);
    if (!v) return false;
    let r;
    try { r = new semver.Range(range); } catch { return false; }   // 范围解析失败 → dsh 视为无法验证并拦截 → 需要豁免
    let numeric = false;
    try { numeric = semver.satisfies(v, r, { includePrerelease: true }); } catch { return false; }
    if (!numeric) return false;
    if (v.prerelease.length === 0) return true;
    for (const set of r.set) for (const c of set) {
        if (!c.value) return true;                                    // 通配比较子放行预发布
        const cv = semver.parse(c.value);
        if (!cv || cv.prerelease.length === 0) continue;
        if (cv.major === v.major && cv.minor === v.minor && cv.patch === v.patch) return true;             // npm 同 tuple
        if (cv.prerelease.length === 1 && String(cv.prerelease[0]) === '0'
            && cv.major === v.major && cv.minor === v.minor) return true;                                  // dsh "-0" 上界约定
    }
    return false;
}
const failing = [];
for (const p of list) { if (!dshSatisfies(dshVer, p.range)) failing.push(p.name); }
process.stdout.write(JSON.stringify(failing));
'@
    try {
        [IO.File]::WriteAllText($jsFile, $js, (New-Object System.Text.UTF8Encoding($false)))
        [IO.File]::WriteAllText($jsonFile, ($checkList | ConvertTo-Json -Depth 4 -Compress), (New-Object System.Text.UTF8Encoding($false)))
        $semArg = ($semverDir -replace '\\', '/')
        $out = (& $nodeExe $jsFile $semArg $dshVer $jsonFile 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($out)) {
            # 注意：PS 5.1 的 ConvertFrom-Json 直接返回 Object[]，外层再套 @() 会得到"数组装数组"
            $failing = ConvertFrom-Json -InputObject $out
        } else {
            Warn '[修复] engines 评估执行失败，保守处理：声明了 engines.dsh 且未豁免的插件一律预授豁免。'
            $failing = @($checkList | ForEach-Object { $_.name })
        }
    } catch {
        Warn ("[修复] engines 评估异常: " + $_.Exception.Message + "，保守处理同上。")
        $failing = @($checkList | ForEach-Object { $_.name })
    } finally {
        Remove-Item $jsFile, $jsonFile -Force -ErrorAction SilentlyContinue
    }
} else {
    $failing = @()   # 无 semver 无法判定：不冤枉任何插件，交给启动器兜底
}
if ($failing.Count -eq 0) { Log '[修复] 全部插件的 engines.dsh 均满足当前 dsh，无需豁免。' 'Green'; exit 0 }

# --- 3. 读现有豁免，避免重复授予 ---
$compatFile = Join-Path $profileDir 'compatibility.json'
$exemptMap = @{}
if (Test-Path $compatFile) {
    try {
        $ex = Get-Content $compatFile -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($prop in $ex.PSObject.Properties) { $exemptMap[$prop.Name] = @($prop.Value) }
    } catch { }
}

# --- 4. 逐个处理：先试升级（可选），不行就按精确版本豁免 ---
$upgraded = 0; $exempted = 0; $failed = 0
foreach ($name in $failing) {
    $pjFile = Join-Path $profileNm (($name -replace '/', '\') + '\package.json')
    $curVer = ''
    try { $curVer = [string](Get-Content $pjFile -Raw -Encoding UTF8 | ConvertFrom-Json).version } catch { continue }
    if ([string]::IsNullOrWhiteSpace($curVer)) { continue }
    $key = $name + '@' + $curVer

    if ($exemptMap.ContainsKey($key) -and (@($exemptMap[$key]) -contains $dshVer)) {
        Log "[修复] $key 已豁免 dsh $dshVer，跳过。"
        continue
    }

    $done = $false
    if (-not $NoUpgrade) {
        # 先试升级：最新版的 engines.dsh 若已覆盖当前 dsh，升级是根治（豁免只是绕门禁）
        Log "[修复] $key 未适配 dsh $dshVer，尝试升级最新版 ..."
        Push-Location $TargetDir
        try { & $dshCmd plugin --profile web add "$name@latest" 2>&1 | Out-Null } catch { } finally { Pop-Location }
        if ($LASTEXITCODE -eq 0) {
            # 重读装后版本与 engines，复评
            try {
                $j2 = Get-Content $pjFile -Raw -Encoding UTF8 | ConvertFrom-Json
                $newRange = [string]$j2.engines.dsh
                $newVer = [string]$j2.version
                if (-not [string]::IsNullOrWhiteSpace($newRange) -and $hasSemver) {
                    [IO.File]::WriteAllText($jsonFile, (@([ordered]@{ name = $name; version = $newVer; range = $newRange }) | ConvertTo-Json -Compress), (New-Object System.Text.UTF8Encoding($false)))
                    $jsFile2 = $jsFile   # 已删除则重写
                    [IO.File]::WriteAllText($jsFile2, $js, (New-Object System.Text.UTF8Encoding($false)))
                    $semArg = ($semverDir -replace '\\', '/')
                    $out2 = (& $nodeExe $jsFile2 $semArg $dshVer $jsonFile 2>$null | Out-String).Trim()
                    Remove-Item $jsFile2, $jsonFile -Force -ErrorAction SilentlyContinue
                    $stillFailing = ($LASTEXITCODE -eq 0) -and (-not [string]::IsNullOrWhiteSpace($out2)) -and ((ConvertFrom-Json -InputObject $out2) -contains $name)
                    if (-not $stillFailing) {
                        Log "[修复] $name 已升级到 $newVer（适配 dsh $dshVer）。" 'Green'
                        $upgraded++
                        $done = $true
                        $curVer = $newVer
                    }
                } elseif ([string]::IsNullOrWhiteSpace($newRange)) {
                    Log "[修复] $name 已升级到 $newVer（新版未声明 engines.dsh，视为适配）。" 'Green'
                    $upgraded++
                    $done = $true
                }
            } catch { }
        }
    }

    if (-not $done) {
        $key = $name + '@' + $curVer
        Log "[修复] 授予精确版本豁免 $key（dsh $dshVer）..."
        Push-Location $TargetDir
        try { & $dshCmd plugin --profile web allow-version "$key" --dsh-version "$dshVer" --accept-risk 2>&1 | Out-Null } catch { } finally { Pop-Location }
        if ($LASTEXITCODE -eq 0) { Log "[修复] 已豁免 $key。" 'Green'; $exempted++ }
        else { Warn "[修复] 豁免失败 $key（exit $LASTEXITCODE）——首次启动时启动器会自动重试。"; $failed++ }
    }
}
Log ("[修复] 版本门禁预授完成：升级 $upgraded 个，豁免 $exempted 个" + $(if ($failed -gt 0) { "，失败 $failed 个（启动时启动器兜底）" } else { '' }) + '。') $(if ($failed -gt 0) { 'Yellow' } else { 'Green' })
exit 0
