# installer.ps1 - DeepSeek Harness 直装器
[CmdletBinding()]
param(
  [string]$InstallDir,  # 可选：直接指定安装目录；Silent 执行实际工作时必填
  [ValidateSet('Prompt', 'Yes', 'No')][string]$InstallCore = 'Prompt',
  [ValidateSet('Prompt', 'Yes', 'No')][string]$InstallSkills = 'Prompt',
  [ValidateSet('Prompt', 'Yes', 'No')][string]$InstallPlugins = 'Prompt',
  [Alias('NonInteractive')][switch]$Silent
)

$ErrorActionPreference = 'Stop'
$scriptDir = $PSScriptRoot
if ([string]::IsNullOrEmpty($scriptDir)) { $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path }

function Wait-InstallerExit {
    if (-not $Silent) { Read-Host "按回车键退出" | Out-Null }
}

function Exit-Installer([int]$Code) {
    Wait-InstallerExit
    exit $Code
}

function Resolve-InstallChoice([string]$Value, [string]$DisplayName, $SavedValue) {
    if ($Value -ne 'Prompt') { return $Value }
    $defaultYes = $true
    if ($null -ne $SavedValue) { $defaultYes = [bool]$SavedValue }
    if ($Silent) { if ($defaultYes) { return 'Yes' } else { return 'No' } }
    $suffix = if ($defaultYes) { '[Y/n]' } else { '[y/N]' }
    while ($true) {
        $answer = Read-Host "是否安装$DisplayName？ $suffix"
        if ([string]::IsNullOrWhiteSpace($answer)) { if ($defaultYes) { return 'Yes' } else { return 'No' } }
        if ($answer.Trim() -match '^(y|yes)$') { return 'Yes' }
        if ($answer.Trim() -match '^(n|no)$') { return 'No' }
        Write-Host "请输入 y 或 n。" -ForegroundColor Yellow
    }
}

function Get-SavedInstallOptions([string]$Target) {
    $result = @{ Skills = $null; Plugins = $null }
    if ([string]::IsNullOrWhiteSpace($Target)) { return $result }
    $file = Join-Path $Target 'dsh-install-manifest.json'
    if (-not (Test-Path -LiteralPath $file)) { return $result }
    try {
        $options = (Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json).options
        if ($null -ne $options) {
            if ($options.PSObject.Properties.Name -contains 'installSkills') { $result.Skills = [bool]$options.installSkills }
            if ($options.PSObject.Properties.Name -contains 'installPlugins') { $result.Plugins = [bool]$options.installPlugins }
        }
    } catch { }
    return $result
}

