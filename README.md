# KZ_DSH-Launcher

> **DSH（DeepSeek Harness）的 Windows 桌面启动器** —— 一站式管理 DSH 核心、插件、技能与 Web 服务。

![版本](https://img.shields.io/badge/版本-v0.2.0-8B5CF6)
![平台](https://img.shields.io/badge/平台-Windows%2010%2F11-0078D6)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)
![架构](https://img.shields.io/badge/架构-WPF%20%2B%20WinForms-0B0B2A)

---

## 📸 界面预览

| 夜间模式 | 白天模式 |
|:---:|:---:|
| ![夜间模式](screenshots/ui_clean_night.png) | ![白天模式](screenshots/ui_plugins_day.png) |

| 启动画面 | 插件体检 |
|:---:|:---:|
| ![启动画面](screenshots/ui_boot_night.png) | ![插件体检](screenshots/ui_health_night.png) |

| 悬浮球 | 版本管理 |
|:---:|:---:|
| ![悬浮球](screenshots/orb.png) | ![版本管理](screenshots/ui_versions_night.png) |

---

## ✨ 核心功能

### 1. DSH 版本管理
- **多版本并存**：自动扫描本地已安装的 DSH 版本，一键切换、更新
- **远程版本列表**：从 npm 拉取全部可用版本，显示发布日期，双击直达 GitHub
- **智能更新**：更新前确认目标版本与发布日期，更新后自动重打兼容补丁

### 2. 插件全生命周期管理
- **本地插件扫描**：自动识别 profiles/web/package.json 中已安装的插件
- **版本检测**：并发查询 npm 最新版，标记可更新插件
- **一键启用/禁用**：通过 cordis.patch.yml 控制插件加载状态，无需卸载
- **安全删除**：删除前确认，60 秒内可撤销（自动重装回原版本）
- **插件体检**（F4）：六项健康检查
  1. 目录与 package.json 可读性
  2. main/exports 入口文件存在性
  3. cordis.patch.yml 禁用状态
  4. npm 最新版 vs 已装版
  5. peerDependencies 与当前 DSH 版本兼容性
  6. node_modules 残留目录检测
- **兼容修复**：自动检测不兼容插件并授予版本豁免，或一键清理残留

### 3. 技能（Skills）管理
- **本地技能扫描**：管理 ~/.dsh/skills/ 下已安装的技能
- **启用/禁用**：通过 SKILL.md 控制技能加载
- **安全删除**：技能目录移入回收站（可从回收站还原）
- **远程获取**：从 GitHub 搜索 agent-skills 主题的技能仓库，一键克隆安装

### 4. 插件/技能商店
- **GitHub 搜索**：按 dsh-plugin / agent-skills 主题搜索远程仓库
- **分页加载**：支持向上/向下翻页，自动去重
- **关键词搜索**：实时过滤远程仓库列表
- **一键安装**：自动识别 npm / GitHub 来源，执行安装

### 5. Web 服务控制
- **一键启动/停止**：拉起 dsh web 进程，自动解析含 token 的完整 URL
- **三态状态灯**（F16）：绿呼吸 = 运行中 / 琥珀快闪 = 启动中 / 灰 = 已停止
- **自动打开浏览器**：Web 就绪后自动在默认浏览器打开（可配置）
- **崩溃自愈**：检测到插件崩溃导致启动失败时，自动禁用问题插件并重启
- **端口预检**：启动前检查端口占用，避免冲突

### 6. 悬浮球（Orb）
- **桌面宠物**：精灵图角色 + 上下半圆环 + 粒子特效 + Q弹物理
- **状态可视化**：待机 / 准备好 / 错误 / 思考 四态，通过角色动画与颜色区分
- **工作监控**：每 2 秒扫描会话文件，实时显示进行中工作数量（旋转徽标）
- **交互操作**：
  - 左键拖动：移动位置（DPI 自适应）
  - 双击：打开 Web 端
  - 右键菜单：打开启动器 / 隐藏悬浮球 / 切换模式
- **气泡通知**：关键事件（启动完成、更新结束等）以对话气泡形式推送
- **工作面板**：悬停时向下展开，列出所有进行中的工作会话

### 7. 系统托盘
- **最小化到托盘**：关闭窗口时最小化到系统托盘，不退出程序
- **托盘气泡**（F15）：关键事件（启动完成、更新结束等）弹气泡通知
- **单实例唤出**：再次启动时自动唤出已隐藏的窗口

### 8. 昼夜主题
- **双主题切换**：深色（夜间）/ 浅色（白天）一键切换
- **时间轴主题**：12 级时间轴自动切换背景色调
- **伪亚克力面板**（F19）：面板背景极淡渐变，营造通透质感
- **背景交叉淡化**：两张 4K 背景图切换时 650ms 交叉淡化过渡
- **DWM 沉浸**：标题栏随主题自动切换暗色/亮色模式

---

## 🎨 界面设计

### 布局结构（1200x800 设计尺寸，Viewbox 等比缩放）

```
+-----------------------------------------------------------+
|  [启动画面：图标光晕 + 双弧反转动画]                       |
+-----------------------------------------------------------+
|  +---------------+  +-----------------------+  +--------+ |
|  |   终端        |  |   显示屏              |  | 侧边栏 | |
|  |  (控制台)     |  |  (版本/插件/技能)     |  | (圆环) | |
|  |               |  |                       |  |        | |
|  | - 日志输出    |  |  - 卡片化条目         |  | - 版本 | |
|  | - 状态灯      |  |  - 状态胶囊           |  | - 插件 | |
|  | - 进度条      |  |  - 悬停辉光           |  | - 获取 | |
|  | - 撤销chip    |  |  - 骨架屏扫光         |  | - 技能 | |
|  |               |  |  - 展开详情           |  | - 获取 | |
|  |               |  |                       |  |        | |
|  |               |  |  [搜索框]             |  | (滚轮  | |
|  |               |  |                       |  |  惯性) | |
|  +---------------+  +-----------------------+  +--------+ |
|  | 当前版本      |  | [禁用][删除][更新]    |              |
|  | v0.2.0        |  | [更新插件][下载]      |              |
|  +---------------+  +-----------------------+              |
+-----------------------------------------------------------+
|  [昼夜切换胶囊滑块]                      [特效层：波纹]    |
+-----------------------------------------------------------+
```

### 视觉特性
- **统一动效规范**（F21）：150ms 微交互 / 250ms 常规过渡 / 400ms 入场 / 650ms 环境级 / 2s 呼吸循环
- **Fluent 缓动**：cubic-bezier(0.33, 0, 0.67, 1) 标准缓动 + cubic-bezier(0.1, 0.9, 0.2, 1) 入场缓动
- **入场级联**（美化 8）：主面板按 0/80/160ms 错峰淡入上浮
- **卡片化条目**（F18）：圆角卡片 + 类型图标 + 状态胶囊 + 悬停辉光/选中竖条
- **骨架屏扫光**（F20）：加载时亮带在圆角条内往复扫过
- **按钮立体质感**：三层结构（底色 + 顶部 1px 内高光 + 悬停薄纱）
- **侧边栏景深**（美化 14/16/17）：远近大小渐变 + 选中光晕衰减 + 点击自动居中

---

## 🏗️ 技术架构

### 技术栈
| 层级 | 技术 |
|:---|:---|
| UI 框架 | WPF (Windows Presentation Foundation) |
| 系统集成 | Windows Forms（托盘、NotifyIcon） |
| 运行时 | .NET 10.0 (net10.0-windows) |
| 语言 | C# 13 + XAML |
| 脚本 | Node.js (.mjs) |
| 数据格式 | JSON（设置持久化）、JSONL.ZSTD（会话文件） |

### 项目结构
```
K_launcher/
├── App.xaml / App.xaml.cs          # 应用入口：单实例、异常兜底、启动画面
├── MainWindow.xaml / .cs           # 主窗口：全部核心逻辑（3302 行）
├── DshPaths.cs                     # DSH 路径定位器（自动查找安装根目录）
├── DshPluginService.cs             # 插件服务（扫描/安装/更新/删除/启停）
├── PluginHealthService.cs          # 插件体检服务（六项检查）
├── PluginHealthWindow.xaml / .cs   # 体检结果窗口
├── SessionMonitorService.cs        # 会话状态监控（2s 轮询）
├── LauncherSettings.cs             # 设置持久化（~/.dsh/launcher-settings.json）
├── OrbWindow.xaml / .cs            # 悬浮球窗口（精灵图 + 粒子 + Q弹）
├── OrbSpritePlayer.cs              # 精灵图播放引擎（行动队列 + 状态权重）
├── OrbBubble.xaml / .cs            # 悬浮球对话气泡
├── OrbWorkPanel.xaml / .cs         # 悬浮球工作列表面板
├── SplashWindow.xaml / .cs         # 启动画面（双弧反转 + 图标浮动）
├── Motion.cs                       # 统一动效规范（时长 + 缓动）
├── AppVersion.cs                   # 版本号常量（v0.2.0）
├── app.manifest                    # UAC 管理员权限声明
├── migrate-sessions.mjs            # 会话格式迁移脚本
├── dsh-compat-patch.mjs            # DSH 旧版插件兼容补丁
├── session-states.mjs              # 会话工作状态分析脚本
├── session-last-event.mjs          # 会话末帧事件读取脚本
├── contrib/
│   └── dsh-settings-scope-shim/    # DSH 0.1.7 兼容层
│       ├── client.js
│       ├── cordis.patch.yml
│       └── package.json
├── texture/
│   ├── Background_0.png            # 夜间背景（4.3 MB）
│   ├── Background_1.png            # 白天背景（4.4 MB）
│   ├── CurrentDaytime.png          # 白天主题图标
│   └── CurrentNight.png            # 夜间主题图标
└── screenshots/                        # 实拍截图（随仓库提交）
```

### 核心服务类

| 类 | 职责 | 关键方法 |
|:---|:---|:---|
| DshPaths | DSH 安装路径定位 | Locate() 向上查找 dsh.cmd |
| DshPluginService | 插件/技能 CRUD | ScanPlugins() / SetPluginEnabled() / DeleteSkill() |
| PluginHealthService | 插件健康检查 | CheckAsync() 六项检查 |
| SessionMonitorService | 会话状态监控 | Start() 2s 轮询 session-states.mjs |
| LauncherSettings | 设置持久化 | Load() / Save() 原子写 |
| OrbSpritePlayer | 悬浮球动画 | Tick() 帧驱动 + 权重抽取 |

---

## ⚙️ 系统要求

| 项目 | 要求 |
|:---|:---|
| 操作系统 | Windows 10 1809+ / Windows 11 |
| 运行时 | .NET 10.0 Desktop Runtime |
| 权限 | **管理员**（requireAdministrator，用于 Node 管理、注册表、进程操作） |
| Node.js | 需已安装（DSH 依赖 Node 运行） |
| DSH | 已安装 DeepSeek Harness（启动器自动定位） |

---

## 🚀 快速开始

### 安装
1. 从 [Releases](../../releases) 下载最新安装包
2. 以管理员身份运行安装程序
3. 安装完成后启动 **DSH-Launcher**

### 基本使用
1. **启动 Web 服务**：点击「启动」按钮，等待状态灯变绿
2. **切换模式**：点击侧边栏圆环按钮（版本 / 插件 / 获取 / 技能 / 获取技能）
3. **管理插件**：在「DSH插件」模式下查看、更新、禁用、删除插件
4. **体检插件**：点击「体检」按钮，一键检查所有插件健康状况
5. **获取插件**：在「插件获取」模式下搜索、浏览、下载远程插件

### 悬浮球模式
- 右键托盘图标 → 选择「悬浮球」模式
- 主窗口关闭后显示桌面悬浮球
- 双击悬浮球打开 Web 端，右键打开菜单

---

## 🔧 高级特性

### 兼容层系统
- **dsh-settings-scope-shim**：为旧版插件（如 dsh-image-gen）提供 settingsScope 服务，底层走 DSH 0.1.7 的 settings 远程调用
- **dsh-compat-patch**：自动将 V3 旧版插件消息格式提升为 V4 格式，避免 SessionFormatError

### 会话迁移
- migrate-sessions.mjs：离线将历史会话迁移到当前格式，由 DSH 官方持久化层驱动，不解析/不输出任何对话内容

### 日志系统
- **批量落盘**：日志先入内存缓冲区，每秒批量写入文件，避免逐行 IO 洪泛
- **防刷屏折叠**：连续重复输出只计次不逐条显示
- **5MB 轮转**：日志文件超 5MB 时自动保留末尾一半

### 性能优化
- **控制台聚合**：~100ms 批量刷新，Background 优先级不阻塞输入
- **HttpClient 共享**：进程级静态实例，避免 TIME_WAIT 累积
- **并发限流**：npm 查询并发限流 4，GitHub 搜索限流
- **版本戳快路径**：DSH 版本未变时跳过全目录扫描（O(1) 替代 O(n)）

---

## 📋 开发计划

详见 [PLAN.md](PLAN.md) —— 包含五路评审（bug / perf / ux / features / installer）+ 两轮设计（F1-F24、R2 十五提案）的完整路线图。

### 近期计划（按优先级）
- **批 1（安全止血）**：卸载器目录防护、双击启动竞态、翻页丢页修复
- **批 2（安装链）**：DSH_HOME 支持、版本错位修复
- **批 3（体验速赢）**：无障碍改进、文案统一、性能微调
- **批 4（功能深耕）**：仪表盘首页、会话浏览器、配置档案导出

---

## 📄 许可证

本项目为个人项目，版权归作者所有。

---

## 🔗 相关链接

- **GitHub 仓库**：https://github.com/star-kz/KZ_DSH-Launcher
- **问题反馈**：https://github.com/star-kz/KZ_DSH-Launcher/issues
- **DSH 官方**：https://github.com/deepseek-ai/dsh

---

> 💡 **提示**：启动器需要管理员权限运行，用于管理 Node.js 进程、写入注册表、操作文件系统。首次运行时 Windows 会弹出 UAC 提示，请点击「是」允许。
