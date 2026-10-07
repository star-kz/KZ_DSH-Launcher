# K_launcher 启动器 UX 评审报告

> 评审人：Kimi UX 子代理（ui-ux-pro-max 框架 + WCAG AA）
> 日期：2026-05-21
> 范围：`MainWindow.xaml` / `MainWindow.xaml.cs` / `SplashWindow` / `PluginHealthWindow` / `Motion.cs` / `App.xaml.cs` / `app.manifest` / 打包根 README 与指南文档
> 基线：v0.0.10 alpha 现行源码 + 打包根文档；交互基于源码静态分析（未做运行时实测）

---

## 总评

这是一款**完成度显著高于常见自研启动器**的产品：昼夜双主题、12 级时间轴主题、窗口进入/按钮按压/卡片悬停动效、状态色分级、托盘驻留、单实例唤出、插件体检、撤销/取消通道（F10/F11）都已落地，且 `Motion.cs` 把时长/缓动做成了统一 token，工程素养在线。**没有 Critical（阻断核心任务）级问题**。

但在**无障碍（键盘导航/焦点可见/高对比）、发现性（功能全靠"藏"）、文案一致性（README 描述与现行 UI 严重脱节）、健康色语义复用**四个维度存在系统性 High 问题。整体评分如下：

| 类别 | 评分 | 一句话 |
|---|---|---|
| 视觉/品牌 | ★★★★☆ 4/5 | 昼夜主题、背景图、动效有质感，扣分项是体检窗硬编码深紫与主窗不统一 |
| 交互 | ★★★☆☆ 3/5 | 主流程顺，但关键操作（滚动/快捷键/工具提示）反馈缺失或互相踩 |
| 无障碍 | ★★☆☆☆ 2/5 | 无任何 `AccessKey`/`ToolTip`/`AutomationProperties`，焦点可见性全靠系统默认且主题色可能盖掉 |
| 反馈/状态 | ★★★★☆ 4/5 | 状态栏、横幅、Busy 层、Toast、撤销/取消都很完整；扣在部分"永久红"与日志截断 |
| 一致性 | ★★★☆☆ 3/5 | 按钮语义色不统一、体检窗独立配色、README 严重过时 |
| 文案 | ★★★☆☆ 3/5 | 措辞友好、错误指引具体；扣在翻译式中英混排、README 过时、健康状态文案偏黑话 |

---

## 问题清单

> 每条含：现象（路径+行号）→ 影响 → 修复建议（按优先级排序：P0 阻塞、P1 高、P2 中、P3 低）

### 可访问性（最高优先）

**P1-A1. 整个应用无键盘可达路径（0 个 AccessKey / AutomationProperties）**
- 现象：`MainWindow.xaml` 全文无 `AccessKey`、无 `AutomationProperties.Name`；侧栏 5 个圆环按钮（87-135 行）只有 `Content`，无提示说明；`PluginHealthWindow.xaml` 同样为 0。
- 影响：纯键盘/屏幕阅读器用户无法发现或触发"更新/安装/启动/插件体检/配置/清理/备份/日志/撤销/取消"等全部功能；Windows 高对比模式下状态色可能丢失。
- 修复：
  - 每个按钮加 `ToolTip`（见 P2-I2，一举两得）和 `AutomationProperties.Name`；
  - 顶部主按钮链（343-388 行）加 `AccessKey`（如 `_安装`、`_启动`、`_配置`）；
  - 确认系统高对比模式下 `ThemeBrush` 会回退到系统色（WPF 默认行为，但自定义 `Background` 可能覆盖，需验证）。

**P1-A2. 焦点视觉样式未自定义，主题色可能淹没焦点矩形**
- 现象：所有按钮 `ControlTemplate` 只写了 `IsMouseOver`/`IsEnabled` 触发器，无 `IsKeyboardFocused` 触发器（`MainWindow.xaml:23-44`、`PluginHealthWindow.xaml:26-68`）。
- 影响：Tab 键导航时用户看不到焦点在哪。
- 修复：在按钮模板加 `<Trigger Property="IsKeyboardFocused" Value="True">` 给 `Border` 加 2px 高对比边框（如夜间用 `#FFFFFF`、昼间用 `#4C3BC2`），或全局 `Style` 设置 `FocusVisualStyle`。

**P1-A3. "忙碌层" 可能屏蔽焦点且对屏幕阅读器不可见**
- 现象：`BusyOverlay`（`MainWindow.xaml:295-303`）`Visibility` 切换时无 `IsTabStop=False`、无 `AutomationProperties.LiveRegion`；屏幕阅读器不知道"正在执行"。
- 修复：Busy 层出现时 `FocusManager.FocusedElement` 强制移到层内；给 `BusyStatusText` 加 `AutomationProperties.LiveSetting="Polite"`。