function Show-InstallDirectoryDialog([string]$Description) {
    Add-Type -AssemblyName System.Windows.Forms | Out-Null
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = $Description
    $dlg.ShowNewFolderButton = $true
    try {
        if ($dlg.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { return $null }
        return $dlg.SelectedPath
    } finally { $dlg.Dispose() }
}

function Invoke-ExtraProcess([string]$Target, [bool]$RepairExtras, [string]$Skills, [string]$Plugins) {
    $extras = Join-Path $scriptDir 'install-extras.ps1'
    if (-not (Test-Path -LiteralPath $extras)) {
        Write-Host "[错误] 找不到附带内容安装器: $extras" -ForegroundColor Red
        return 1
    }
    try {
        # 选择已明确，子进程无需再次询问。始终用 Silent 获取真实失败码；
        # 本函数随后会按外层模式恢复旧交互入口的整体退出码语义。
        & $extras -TargetDir $Target -InstallSkills $Skills -InstallPlugins $Plugins -Repair:$RepairExtras -Silent
        return $LASTEXITCODE
    } catch {
        Write-Host ("[错误] 附带内容安装器执行失败: " + $_.Exception.Message) -ForegroundColor Red
        return 1
    }
}

function Invoke-SelectedExtras([string]$Target, [bool]$RepairExtras) {
    # 分开执行才能区分“技能成功、插件失败”，不会把聚合失败错误地保存为两个 true。
    $skillsOK = $InstallSkills -eq 'No'
    $pluginsOK = $InstallPlugins -eq 'No'
    if ($InstallSkills -eq 'Yes') { $skillsOK = ((Invoke-ExtraProcess $Target $RepairExtras 'Yes' 'No') -eq 0) }
    if ($InstallPlugins -eq 'Yes') { $pluginsOK = ((Invoke-ExtraProcess $Target $RepairExtras 'No' 'Yes') -eq 0) }
    $failed = (($InstallSkills -eq 'Yes') -and (-not $skillsOK)) -or (($InstallPlugins -eq 'Yes') -and (-not $pluginsOK))
    # 旧交互入口尽力而为且整体 exit 0；Silent 的实际请求失败才非零。
    $code = if ($Silent -and $failed) { 1 } else { 0 }
    return [pscustomobject]@{
        ExitCode = $code
        SkillsInstalled = [bool](($InstallSkills -eq 'Yes') -and $skillsOK)
        PluginsInstalled = [bool](($InstallPlugins -eq 'Yes') -and $pluginsOK)
    }
}

function Save-ExtrasOptions([string]$Target, $Result) {
    $file = Join-Path $Target 'dsh-install-manifest.json'
    $data = $null
    if (Test-Path -LiteralPath $file) {
        try { $data = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $data = $null }
    }
    if ($null -eq $data) { $data = [pscustomobject]@{} }
    $options = $null
    if (($null -ne $data.PSObject.Properties['options']) -and ($data.options -is [pscustomobject])) {
        $options = $data.options
    }
    if ($null -eq $options) { $options = [pscustomobject]@{} }
    $options | Add-Member -NotePropertyName installSkills -NotePropertyValue ([bool]$Result.SkillsInstalled) -Force
    $options | Add-Member -NotePropertyName installPlugins -NotePropertyValue ([bool]$Result.PluginsInstalled) -Force
    $data | Add-Member -NotePropertyName options -NotePropertyValue $options -Force
    # extras-only 只合并 options：不改 entries、installedAt，也不创建卸载条目。
    ($data | ConvertTo-Json -Depth 10) | Out-File -FilePath $file -Encoding UTF8 -Force
}

# ---------- 先解析三个独立选择；Silent 无 InstallDir 时只允许 NNN 无操作 ----------
$InstallCore = Resolve-InstallChoice $InstallCore 'DSH 本体（覆盖安装会修复）' $null
if (($InstallCore -eq 'No') -and ($InstallSkills -eq 'No') -and ($InstallPlugins -eq 'No')) {
    Write-Host "本体、技能、插件均选择 No，无需执行任何操作。"
    Exit-Installer 0
}

$target = $InstallDir
if ([string]::IsNullOrWhiteSpace($target) -and $Silent) {
    # 先给 NNN/显式 No 留出无目录成功出口；其余 Silent 实际工作禁止弹目录框。
    $InstallSkills = Resolve-InstallChoice $InstallSkills '预安装技能（Skills）' $null
    $InstallPlugins = Resolve-InstallChoice $InstallPlugins '预安装插件（Plugins）' $null
    if (($InstallCore -eq 'No') -and ($InstallSkills -eq 'No') -and ($InstallPlugins -eq 'No')) {
        Write-Host "本体、技能、插件均选择 No，无需执行任何操作。"
        Exit-Installer 0
    }
    Write-Host "[错误] Silent/NonInteractive 执行实际工作时必须显式提供 -InstallDir。" -ForegroundColor Red
    Exit-Installer 1
}
if ([string]::IsNullOrWhiteSpace($target)) {
    $description = if ($InstallCore -eq 'Yes') {
        '请选择 DSH 的安装目录（非空且不是已有 DSH 时会改用其下的 DeepSeek-Harness 子目录）'
    } else {
        '请选择已有 DSH 的安装目录（本次只补装技能/插件，不覆盖本体）'
    }
    $target = Show-InstallDirectoryDialog $description
    if ([string]::IsNullOrWhiteSpace($target)) { Write-Host "已取消安装。"; exit 0 }
}
try {
    $target = [System.IO.Path]::GetFullPath($target)
} catch {
    Write-Host "[错误] 安装目录路径无效: $target ($($_.Exception.Message))" -ForegroundColor Red
    Exit-Installer 1
}
$pathRoot = [System.IO.Path]::GetPathRoot($target)
if ([string]::IsNullOrEmpty($pathRoot) -or
    (-not $target.Equals($pathRoot, [StringComparison]::OrdinalIgnoreCase))) {
    $target = $target.TrimEnd('\', '/')
}

# ---------- 安全防护：关键位置硬拒绝 ----------
function Get-CriticalPathReason([string]$Path) {
    try { $p = [System.IO.Path]::GetFullPath($Path).TrimEnd('\') } catch { return $null }
    if ($p -match '^[A-Za-z]:$') { return '磁盘根目录' }
    $spots = @(
        @([Environment]::GetFolderPath('Desktop'),     '桌面'),
        @([Environment]::GetFolderPath('MyDocuments'), '文档'),
        @([Environment]::GetFolderPath('UserProfile'), '用户配置文件根目录'),
        @((Join-Path $env:USERPROFILE 'Downloads'),    '下载'),
        @($env:WINDIR,                                 'Windows 系统目录'),
        @(${env:ProgramFiles},                        'Program Files'),
        @(${env:ProgramFiles(x86)},                   'Program Files (x86)')
    )
    foreach ($s in $spots) {
        $c = $s[0]
        if ([string]::IsNullOrWhiteSpace($c)) { continue }
        try { $c = [System.IO.Path]::GetFullPath($c).TrimEnd('\') } catch { continue }
        if ($p.Equals($c, [StringComparison]::OrdinalIgnoreCase)) { return $s[1] }
    }
    return $null
}
$critWhy = Get-CriticalPathReason $target
if ($critWhy) {
    Write-Host "[错误] 不能选择关键位置（$critWhy）: $target" -ForegroundColor Red
    Exit-Installer 1
}

$isRepair = $false
$dshMarkerRel = 'node_modules\@deepseek-ai\dsh\lib\bin.js'
if (($InstallCore -eq 'Yes') -and (Test-Path -LiteralPath $target) -and
    @(Get-ChildItem $target -Force -ErrorAction SilentlyContinue | Select-Object -First 1).Count -gt 0) {
    if (Test-Path -LiteralPath (Join-Path $target $dshMarkerRel)) {
        Write-Host "[提示] 检测到已有 DSH：将覆盖本体；只有此处会自动进入 Repair 模式。" -ForegroundColor Yellow
        $isRepair = $true
    } else {
        $sub = Join-Path $target 'DeepSeek-Harness'
        Write-Host "[提示] 非空目录不是已有 DSH，为避免误删将改用专用子目录: $sub" -ForegroundColor Yellow
        $target = $sub
    }
}

# 已有安装的 options 是 Prompt 默认值；显式 Yes/No 永远优先且不会回读覆盖。
$saved = Get-SavedInstallOptions $target
$InstallSkills = Resolve-InstallChoice $InstallSkills '预安装技能（Skills）' $saved.Skills
$InstallPlugins = Resolve-InstallChoice $InstallPlugins '预安装插件（Plugins）' $saved.Plugins
if (($InstallCore -eq 'No') -and ($InstallSkills -eq 'No') -and ($InstallPlugins -eq 'No')) {
    Write-Host "本体、技能、插件均选择 No，无需执行任何操作。"
    Exit-Installer 0
}

# ---------- extras-only：只读校验先完成，任何失败都不得创建目标/安装运行时/改核心 ----------
if ($InstallCore -eq 'No') {
    $missingCore = -not (Test-Path -LiteralPath (Join-Path $target $dshMarkerRel))
    $missingBundle = -not (Test-Path -LiteralPath (Join-Path $target 'bundled'))
    $requestedExtras = ($InstallSkills -eq 'Yes') -or ($InstallPlugins -eq 'Yes')
    if ($requestedExtras -and ($missingCore -or $missingBundle)) {
        if ($missingCore) { Write-Host "[错误] Core=No 只支持已有有效 DSH 安装，找不到 $dshMarkerRel。" -ForegroundColor Red }
        if ($missingBundle) { Write-Host "[错误] 找不到 $target\bundled；请选择完整安装目录。" -ForegroundColor Red }
        Exit-Installer 1
    }
    Write-Host "仅补装附带内容：Core=No，不覆盖核心、不装运行时、不停进程、不迁移、不写应用注册表。"
    $extrasResult = Invoke-SelectedExtras $target $false   # 关键：已有安装 extras-only 永不触发 Repair 升级
    $extrasCode = $extrasResult.ExitCode
    try {
        Save-ExtrasOptions $target $extrasResult
    } catch {
        Write-Host "[错误] 安装选项写入清单失败: $($_.Exception.Message)" -ForegroundColor Red
        if ($extrasCode -eq 0) { $extrasCode = 1 }
    }
    if ($extrasCode -eq 0) { Write-Host "附带内容补装流程完成。" -ForegroundColor Green }
    Exit-Installer $extrasCode
}

# ---------- Core=Yes 才需要安装包、管理员权限与运行时 ----------
$zip = Join-Path $scriptDir 'dsh-package.zip'
if (-not (Test-Path -LiteralPath $zip)) {
    Write-Host "[错误] 找不到安装包: $zip" -ForegroundColor Red
    Exit-Installer 1
}

# 已在提权前解析全部选择，子进程只接收 Yes/No，不会二次询问。
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "本体安装需要管理员权限，正在请求 UAC 提权 ..." -ForegroundColor Yellow
    $argList = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"",
        '-InstallDir', "`"$target`"",
        '-InstallCore', $InstallCore,
        '-InstallSkills', $InstallSkills,
        '-InstallPlugins', $InstallPlugins
    )
    if ($Silent) { $argList += '-Silent' }
    try {
        $elevated = Start-Process powershell -ArgumentList ($argList -join ' ') -WorkingDirectory $scriptDir -Verb RunAs -Wait -PassThru -ErrorAction Stop
        exit $elevated.ExitCode
    } catch {
        Write-Host "[错误] 提权被取消或失败，安装终止: $($_.Exception.Message)" -ForegroundColor Red
        Exit-Installer 1
    }
}

New-Item -ItemType Directory -Path $target -Force | Out-Null

# ---------- 检查并安装 Node.js 必备环境（用户未安装时自动安装） ----------
function Test-Command([string]$Name) {
    return $null -ne (Get-Command $Name -ErrorAction SilentlyContinue)
}

# ---------- 代理感知：检测系统代理并注入命令行工具（Node/pnpm/npm 只看 HTTP(S)_PROXY，git 只看自己的 http.proxy） ----------
# 背景：用户虚拟机里浏览器能开 GitHub 但安装器下载/安装全失败（api.github.com:443 积极拒绝）——
# 命令行工具不读系统代理。这里把系统代理注入当前进程环境变量（子进程 git/npm/pnpm/dsh 全部继承），
# 并给未配置过的 git 写入 http.proxy。无系统代理时什么都不动（零副作用）。
function Initialize-Proxy {
    $proxyUrl = $null
    # 1) 注册表：HKCU\...\Internet Settings 的 ProxyEnable + ProxyServer
    try {
        $rk = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction Stop
        if ($rk.ProxyEnable -eq 1 -and -not [string]::IsNullOrWhiteSpace([string]$rk.ProxyServer)) {
            $raw = [string]$rk.ProxyServer
            # ProxyServer 两种形态："host:port"（全局）或 "http=h:p;https=h:p;..."（按协议）
            if ($raw -match 'https=([^;]+)')      { $proxyUrl = 'http://' + $Matches[1].Trim() }
            elseif ($raw -match 'http=([^;]+)')   { $proxyUrl = 'http://' + $Matches[1].Trim() }
            else                                  { $proxyUrl = 'http://' + $raw.Trim() }
        }
    } catch { }
    # 2) 兜底：WinHTTP 视角的系统代理（PAC/WPAD 解析结果）
    if ($null -eq $proxyUrl) {
        try {
            $u = [System.Net.WebRequest]::GetSystemWebProxy().GetProxy([Uri]'https://api.github.com')
            # 直连时返回目标 URL 本身；被代理时返回代理地址
            if ($u.Host -ne 'api.github.com') { $proxyUrl = $u.AbsoluteUri.TrimEnd('/') }
        } catch { }
    }
    if ($null -eq $proxyUrl) {
        Write-Host "未检测到系统代理，保持直连。" -ForegroundColor DarkGray
        return
    }
    Write-Host ("检测到系统代理: " + $proxyUrl) -ForegroundColor Green
    # 注入当前进程环境变量——子进程 node/npm/pnpm/git/dsh 全部继承
    $env:HTTP_PROXY  = $proxyUrl
    $env:HTTPS_PROXY = $proxyUrl
    $env:http_proxy  = $proxyUrl   # 部分工具只认小写
    $env:https_proxy = $proxyUrl
    Write-Host "已为当前安装会话注入 HTTP_PROXY / HTTPS_PROXY（node/pnpm/npm/dsh 子进程继承）。" -ForegroundColor Green
    # git 不读环境变量，只认自己的 http.proxy——仅当 git 存在且尚未配置时写入，不覆盖用户已有配置
    if (Test-Command 'git') {
        $cur = ''
        try { $cur = ((& git config --global --get http.proxy 2>$null) | Out-String).Trim() } catch { $cur = '' }
        if ([string]::IsNullOrWhiteSpace($cur)) {
            try {
                & git config --global http.proxy $proxyUrl 2>$null | Out-Null
                Write-Host ("已为 git 配置 http.proxy = " + $proxyUrl) -ForegroundColor Green
            } catch {
                Write-Host ("  [警告] git http.proxy 配置失败: " + $_.Exception.Message) -ForegroundColor Yellow
            }
        } else {
            Write-Host ("git 已配置 http.proxy = " + $cur + "，保持不动。") -ForegroundColor DarkGray
        }
    }
}

# 流式下载（HttpClient）：比 Invoke-WebRequest 快一个量级，按字节精确落盘，自带百分比进度；
# 解决旧版 Invoke-WebRequest 断流/写半文件导致“下载完成却找不到/装不上”的问题。
# 显式走系统代理：PS5.1 的 HttpClient 默认代理不可靠，虚拟机里"浏览器能开网页但安装器下载全失败"就是这个。
function Save-WithProgress([string]$Url, [string]$OutFile, [string]$Name = 'Node.js') {
    Add-Type -AssemblyName System.Net.Http | Out-Null
    $handler = New-Object System.Net.Http.HttpClientHandler
    $handler.AllowAutoRedirect = $true
    $handler.UseProxy = $true
    $handler.Proxy = [System.Net.WebRequest]::GetSystemWebProxy()   # 无代理时返回直连接口，安全
    $handler.UseDefaultCredentials = $true
    $client = New-Object System.Net.Http.HttpClient($handler)
    $client.Timeout = [TimeSpan]::FromMinutes(30)
    try {
        $resp = $client.GetAsync($Url, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).Result
        $resp.EnsureSuccessStatusCode() | Out-Null
        $total = $resp.Content.Headers.ContentLength
        $in = $resp.Content.ReadAsStreamAsync().Result
        $out = [System.IO.File]::Create($OutFile)   # 全量重写，杜绝旧残文件
        try {
            $buf = New-Object byte[] (1MB)
            $read = 0L; $lastPct = -1
            while (($n = $in.Read($buf, 0, $buf.Length)) -gt 0) {
                $out.Write($buf, 0, $n)
                $read += $n
                if ($total -gt 0) {
                    $pct = [int]($read * 100 / $total)
                    if ($pct -ne $lastPct) {
                        $lastPct = $pct
                        Write-Progress -Activity "下载 $Name" -Status "$pct%（$([math]::Round($read/1MB, 1)) MB / $([math]::Round($total/1MB, 1)) MB）" -PercentComplete $pct
                    }
                }
            }
        } finally { $out.Dispose(); $in.Dispose() }
        Write-Progress -Activity "下载 $Name" -Completed
    } finally { $client.Dispose() }
}

function Ensure-Node {
    if (Test-Command 'node') {
        try {
            $v = (& node --version 2>$null) -join ''
            Write-Host "已检测到 Node.js: $v" -ForegroundColor Green
            return
        } catch { }
    }

    Write-Host "未检测到 Node.js，正在尝试自动安装（需要联网，可能需要管理员权限）..." -ForegroundColor Yellow

    # PS 5.1 默认只开 SSL3/TLS1.0，nodejs.org 等站点要求 TLS1.2+，必须先提协议版本
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13 }
    catch { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 }

    $wingetOk = $false
    if (Test-Command 'winget') {
        try {
            Write-Host  "  [1/2] 使用 winget 安装 OpenJS.NodeJS.LTS ..."
            & winget install -e --id OpenJS.NodeJS.LTS --silent --accept-package-agreements --accept-source-agreements
            if ($LASTEXITCODE -eq 0) { $wingetOk = $true }
        } catch { }
    }

    if (-not $wingetOk) {
        $nodeVer  = 'v24.22.1'
        $fileName = "node-$nodeVer-x64.msi"
        $msi      = Join-Path $env:TEMP $fileName
        $mirrors  = @(
            "https://registry.npmmirror.com/-/binary/node/$nodeVer/$fileName",   # 国内镜像优先（快且稳）
            "https://nodejs.org/dist/$nodeVer/$fileName"                          # 官方源兜底
        )

        $downloaded = $false
        foreach ($u in $mirrors) {
            Write-Host "  [2/2] 下载 Node.js $nodeVer：$u"
            try {
                if (Test-Path $msi) { Remove-Item $msi -Force -ErrorAction SilentlyContinue }   # 清掉可能的残缺旧文件
                Save-WithProgress -Url $u -OutFile $msi
                # 下载完成必须验证：文件存在且体积合理（MSI 约 33MB，阈值 20MB 防半文件）
                if ((Test-Path $msi) -and ((Get-Item $msi).Length -gt 20MB)) { $downloaded = $true; break }
                Write-Host "  [警告] 下载不完整（文件缺失或过小），换下一个源 ..." -ForegroundColor Yellow
            } catch {
                Write-Host "  [警告] 该源下载失败: $($_.Exception.Message)" -ForegroundColor Yellow
            }
        }

        if ($downloaded) {
            Write-Host "  下载完成（$([math]::Round((Get-Item $msi).Length/1MB, 1)) MB），开始静默安装 ..."
            $msiLog = Join-Path $env:TEMP 'node-install.log'
            $proc = Start-Process msiexec.exe -ArgumentList "/i `"$msi`" /qn /norestart /l*v `"$msiLog`"" -Wait -PassThru
            if ($proc.ExitCode -ne 0) {
                Write-Host "  [警告] msiexec 安装返回码 $($proc.ExitCode)（日志: $msiLog）" -ForegroundColor Yellow
            }
        } else {
            Write-Host "  [警告] 所有下载源均失败，请检查网络后重试" -ForegroundColor Yellow
        }
    }

    # 刷新当前进程的 PATH（MSI / winget 会修改机器级 PATH，但当前会话读不到）
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user    = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machine;$user"
    # 兜底：PATH 刷新有延迟时直接探测默认安装目录
    if (-not (Test-Command 'node')) {
        $std = 'C:\Program Files\nodejs'
        if (Test-Path (Join-Path $std 'node.exe')) { $env:Path = "$std;$env:Path" }
    }

    if (Test-Command 'node') {
        $v = (& node --version 2>$null) -join ''
        Write-Host "Node.js 安装成功 ($v)。继续安装 DSH ..." -ForegroundColor Green
    } else {
        Write-Host "[警告] 仍未能定位 node.exe，DSH 需要 Node.js 才能运行。" -ForegroundColor Yellow
        Write-Host "        请到 https://nodejs.org 手动安装 Node.js LTS 后重新运行本安装器。" -ForegroundColor Yellow
    }
}

# ---------- 确保 pnpm 可用（dsh plugin add 底层直接调裸 pnpm；Node 自带 npm 但不含 pnpm） ----------
function Ensure-Pnpm {
    if (Test-Command 'pnpm') {
        try {
            $pv = (& pnpm --version 2>$null) -join ''
            Write-Host "已检测到 pnpm: $pv" -ForegroundColor Green
            return
        } catch { }
    }

    if (-not (Test-Command 'npm')) {
        Write-Host "[警告] 未找到 npm，无法自动安装 pnpm（推荐插件联网安装需要 pnpm）。" -ForegroundColor Yellow
        Write-Host "        可稍后手动执行: npm install -g pnpm" -ForegroundColor Yellow
        return
    }

    Write-Host "未检测到 pnpm，正在用 Node 自带的 npm 全局安装（npm install -g pnpm）..." -ForegroundColor Yellow
    try {
        # 国内网络优先走 npmmirror（Node 安装已是双源策略），失败再回退默认 registry
        $ErrorActionPreference = 'Continue'
        & npm install -g pnpm --registry=https://registry.npmmirror.com
        if ($LASTEXITCODE -ne 0) {
            Write-Host "  [提示] npmmirror 源安装 pnpm 失败，回退默认 registry 重试 ..." -ForegroundColor Yellow
            & npm install -g pnpm
            if ($LASTEXITCODE -ne 0) { throw "npm install -g pnpm 返回码 $LASTEXITCODE" }
        }
    } catch {
        Write-Host "  [警告] pnpm 自动安装失败: $($_.Exception.Message)（不阻断主流程；可稍后手动执行 npm install -g pnpm）" -ForegroundColor Yellow
        return
    }

    # 刷新当前进程 PATH（npm 全局目录一般已在用户 PATH，但当前会话可能读不到）
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user    = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machine;$user"
    # 兜底：PATH 刷新有延迟时直接探测 npm 全局 shim 目录
    if (-not (Test-Command 'pnpm')) {
        $npmGlobal = Join-Path $env:APPDATA 'npm'
        if (Test-Path (Join-Path $npmGlobal 'pnpm.cmd')) { $env:Path = "$npmGlobal;$env:Path" }
    }

    if (Test-Command 'pnpm') {
        $pv = (& pnpm --version 2>$null) -join ''
        Write-Host "pnpm 安装成功（pnpm --version = $pv）。" -ForegroundColor Green
    } else {
        Write-Host "  [警告] pnpm 安装后仍未在 PATH 中找到（不阻断主流程；重开终端后执行 npm install -g pnpm 即可）。" -ForegroundColor Yellow
    }
}

# ---------- 确保 git 可用（无条件自检自装：git 不在 PATH 就直接装，不看清单） ----------
# pnpm 安装 github: 来源走 git clone，没装 git 必报 ERR_PNPM_GIT_RESOLVE_FAILED；
# 用户要求：既然无 git 会导致后续无法使用，安装时就应自动为用户安好 git。
function Ensure-Git {
    if (Test-Command 'git') {
        Write-Host "已检测到 git: $((& git --version 2>$null) -join '')" -ForegroundColor Green
        return
    }

    Write-Host "未检测到 git，正在尝试用 winget 安装 Git.Git ..." -ForegroundColor Yellow
    if (Test-Command 'winget') {
        try {
            & winget install -e --id Git.Git --silent --accept-package-agreements --accept-source-agreements
        } catch {
            Write-Host "  [警告] winget 安装 Git 出错: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    } else {
        Write-Host "  [警告] 未找到 winget，无法自动安装 Git。" -ForegroundColor Yellow
    }

    # 刷新当前进程 PATH（winget 修改机器级 PATH，当前会话读不到）+ 兜底探测默认安装目录
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user    = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machine;$user"
    if (-not (Test-Command 'git')) {
        $gitCmdDir = 'C:\Program Files\Git\cmd'
        if (Test-Path (Join-Path $gitCmdDir 'git.exe')) { $env:Path = "$gitCmdDir;$env:Path" }
    }

    if (Test-Command 'git') {
        Write-Host "git 安装成功（$((& git --version 2>$null) -join '')）。" -ForegroundColor Green
    } else {
        Write-Host "[警告] 未能自动安装 git；github: 来源插件将尝试 npm registry 回退，仍可能装不上。" -ForegroundColor Yellow
        Write-Host "       可手动到 https://git-scm.com/download/win 安装 Git 后重新运行本安装器。" -ForegroundColor Yellow
    }
}

# ---------- 检查并安装 .NET Desktop Runtime 10（WPF 图形启动器 DSH-Launcher.exe 需要） ----------
function Ensure-DotNet {
    $has10 = $false
    if (Test-Command 'dotnet') {
        try {
            foreach ($line in (& dotnet --list-runtimes 2>$null)) {
                if ($line -like 'Microsoft.WindowsDesktop.App 10.*') { $has10 = $true; break }
            }
        } catch { }
    }
    # 找不到 dotnet 命令时直接视为缺失
    if ($has10) {
        Write-Host "已检测到 Microsoft.WindowsDesktop.App 10.x（.NET Desktop Runtime 10）" -ForegroundColor Green
        return
    }

    Write-Host "未检测到 .NET Desktop Runtime 10（图形启动器 DSH-Launcher.exe 需要它），正在尝试自动安装 ..." -ForegroundColor Yellow

    # PS 5.1 默认只开 SSL3/TLS1.0，下载前必须先提协议版本
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13 }
    catch { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 }

    $rtUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe'
    $rtExe = Join-Path $env:TEMP 'windowsdesktop-runtime-win-x64.exe'
    $installed = $false
    try {
        if (Test-Path $rtExe) { Remove-Item $rtExe -Force -ErrorAction SilentlyContinue }   # 清掉可能的残缺旧文件
        Write-Host "  下载 .NET Desktop Runtime 10：$rtUrl"
        Save-WithProgress -Url $rtUrl -OutFile $rtExe -Name '.NET Desktop Runtime 10'
        # 下载完成必须验证：文件存在且体积合理（官方安装包约 50MB+，阈值 40MB 防半文件）
        if ((Test-Path $rtExe) -and ((Get-Item $rtExe).Length -gt 40MB)) {
            Write-Host "  下载完成（$([math]::Round((Get-Item $rtExe).Length/1MB, 1)) MB），开始静默安装 ..."
            $proc = Start-Process $rtExe -ArgumentList '/install','/quiet','/norestart' -Wait -PassThru
            if ($proc.ExitCode -eq 0 -or $proc.ExitCode -eq 3010) {
                $installed = $true   # 3010 = 安装成功但需重启（/norestart 下一般不会出现，保险起见视为成功）
            } else {
                Write-Host "  [警告] 安装程序返回码 $($proc.ExitCode)" -ForegroundColor Yellow
            }
        } else {
            Write-Host "  [警告] 下载不完整（文件缺失或小于 40MB）" -ForegroundColor Yellow
        }
    } catch {
        Write-Host "  [警告] 自动安装失败: $($_.Exception.Message)" -ForegroundColor Yellow
    }

    # 装不上不阻断 DSH 安装（只影响图形启动器），quiet 静默安装后不再验证，打印结果即可
    if ($installed) {
        Write-Host "  .NET Desktop Runtime 10 安装完成，图形启动器可正常使用。" -ForegroundColor Green
    } else {
        Write-Host "  [警告] 未能自动安装 .NET Desktop Runtime 10（不影响 DSH 本体，仅影响图形启动器 DSH-Launcher.exe）。" -ForegroundColor Yellow
        Write-Host "         请手动到 https://dotnet.microsoft.com/download/dotnet/10.0 下载安装 .NET Desktop Runtime 10 后再使用图形启动器。" -ForegroundColor Yellow
    }
}

# 代理感知必须最先执行：后续 Ensure-Node/Pnpm/DotNet 的下载、install-extras 的插件安装全部依赖它注入的环境变量
Initialize-Proxy

Ensure-Node
Ensure-Pnpm
Ensure-DotNet

# ---------- 步骤 0：覆盖安装（修复）前停掉运行中的 DSH 进程 ----------
# 不停就解压：运行中的 node 内存映射 .node 原生模块 → Windows 文件锁 → 半解压/删缓存失败/混合版本。
function Stop-DshProcesses([string]$Dir) {
  $killed = @()
  # 1) 3080 端口的 web 服务监听进程
  try {
    Get-NetTCPConnection -LocalPort 3080 -State Listen -ErrorAction SilentlyContinue |
      ForEach-Object { $_.OwningProcess } | Sort-Object -Unique |
      ForEach-Object {
        $p = Get-Process -Id $_ -ErrorAction SilentlyContinue
        if ($p) { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue; $killed += "$($p.ProcessName)($_)" }
      }
  } catch { }
  # 2) 图形启动器
  Get-Process -Name 'DSH-Launcher' -ErrorAction SilentlyContinue | ForEach-Object {
    Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue; $killed += "DSH-Launcher($($_.Id))"
  }
  # 3) 命令行引用安装目录的 node 进程（dsh web / dsh CLI 残留）
  Get-CimInstance Win32_Process -Filter "Name='node.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($Dir, [StringComparison]::OrdinalIgnoreCase) -ge 0 } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue; $killed += "node($($_.ProcessId))" }
  if ($killed.Count -gt 0) {
    Write-Host ("已停止运行中的 DSH 进程: " + ($killed -join ', ') + "，等待句柄释放 ...") -ForegroundColor Yellow
    Start-Sleep -Seconds 3
    # 复查：仍有杀不掉的（权限/卡死）→ 中止安装，不要产出半解压目录
    $left = @()
    try {
      Get-NetTCPConnection -LocalPort 3080 -State Listen -ErrorAction SilentlyContinue |
        ForEach-Object { $left += $_.OwningProcess }
    } catch { }
    if ($left.Count -gt 0) {
      Write-Host "[错误] 3080 端口仍被占用（PID: $($left -join ', ')），无法安全覆盖安装。" -ForegroundColor Red
      Write-Host "       请手动关闭 DSH 后重试。" -ForegroundColor Red
      Wait-InstallerExit
      exit 1
    }
  }
}
if ($isRepair) { Stop-DshProcesses $target }

Write-Host ""
Write-Host "目标安装目录: $target"
Write-Host "正在解压安装包，请稍候 ..."

# 记录安装前的顶层条目，稍后用于生成"本次安装产生"的安装清单
$preEntries = @()
if (Test-Path $target) { $preEntries = @(Get-ChildItem $target -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }) }

# 解压：优先 tar，失败则用 Expand-Archive
$ok = $false
try {
  $ErrorActionPreference = 'Continue'   # tar 的 stderr 不该抛 NativeCommandError
  & tar.exe -xf $zip -C $target
  if ($LASTEXITCODE -eq 0) { $ok = $true } else { Write-Host "tar 解压返回码 $($LASTEXITCODE)，改用 Expand-Archive ..." }
} catch {
  Write-Host "tar 解压失败，改用 Expand-Archive ..."
}
if (-not $ok) {
  # PS5.1 的 Expand-Archive 对 node_modules >260 字符深路径基本必败——失败必须显式中止，
  # 不能留下"安装完成"的半解压目录
  try {
    Expand-Archive -Path $zip -DestinationPath $target -Force -ErrorAction Stop
    $ok = $true
  } catch {
    Write-Host "[错误] 解压不完整: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "       请改用资源管理器/7-Zip 手动把 dsh-package.zip 解压到 $target 后重试。" -ForegroundColor Red
    Wait-InstallerExit
    exit 1
  }
}
# 解压完整性校验：回读 zip 条目数与实际落盘文件数比对（半解压早发现）
try {
  Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction Stop
  $zchk = [IO.Compression.ZipFile]::OpenRead($zip)
  $zipEntries = @($zchk.Entries | Where-Object { -not [string]::IsNullOrEmpty($_.Name) }).Count
  $zchk.Dispose()
  $diskFiles = @(Get-ChildItem $target -Recurse -File -Force -ErrorAction SilentlyContinue).Count
  if ($preEntries.Count -eq 0 -and $diskFiles -lt $zipEntries) {
    Write-Host "[警告] 解压条目数对不上（包内 $zipEntries / 落盘 $diskFiles），安装可能不完整！" -ForegroundColor Yellow
  }
} catch { }

# 验证关键文件
$bin       = Join-Path $target 'node_modules\@deepseek-ai\dsh\lib\bin.js'
$webBat    = Join-Path $target '启动DSH-WebUI.bat'
$start     = Join-Path $target 'start-dsh-webui.ps1'
$update    = Join-Path $target 'update-dsh.ps1'
$launcher   = Join-Path $target 'DSH-Launcher.exe'
$launchBat  = Join-Path $target '启动DSH.bat'
$launchRtc  = Join-Path $target 'DSH-Launcher.runtimeconfig.json'   # 框架依赖型发布缺它 exe 起不来
$launchDeps = Join-Path $target 'DSH-Launcher.deps.json'
$missing = @()
if (-not (Test-Path $bin))       { $missing += 'node_modules\@deepseek-ai\dsh\lib\bin.js' }
if (-not (Test-Path $webBat))    { $missing += '启动DSH-WebUI.bat' }
if (-not (Test-Path $start))     { $missing += 'start-dsh-webui.ps1' }
if (-not (Test-Path $update))    { $missing += 'update-dsh.ps1' }
if (-not (Test-Path $launcher))  { $missing += 'DSH-Launcher.exe' }
if (-not (Test-Path $launchRtc)) { $missing += 'DSH-Launcher.runtimeconfig.json' }
if (-not (Test-Path $launchDeps)) { $missing += 'DSH-Launcher.deps.json' }
if (-not (Test-Path $launchBat)) { $missing += '启动DSH.bat' }

# 读取 dsh 版本号（用于注册表与安装清单）
$dshVer = ''
try {
  $pkgJson = Join-Path $target 'node_modules\@deepseek-ai\dsh\package.json'
  if (Test-Path $pkgJson) { $dshVer = (Get-Content $pkgJson -Raw -Encoding UTF8 | ConvertFrom-Json).version }
} catch { }

# ---------- 升级安装防护：清掉旧 profile 的版本锁定核心包缓存 ----------
# 现场事故：旧 profile 的 profiles\node_modules\@deepseek-ai 缓存着旧版核心包（如 dsh-tools 0.1.2-rc.1），
# 新版安装后首次启动报 "Plugin @deepseek-ai/dsh-tools@... is incompatible with dsh ..." →
# "startup failed: 1 required plugin did not activate"。
# 处理：旧缓存里 dsh 包版本与本次安装的 $dshVer 不一致（或读不到版本，按可疑处理）→ 整个删除，
# 新版首次启动会重新 provisioning；版本相同或缓存不存在则不动。失败只警告。
try {
  # DSH_HOME 校验：指向不存在/不可写位置时，清缓存与注册表记录都会基于错误值——
  # 修正（清除用户级变量、回落 ~/.dsh 默认）比将错就错更安全
  if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) {
    $homeOk = $true
    if (-not (Test-Path $env:DSH_HOME)) {
      try { New-Item -ItemType Directory -Path $env:DSH_HOME -Force -ErrorAction Stop | Out-Null } catch { $homeOk = $false }
    }
    if ($homeOk) {
      $probeFile = Join-Path $env:DSH_HOME ('.write-test-' + [guid]::NewGuid().ToString('N'))
      try { [IO.File]::WriteAllText($probeFile, ''); Remove-Item $probeFile -Force -ErrorAction SilentlyContinue } catch { $homeOk = $false }
    }
    if (-not $homeOk) {
      Write-Host "[修复] DSH_HOME 指向无效/不可写位置 ($env:DSH_HOME)，已清除该用户级环境变量（回落默认 ~/.dsh）。" -ForegroundColor Yellow
      [Environment]::SetEnvironmentVariable('DSH_HOME', $null, 'User')
      $env:DSH_HOME = $null
    }
  }
  $dshHome = if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }
  $coreCache = Join-Path $dshHome 'profiles\node_modules\@deepseek-ai'
  $coreDshPkg = Join-Path $coreCache 'dsh\package.json'
  if (Test-Path $coreCache) {
    $oldCoreVer = $null
    try {
      if (Test-Path $coreDshPkg) { $oldCoreVer = (Get-Content $coreDshPkg -Raw -Encoding UTF8 | ConvertFrom-Json).version }
    } catch { $oldCoreVer = $null }
    if (($null -eq $oldCoreVer) -or ([string]$oldCoreVer -ne [string]$dshVer)) {
      $oldDesc = if ($oldCoreVer) { [string]$oldCoreVer } else { '版本不明' }
      Write-Host ("检测到旧版核心包缓存（" + $oldDesc + " → 新装 " + $dshVer + "），清理 profiles\node_modules\@deepseek-ai（新版首次启动会重新 provisioning）...") -ForegroundColor Yellow
      try {
        Remove-Item $coreCache -Recurse -Force -ErrorAction Stop
        Write-Host "旧核心包缓存已清理。" -ForegroundColor Green
      } catch {
        Write-Host ("[警告] 旧核心包缓存清理失败: " + $_.Exception.Message + "（若启动报 incompatible，请手动删除 " + $coreCache + "）") -ForegroundColor Yellow
      }
    }
  }
} catch {
  Write-Host ("[提示] 核心包缓存检查失败（不影响安装）: " + $_.Exception.Message) -ForegroundColor Yellow
}

