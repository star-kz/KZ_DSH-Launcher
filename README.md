# KZ_DSH-Launcher

DeepSeek Harness（DSH）的 Windows 桌面启动器。可以从同一个窗口启动 WebUI、更新 DSH 核心、管理插件和技能，也可以把窗口收进系统托盘，用悬浮球打开正在运行的 WebUI。

**启动器 v3.0.0 · Windows x64 · .NET 10 Desktop Runtime**

## 安装与首次启动

1. 在 v3.0.0 的 **Assets** 中下载完整安装包 `DSH-Launcher-Setup-v3.0.0.zip`。[下载完整安装包](https://github.com/star-kz/KZ_DSH-Launcher/releases/download/v3.0.0/DSH-Launcher-Setup-v3.0.0.zip)
2. 将整个 ZIP 解压到同一个文件夹，双击 **`安装DSH.cmd`**。安装器会按需请求管理员权限，并检查 Node.js 和 .NET 10 Desktop Runtime。请保留 `installer.ps1` 和 `dsh-package.zip` 在解压后的位置。
3. 首次安装时选择安装 **DSH 本体**，再分别选择是否安装预置技能和插件。已有 v0.2.5 的用户可以用同一个完整包升级，先保存工作并关闭启动器，再选择原安装目录和安装本体，执行覆盖修复。
4. 安装后双击桌面的 **DSH Launcher**，或运行安装目录中的 **`DSH-Launcher.exe`**。点击 **启动**，等状态灯变绿后点击 **打开 UI**。勾选 **自动打开** 后，Web 服务就绪时会打开默认浏览器。

新机请先安装 Windows x64 的 Node.js 24.22.3（或 DSH 支持的同系列更高版本），确认 `node --version` 可用。完整包内的 DSH 核心为 `0.3.0-rc.2`。安装缺失的运行环境和选装远程插件需要联网。

安装目录中的 `启动DSH.bat` 也会打开桌面启动器。需要直接启动 Web 服务时可运行 `启动DSH-WebUI.bat`。

<details>
<summary>使用 PowerShell 静默安装</summary>

在完整安装包解压后的文件夹中运行。下面的示例将 DSH 本体和预置技能安装到当前用户目录下的 `DeepSeek-Harness`，跳过预置插件。

```powershell
.\安装DSH.cmd -Silent -InstallDir "$env:USERPROFILE\DeepSeek-Harness" -InstallCore Yes -InstallSkills Yes -InstallPlugins No
```

`-InstallCore`、`-InstallSkills` 和 `-InstallPlugins` 分别控制本体、技能和插件，均接受 `Prompt`、`Yes` 或 `No`。只为已有安装补充扩展时，指定原安装目录，设 `-InstallCore No`，再选择要补装的项目。

</details>

## 选择外观

首次启动默认使用**原版 · 夜间**。点击主窗口的 **外观设置** 可切换原版和四款新界面，点击主窗口的昼夜开关可切换白天与夜间。两个选择都会保存，下次启动时恢复。四款新界面的面板位置、昼夜图标和紧凑托盘菜单也会随外观变化。

| 主窗口实机渲染 | 白天 | 夜间 |
| --- | --- | --- |
| 粉色 · 花笺编辑室 | ![花笺编辑室白天预览](artboards/rendered/pink-day.png) | ![花笺编辑室夜间预览](artboards/rendered/pink-night.png) |
| 黑金 · 金幕剧院 | ![金幕剧院白天预览](artboards/rendered/gold-day.png) | ![金幕剧院夜间预览](artboards/rendered/gold-night.png) |
| 青绿 · 林间标本馆 | ![林间标本馆白天预览](artboards/rendered/green-day.png) | ![林间标本馆夜间预览](artboards/rendered/green-night.png) |
| 天蓝 · 云港航空站 | ![云港航空站白天预览](artboards/rendered/blue-day.png) | ![云港航空站夜间预览](artboards/rendered/blue-night.png) |

[查看四款托盘菜单与昼夜图标](artboards/托盘与昼夜图标.png)

原版历史截图展示了侧栏、插件体检窗口和悬浮球。[原版夜间](screenshots/ui_clean_night.png) · [原版白天](screenshots/ui_plugins_day.png) · [插件体检](screenshots/ui_health_night.png) · [悬浮球](screenshots/orb.png)

## 日常使用

| 操作 | 入口与用途 |
| --- | --- |
| 管理 DSH 核心 | 打开 **dsh版本列表** 查看可用版本和当前安装版本。底部的 **更新** 用于更新本机 DSH 核心。 |
| 管理插件 | 在 **插件列表** 中选择一个或多个插件，检查更新、启用、禁用或删除。点击 **体检** 可检查插件入口文件、版本兼容性和残留目录等问题。 |
| 管理技能 | 在 **Skill管理** 中查看、启停或删除本地技能。通过 **插件获取** 和 **获取skill** 搜索远程仓库。 |
| 安装推荐扩展 | 打开 **推荐插件** 或 **推荐技能**，勾选要装的项目后执行安装。 |
| 使用紧凑托盘菜单 | 关闭主窗口后，右击系统托盘图标，可以显示启动器、打开 WebUI、停止 DSH Web 进程或关闭启动器。双击托盘图标可恢复主窗口。 |
| 使用悬浮球 | 在托盘菜单的 **悬浮窗模式** 中选择 **仅隐藏启动器时显示**、**与启动器并存** 或 **关闭悬浮窗**。双击悬浮球可以启动或打开 WebUI，拖动可调整位置。 |

## 启动器自更新

从 v3.0.0 起，在安装目录正常运行 `DSH-Launcher.exe` 时，启动器会检查本项目的 GitHub 最新正式发布。发现更高版本后会显示版本号和发布说明。确认更新前请先保存当前 Web 工作，更新期间会停止由启动器托管的 Web 服务并重启启动器。

启动器自动下载 `launcher-update.json`、`launcher-update.sig` 和 `launcher-win-x64.zip`，用内置公钥验证清单签名，并核对压缩包大小和 SHA-256。首次安装或从 v0.2.5 升级请使用上方的完整安装包。

## 配置与项目资料

启动器设置默认保存在 `%USERPROFILE%\.dsh\launcher-settings.json`。已设置 `DSH_HOME` 时，启动器从该目录读写 `launcher-settings.json`，并在同一目录下查找 `profiles` 和 `skills`。

项目使用 C#、WPF 和 Windows Forms 托盘图标，目标框架为 `net10.0-windows`。[项目文件](K_launcher.csproj) · [早期版本说明](RELEASE-NOTES.md) · [v0.2.5 发布记录](https://github.com/star-kz/KZ_DSH-Launcher/releases/tag/v0.2.5) · [问题反馈](https://github.com/star-kz/KZ_DSH-Launcher/issues)

本项目版权归作者所有。