**P1-A4. 健康状态仅靠颜色区分，违反 WCAG 1.4.1**
- 现象：`PluginHealthWindow.xaml:113` 用 10×10 色点表示状态，右侧文字同颜色（128-130 行），无形状/图标/文字标签冗余。色盲用户（红绿色盲占男性 8%）无法区分 Ok/Update/Incompatible/Broken。
- 影响：本体检窗就是为排查问题而存在，但对最需要它的用户不可用。
- 修复：每行状态在色点旁加小图标（✓/↑/⚠/✕/○/？）或文字 badge（「正常」「可更新」…已有 `Status` 文本，确保它常驻而非仅靠颜色）；参考 `PluginHealthWindow.xaml.cs:164-173` 的 6 色映射同步 6 图标。

**P1-A5. 对比度 3 处不足 4.5:1（昼间次要文字最严重、夜间主按钮、夜卡片错误红）**
- 现象（已用 WCAG 相对亮度公式实测，精确值见文末附表）：
  - 主窗昼间 `DimTextBrush #8B8BA3` 在昼间面板 `#ECEAF8` 上 = **2.80:1** —— 全场最差，12px 次要文字/时间戳/提示语全部受影响；
  - 夜间主按钮 `#8B5CF6` 白字 = **4.23:1**（< 4.5，正文级不达标；> 3:1 大字/粗体可过）；
  - 错误红 `#EF4444` 在夜间卡片（`#FFFFFF14` 合成 ≈ `#262630`）上 = **3.98:1**（正文级不达标）；
  - ✅ 昼间主按钮 `#6A5AE0` 白字 = **5.06:1**（达标，无需改）；夜 DimText / 体检窗 Dim / 成功绿 / 警告橙均达标。
- 修复：
  - 昼间 DimText `#8B8BA3` → `#66667A`（4.72:1）或 `#5F5F73`（5.25:1，更稳）；
  - 夜间主按钮 `#8B5CF6` → `#7C3AED`（5.70:1），视觉仍属同一紫族；
  - 夜卡片上的错误文字 `#EF4444` → `#F87171`（5.41:1；注意这是"文字"场景，实心填充场景可保留 `#EF4444`）。

### 交互与反馈

**P1-B1. 关键操作无 Hover/Pressed 视觉反馈（动效函数存在但未被绑定）**
- 现象：`MainWindow.xaml.cs:1102-1112` 定义了 `WireButtonPress`/`Button_PointerPressed/Released`（按下缩放到 0.96），但全文 grep 未见任何 `WireButtonPress(...)` 调用点；按钮模板里也没有 `IsPressed` 触发器。同样 `WireButtonHover`（897-919 行）也无调用点。**这意味着所有按钮点击时零反馈**。
- 影响：用户点了"安装/更新/启动/卸载/刷新"等高风险按钮后，在 `ButtonBusy` 生效前（可能 100ms 内）不知道是否点到；长任务下易重复点击。
- 修复（二选一）：
  - （推荐）在 `MainWindow()` 构造末尾统一 `foreach (var b in FindVisualChildren<Button>(this)) WireButtonPress(b);`，一行接入现有动效；
  - 或在每个按钮模板加 `<Trigger Property="IsPressed" Value="True"><Setter Property="RenderTransform">…scale 0.97…</Setter></Trigger>`。

**P1-B2. 列表项"整行可点"但无 affordance（用户不知道能点）**
- 现象：`VersionCardMouseDown`（920-933 行）让 DSH 版本卡/插件卡/插件商店卡/Skill 卡整行可点，但 XAML 模板（451-515 行）无任何 hover 背景、无手型光标、无"双击/单击"提示。
- 影响：用户只能通过"误点"发现；也解释了为何 `AnyCardMouseLeftButtonDown` 需要滚动阈值 6px + 拖动标记——正因点击与滚动难区分。
- 修复：`ListBoxItem` 加 hover 背景（昼 `#14000000`/夜 `#14FFFFFF`）和 `Cursor="Hand"`；列表标题旁加提示（见 P2-I2）。