# 复制卸载程序到安装目录（无论校验结果如何都放过去，保证随时可干净卸载）
try {
  Copy-Item (Join-Path $scriptDir 'uninstall.ps1') $target -Force
  Copy-Item (Join-Path $scriptDir '卸载DSH.cmd') $target -Force
} catch {
  Write-Host "[提示] 卸载程序复制失败: $($_.Exception.Message)" -ForegroundColor Yellow
}

# ---------- 写安装清单（卸载程序据此精确删除，防止误删用户的其它文件） ----------
try {
  $manifestPath = Join-Path $target 'dsh-install-manifest.json'
  $oldEntries = @()
  if (Test-Path $manifestPath) {
    try { $oldEntries = @((Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json).entries) } catch { }
  }
  $nowEntries = @(Get-ChildItem $target -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
  $entryNames = @($nowEntries | Where-Object { $preEntries -notcontains $_ })
  $entryNames = @(@($entryNames) + @($oldEntries) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
  foreach ($extra in @('uninstall.ps1', '卸载DSH.cmd', 'dsh-install-manifest.json')) {
    if ($entryNames -notcontains $extra) { $entryNames += $extra }
  }
  # extras 尚未执行，不能提前记录本次成功；已有安装先保留上次选项，稍后按本次分项结果覆盖。
  $initialSkillsOption = [bool](($InstallSkills -eq 'Yes') -and ($null -ne $saved.Skills) -and $saved.Skills)
  $initialPluginsOption = [bool](($InstallPlugins -eq 'Yes') -and ($null -ne $saved.Plugins) -and $saved.Plugins)
  $manifest = [ordered]@{
    version     = $dshVer
    installDir  = $target
    installedAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    entries     = $entryNames
    options     = [ordered]@{
      installSkills  = $initialSkillsOption
      installPlugins = $initialPluginsOption
    }
  }
  ($manifest | ConvertTo-Json -Depth 5) | Out-File -FilePath $manifestPath -Encoding UTF8 -Force
  Write-Host "已写入安装清单（卸载时只删除清单内条目，目录里的其它文件不受影响）。"
} catch {
  Write-Host "[提示] 安装清单写入失败: $($_.Exception.Message)" -ForegroundColor Yellow
}

# Launcher dependencies are part of Core=Yes, independent of the optional plugin choice.
. (Join-Path $target 'launcher-node.ps1')
Use-LauncherNode $target
& node (Join-Path $target 'launcher-preflight.mjs') $target required
if ($LASTEXITCODE -ne 0) { Write-Error '启动器必需依赖配置失败。'; exit 1 }

# Git 只在用户选择插件时准备；Skills-only 不应额外安装 Git。
if ($InstallPlugins -eq 'Yes') { Ensure-Git }

# 三个选择已在提权前解析，extras 不再合并询问；仅 Core=Yes 的已有安装传 Repair=true。
$extrasResult = [pscustomobject]@{ ExitCode = 0; SkillsInstalled = $false; PluginsInstalled = $false }
if (($InstallSkills -eq 'Yes') -or ($InstallPlugins -eq 'Yes')) {
  $extrasResult = Invoke-SelectedExtras $target $isRepair
}
$extrasExitCode = $extrasResult.ExitCode
try {
  Save-ExtrasOptions $target $extrasResult
} catch {
  Write-Host "[提示] 安装选项结果写入清单失败: $($_.Exception.Message)" -ForegroundColor Yellow
  $extrasExitCode = 1
}

# ---------- 修复三件套：兼容补丁 + 会话迁移 + 版本门禁豁免预授 ----------
# 判例（VM 实测）：dsh 升级后旧插件被 engines 版本门禁拦死、旧豁免全部失效、启动即崩。
# 安装期就地修完，让首次启动即正常，而不是启动失败后靠手动 allow-version 补救。
try {
  # 1) 兼容补丁（幂等；包内已预打补丁+版本戳时秒退）
  $patchScript = Join-Path $target 'dsh-compat-patch.mjs'
  if ((Test-Path $patchScript) -and (Test-Command 'node')) {
    & node $patchScript $target 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "[警告] 兼容补丁存在失败项（首次启动时启动器会自动重打）" -ForegroundColor Yellow }
  }
  # 2) 会话迁移（仅覆盖安装且已有会话数据时；此时 web 已停/未启动，独占写锁不冲突）
  if ($isRepair) {
    $migScript = Join-Path $target 'migrate-sessions.mjs'
    $sessDir = Join-Path $dshHome 'sessions'
    if ((Test-Path $migScript) -and (Test-Path $sessDir) -and (Test-Command 'node')) {
      Push-Location $target
      try { & node $migScript $sessDir 2>&1 | Out-Null } finally { Pop-Location }
      if ($LASTEXITCODE -eq 0) { Write-Host "历史会话格式迁移完成。" -ForegroundColor Green }
      else { Write-Host "[提示] 个别会话迁移失败（不影响使用，首次打开时启动器会重试）" -ForegroundColor Yellow }
    }
  }
  # 3) 版本门禁豁免预授（engines.dsh 不满足当前 dsh 的已装插件：有兼容新版则升级，否则精确豁免）
  $repairScript = Join-Path $target 'repair-dsh-install.ps1'
  if (Test-Path $repairScript) {
    & $repairScript -TargetDir $target
  }
} catch {
  Write-Host ("[提示] 修复三件套执行异常（不影响安装结果，首次启动时启动器会兜底）: " + $_.Exception.Message) -ForegroundColor Yellow
}

Write-Host ""
if ($missing.Count -gt 0) {
  Write-Host "[警告] 以下关键文件缺失，安装可能不完整:" -ForegroundColor Yellow
  $missing | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
} else {
  Write-Host "安装完成！" -ForegroundColor Green
  Write-Host "安装位置: $target" -ForegroundColor Green
  Write-Host "图形启动器: 双击  启动DSH.bat  或  DSH-Launcher.exe" -ForegroundColor Green
  Write-Host "传统启动: 双击  启动DSH-WebUI.bat" -ForegroundColor Green

  # 在桌面生成启动器快捷方式
  try {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $linkFile = Join-Path $desktop 'DSH Launcher.lnk'

    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($linkFile)
    $sc.TargetPath = $launcher
    $sc.WorkingDirectory = $target
    $sc.IconLocation = $launcher   # 快捷方式图标 = 启动器 exe 内嵌图标
    $sc.Description = 'DeepSeek Harness GUI 图形启动器'
    $sc.Save()
    Write-Host "已生成桌面快捷方式: $linkFile" -ForegroundColor Green
  } catch {
    Write-Host "[提示] 桌面快捷方式生成失败: $($_.Exception.Message)" -ForegroundColor Yellow
  }

  # ---------- 规范安装：写入注册表（应用列表可见，标准卸载入口，降低杀软误报） ----------
  try {
    $regPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DSH-DeepSeekHarness'
    New-Item -Path $regPath -Force | Out-Null
    $sizeKB = [uint32][math]::Max(1, [math]::Round(((Get-ChildItem $target -Recurse -File -Force -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum / 1KB)))
    Set-ItemProperty -Path $regPath -Name 'DisplayName' -Value 'DeepSeek Harness (DSH)'
    if ($dshVer) { Set-ItemProperty -Path $regPath -Name 'DisplayVersion' -Value $dshVer }
    Set-ItemProperty -Path $regPath -Name 'Publisher' -Value 'Star-KZ'
    Set-ItemProperty -Path $regPath -Name 'InstallLocation' -Value $target
    # 记录本次安装生效的用户数据目录，供卸载程序"完全卸载"模式准确定位（优先尊重 DSH_HOME）
    $dshHome = if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }
    Set-ItemProperty -Path $regPath -Name 'UserDataPath' -Value $dshHome
    Set-ItemProperty -Path $regPath -Name 'UninstallString' -Value ('"' + (Join-Path $target '卸载DSH.cmd') + '"')
    Set-ItemProperty -Path $regPath -Name 'DisplayIcon' -Value $launcher
    Set-ItemProperty -Path $regPath -Name 'EstimatedSize' -Value $sizeKB -Type DWord
    Set-ItemProperty -Path $regPath -Name 'NoModify' -Value 1 -Type DWord
    Set-ItemProperty -Path $regPath -Name 'NoRepair' -Value 1 -Type DWord
    Write-Host "已注册到 Windows 应用列表（含卸载入口）。" -ForegroundColor Green
  } catch {
    Write-Host "[提示] 注册表/卸载程序写入失败（不影响使用）: $($_.Exception.Message)" -ForegroundColor Yellow
  }
}
Write-Host ""
Wait-InstallerExit
if ($Silent -and $extrasExitCode -ne 0) { exit $extrasExitCode }
exit 0