**P1-B3. 删除/卸载/清理等危险操作无二次确认**
- 现象：`DeleteBackup_Click`（2089-2101 行）直接 `File.Delete`；`CleanupResidual_Click`（209-258 行）确认框内容为空字符串拼接再 `MessageBox.Show`（213-219 行），若 `issuesText` 为空则提示信息不明确；"卸载 DSH"（`UninstallCurrentButton`）调用链虽在 `DshPluginService`，但 UI 层未加确认。
- 修复：所有破坏性操作前用统一 `MessageBox.Show("将删除 X，不可恢复，继续？", "确认", YesNo, Warning)`；删除备份项已在 2094 行有确认，✓ 但清理残留确认文案需补全实际内容。

**P2-B4. 侧栏滚轮"以像素为单位"滚动，滚一格≈100px，无平滑动画**
- 现象：`ListScrollViewer_PreviewMouseWheel`（742-752 行）`ScrollToVerticalOffset(offset - e.Delta)`，e.Delta 通常 ±120，即滚一格跳 120px；无 `Motion.` 缓动。
- 影响：在 5 个侧栏列表间切换时跳动突兀；与全局动效系统脱节。
- 修复：改为 `offset - e.Delta / 3` 或用 `ScrollToVerticalOffset` + `CompositionTarget.Rendering` 做 150ms 插值；或直接调用 `Motion.Animate(...)`。

**P2-B5. 托盘"启动时最小化"设置未持久化**
- 现象：`TraySettingsDialog`（1504-1576 行）修改 `LaunchMinimizedToTray`/`CloseToTray`/`MinimizeToTray` 后只在内存 `App.Current.Properties`（1595-1599 行），重启启动器即失效；注释 1529 行明确写"本次会话有效，不写入磁盘"。
- 影响：用户每次启动都要重开设置，设置存在感归零。
- 修复：序列化到 `DshPaths.LauncherSettingsPath`（`DshPaths.cs:25` 已定义此路径！）JSON，启动时读回。

**P2-B6. 全局异常弹窗暴露技术信息**
- 现象：`App.xaml.cs:62-64` 把 `e.Exception.Message` 原样弹给用户。
- 影响：非技术用户看到 "System.IO.IOException: ... 在 ... 处" 会恐慌。
- 修复：用户友好文案 + 折叠详情（"查看技术细节"展开）+ 日志路径提示。

**P3-B7. 启动按钮在"未选择版本"时无引导**
- 现象：`VersionList_SelectionChanged`（1959-1973 行）只在选中时更新按钮；若列表为空或第一次进侧栏 DSH 模式，主区"启动"按钮可能残留上一次状态（`StartSelected` 静态化，2310 行注释明确承认此问题并做了部分清理，但仅在"确认变装"时清零）。
- 修复：侧栏切换事件（`SidebarRing_Click`）中统一 `RefreshStartButton()`。

### 一致性 / 发现性 / 文案

**P2-I1. 按钮语义色不统一：同"主操作"出现紫/蓝/绿/橙 4 色**
- 现象（`MainWindow.xaml:343-388` 顶部按钮链）：
  - 「立即更新」紫 (`ThemeBrush`)，「安装启动器」紫；
  - 「插件体检」蓝 (`BlueActionBrush`) —— 这是查询/诊断，非"前进"，蓝色不表意；
  - 「更新/安装」绿 (`InstallButtonBrush`)，「启动/重启」绿 —— 与"完成/成功"语义冲突；
  - 「卸载」橙 (`WarnBrush`)，「撤销」橙 —— 撤销是"恢复"非"警告"；
  - 「清理残留」橙 —— ✓ 合理。
- 影响：用户无法建立颜色直觉；「启动」绿与「更新」绿并列时，不知道哪个是"去"哪个是"装"。
- 修复（建议 token 表）：
  | 语义 | 建议色 | 应用 |
  |---|---|---|
  | 主前进（启动/打开） | 紫 `#6A5AE0`（昼加深） | 启动、安装、更新、商店安装 |
  | 次/中性 | 透明描边（现 Ghost） | 配置、插件管理、日志、备份 |
  | 警告/破坏 | 橙红 `#EF4444` | 卸载、清理、删除 |
  | 恢复/安全 | 蓝 `#60A5FA` | 撤销、恢复备份、复制 |
  | 状态成功 | 绿仅用于文本/点 | 状态栏、状态点 |
  - 「插件体检」改描边（诊断非操作）；「撤销」改蓝。

**P2-I2. 大量功能"靠藏"：无工具提示、无入口提示、无快捷键提示**
- 现象：
  - 侧栏 5 圆环按钮（87-135 行）无 `ToolTip`，新用户不知道图标含义；
  - "左键单击/双击列表项可配置/打开 GitHub/重命名/删除"——只在 README 提，UI 内无提示；
  - F10/F11 快捷键只出现在状态栏横幅出现后，无法事先发现；
  - 托盘"右键图标→设置"无首次气泡引导（`ShowTrayNotification` 仅在最小化时提示"点这里恢复"）。
- 修复：
  - 侧栏 5 按钮加 `ToolTip`（「DSH 版本」「插件列表」「插件获取」「Skill 管理」「Skill 获取」）；
  - 列表标题旁加 12px Dim 提示：「单击选中，双击执行默认操作」；
  - 状态栏左侧常驻快捷键提示：「F10 撤销 · F11 取消」；
  - 首次运行时托盘弹一次气泡：「我已最小化到托盘，右键可设置」。

**P2-I3. 插件体检窗配色/字体与主窗不一致**
- 现象：`PluginHealthWindow.xaml:8-9` 固定 `#FF0F0F1E` 深紫背景 + `Microsoft YaHei UI`；主窗昼间是浅紫 `#ECEAF8`，未设字体（默认 Tahoma/系统）。
- 影响：昼间打开体检窗像"换了另一个应用"；字体差异导致同屏字号观感不同。
- 修复：体检窗改为引用主窗资源（`ThemeBgBrush`/`ThemePanelBrush`/`ThemeTextBrush`），随主题切换；字体统一设为 `Microsoft YaHei UI`（主窗 `MainWindow.xaml` 根节点加 `FontFamily`）。

**P2-I4. README 与现行 UI 严重脱节（文档 UX）**
- 现象（打包根 `DSH-Launcher-README.md`、`安装说明-README.txt:15`、`DSH插件安装指南.md §4.4`）：描述「右上角 [切换] 按钮在 DSH版本/DSH插件两模式间切换」「从当前版本启动」——现行 UI 已无切换按钮（改侧栏 5 圆环），按钮文案是「启动/重启」；未提 F4 体检、F10/F11、托盘气泡、管理员 UAC。
- 影响：新用户照文档找不到按钮，信任崩塌。
- 修复：重写 README「界面速览」一节，配一张标注图；文档与 XAML 文案建立单一来源（可导出 `MainWindow.xaml` 中所有 `Content` 自动生成文档片段）。

**P3-I5. 文案细节**
- 「同步中：—」（1086 行）空值用破折号 ✓，但「同步失败」时仍可能显示旧时间（1092-1098 行 catch 里 `SyncSuccess=false` 未清 `SyncLastDisplay`）；
- 「取消安装(F11)」（2503 行）按钮文案嵌快捷键，但按钮本身无 `AccessKey`，F11 是窗口级快捷键——建议改为「取消 (F11)」空格统一；
- 状态栏「轻测版本」「已是最新」语义清晰 ✓，但「市场版本获取失败」建议改为「无法获取最新版本信息（检查网络）」更可操作；
- 体检窗状态「残留」「不兼容」偏技术黑话，建议鼠标悬停 `ToolTip` 解释（「残留 = 配置里登记了但目录已不存在」）。

**P3-I6. 状态栏模式指示 [列表] 颜色与状态联动但语义未说明**
- 现象：`RefreshModeBadge`（1256-1265 行）让 [列表] 徽标随当前列表数变色（dsh=紫/插件=绿/商店=黄/skill=紫/技能商店=橙），但无图例。
- 影响：用户看到颜色变化不知其意。
- 修复：徽标加 `ToolTip`「当前列表：DSH 版本」等；或直接在徽标后加文字。

### 动效与视觉（优势之外的改进点）

**P2-M1. 弹窗（MessageBox）是系统原生样式，与整体 Fluent 深色割裂**
- 现象：所有确认/错误都走 `System.Windows.MessageBox`（如 1350、2095、`App.xaml.cs:62`）。
- 修复：自定义 `DialogWindow` 复用主窗主题色 + `Motion.Entrance` 缓动；或至少统一 `MessageBoxImage` 图标语义。

**P3-M2. 启动画面 (SplashWindow) 是亮点 ✓**
- 双弧反向旋转 + 图标浮动 + 700ms 最短展示，符合"感知性能"最佳实践。建议保留。
- 微小改进：`SplashWindow.xaml:66` 图标阴影色 `#8B5CF6` 与弧渐变一致 ✓；可在淡出时同步缩小（已有 ScaleTransform 静态，可在 `FadeOutAndClose` 里加 0.95 缩放，目前只淡出）。

**P3-M3. 窗口进入动效每次 ShowFromTray 都触发**
- 现象：`PlayEntrance`（996-1004 行）在 `ShowFromTray` 也调用（1485 行）。
- 影响：频繁唤起时 400ms 位移+透明度动画可能烦人。
- 修复：仅首次 `Loaded` 播放，托盘唤起改为 150ms `Motion.Fast` 纯淡入。

**P3-M4. 背景图加载无降级提示**
- 现象：`ApplyTheme`（524-536 行）背景图加载失败仅 `Debug.WriteLine`；用户选了主题但背景没换会困惑。
- 修复：失败时状态栏短暂提示「背景图加载失败，已用纯色」。

### 已做得好的（保持）

1. **动效 token 化**：`Motion.cs` 把 150/250/400/650/2000ms + 两条 cubic-bezier 做成常量，全应用统一；
2. **状态机完整**：Idle/Checking/Downloading/Installing/Ready/Failed + IsBusy 组合，按钮可用性逻辑（1049-1077 行）覆盖全面；
3. **防误触细节**：列表滚动阈值 6px、拖动标记、Click 命中检测（920-933、695-703 行）；
4. **撤销/取消通道**：F10 撤销（Ctrl+Z 语义冲突时窗口级兜底，1416-1435 行）、F11 取消下载/安装（2211-2230、2478-2510 行）；
5. **托盘通知时机**：最小化才提示"点这里恢复"（1362-1367 行），不打扰；
6. **健康排序**：损坏 > 不兼容 > 残留 > 可更新 > 已禁用 > 正常（`PluginHealthWindow.xaml.cs:84-90`），问题优先；
7. **复制报告**：含时间、DSH 版本、汇总、明细（110-143 行），支持 3s 自动消失提示；
8. **单实例唤出**：命名事件 + 托盘唤出（`App.xaml.cs:17-56`）✓；
9. **管理员弹 UAC**：manifest 显式声明（app.manifest:8），比运行时崩溃好；
10. **Splash 最短 700ms**：防闪烁（`App.xaml.cs:45-54`）✓。

---

## 修复路线图（按投入产出比）

**第一批（半天内，收益最大）**
1. P1-B1：一行接入 `WireButtonPress` / 补 `IsPressed` 触发器 → 所有按钮立即有点击反馈；
2. P2-I2：侧栏 5 按钮 + 列表标题加 `ToolTip` → 发现性翻倍；
3. P1-A4：体检窗状态点旁加文字 badge（UI 已有 Status 文本，确保它不被颜色独立承担）；
4. P1-A5：昼间 DimText `#8B8BA3`→`#66667A`（2.80→4.72），夜主按钮 `#8B5CF6`→`#7C3AED`，夜卡片错误文字 `#EF4444`→`#F87171`；
5. P2-B5：托盘设置持久化到 `DshPaths.LauncherSettingsPath`（路径已定义，只差读写）。

**第二批（1 天）**
6. P2-I1：按钮语义色统一（token 表见上）；
7. P1-A1：主按钮链 `AccessKey` + 全按钮 `AutomationProperties.Name`；
8. P2-I3：体检窗接入主窗主题资源；
9. P1-B3：危险操作统一确认文案；
10. P2-B4：滚轮平滑滚动。

**第三批（迭代）**
11. P1-A2/A3：焦点视觉 + Busy 层 LiveRegion；
12. P2-M1：自定义对话框替换 MessageBox；
13. P2-I4：README 重写 + 截图；
14. P3-M3：托盘唤起动画降档。

---

## 附：实测对比度速查（WCAG AA 阈值 4.5:1 正文 / 3:1 大字）

| 组合 | 对比度 | AA 正文(4.5) |
|---|---|---|
| 昼 主按钮 #6A5AE0 白字 | 5.06 | ✓ |
| 夜 主按钮 #8B5CF6 白字 | 4.23 | ✗（大字/粗体 3:1 可过） |
| 昼 DimText #8B8BA3 / 昼面板 #ECEAF8 | 2.80 | ✗ 全场最差 |
| 夜 DimText #9A9AB8 / 夜面板 #22222E | 5.75 | ✓ |
| 体检窗 DimBrush #9AA0B4 / #0F0F1E | 7.28 | ✓ |
| 错误红 #EF4444 / 夜卡片 ≈#262630 | 3.98 | ✗ |
| 成功绿 #22C55E / 夜面板 #22222E | 6.90 | ✓ |
| 警告橙 #F59E0B / 夜面板 #22222E | 7.32 | ✓ |
| 建议 昼Dim #66667A / 昼面板 | 4.72 | ✓ |
| 建议 夜按钮 #7C3AED 白字 | 5.70 | ✓ |
| 建议 夜卡片错误文字 #F87171 | 5.41 | ✓ |

（对比度由 WCAG 相对亮度公式计算，`#FFFFFF14` 等半透明色已合成到底色后取值。）
