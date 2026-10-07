# K_launcher 代码审计报告（R2）

- 审计对象：D:\AI_Workplace\K_launcher 全部源码（MainWindow.xaml/.cs、PluginHealthWindow.xaml/.cs、SplashWindow.xaml/.cs、App.xaml/.cs、DshPaths.cs、DshPluginService.cs、PluginHealthService.cs、Motion.cs、AppVersion.cs、AssemblyInfo.cs、K_launcher.csproj、app.manifest、migrate-sessions.mjs、dsh-compat-patch.mjs、contrib/dsh-settings-scope-shim/*）
- 方式：只读静态审计（未修改任何文件）；关键行号逐一回读复核；ProfileAi 路径经真实磁盘验证
- 分级：P1 严重（数据丢失/进程泄漏/功能不可控）｜P2 应修（明确错误行为）｜P3 建议（边角/健壮性）

---

## P1 严重

### P1-1 双击「启动」可拉起两个 dsh web 进程，先起者成永久孤儿
**位置**：MainWindow.xaml.cs:958-1068（关键行 960、963、979、1066）
- 根因：`StartWebAsync` 在 960 行检查 `_busy`，但 `_busy = true` 直到 979 行才设置，中间隔着 `await CheckIntegrityAsync()`（963 行，含真实文件 IO，窗口足够大）。双击「启动」→ 两次调用都通过 960 行检查 → 起两个 `dsh web`。
- 后果：`_webProcess` 只登记后起的进程；先起进程的 `Exited` 回调里 `ReferenceEquals` 失败不清状态，`Closed` 事件（122-128 行）也只杀登记的进程 → 先起者永久驻留占端口。
- 修法：把 `_busy = true;` 提到 960 行检查的同时（`if (_paths is null || _busy) return; _busy = true;`），用 try/finally 包住全方法（finally 已在 1064-1067 行复位，直接复用即可）。

### P1-2 远程插件列表翻页失败后该页数据永久丢失
**位置**：MainWindow.xaml.cs:1635-1684（关键行 1642）
- 根因：`AppendRemotePageAsync` 在 1642 行 **fetch 之前** 就执行 `_fetchEndPage = page`；网络异常走 catch 仅提示「可滚动到底重试」，但再滚到底请求的是 `_fetchEndPage + 1`（1818-1821 行）→ 失败页被跳过，该页约 10 条结果永远不显示。
- 与 1676 行注释自述意图（失败不应吞页）相悖。
- 修法：`_fetchEndPage = page` 移到确认数据成功追加之后（或 catch 中回滚 `_fetchEndPage = page - 1`）。`PrependRemotePageAsync` 同理检查 `_fetchStartPage` 赋值时机。

### P1-3 彻底退出时不取消/不清理在途安装、更新子进程
**位置**：MainWindow.xaml.cs:939-944（ExitApplication）、122-128（Closed）、RunStreamingAsync 的 `using var p`
- 根因：退出只 `_webProcess?.Kill(entireProcessTree: true)`；不 `_opCts?.Cancel()`，而 `RunStreamingAsync` 里 `using var p` 的 Dispose **不会杀进程**。更新 dsh / 装插件途中退出 → 孤儿 powershell/npm/node 进程继续写盘 → 半成品安装（node_modules 处于中间态）。
- 修法：`ExitApplication` / `Closed` 中先 `try { _opCts?.Cancel(); } catch {}`，并保证各 Run*Async 在 ct 取消时 `p.Kill(entireProcessTree: true)`（RunStreamingCaptureAsync 2090-2091 行已是正确范本，推广到其余两处）。

---

## P2 应修

### P2-1 插件激活自愈逻辑无线程安全，且正则对带前缀日志失效
**位置**：MainWindow.xaml.cs:640-706
- `InspectBootLine` 被 `OutputDataReceived` / `ErrorDataReceived` 两个线程池回调并发调用；`_bootPendingPlugins`（HashSet，641 行）与 `_shimAutoTried`（bool，642/669-670 行）无锁：两条日志行同时到达时可能双双通过检查 → 并发执行两次 `dsh plugin add` 写同一 profile package.json。
- 正则 `^([\w@./-]+): pending \(waiting for service: ([\w-]+)\)`（647 行）锚定行首；dsh 日志若带时间戳/ANSI 颜色前缀则永不匹配，自愈静默失效。建议去掉 `^` 或先剥离 ANSI 序列。

### P2-2 撤销重装不走 BeginOp、不校验当前模式
**位置**：MainWindow.xaml.cs:871-888（UndoDeleteAsync）、1955（RunDshPluginAddAsync）、1397（LoadPluginsAsync）
- `UndoDeleteAsync` 直接 `SetBusy(true)` + `InstallPluginAsync`，无进度条、不可取消；
- `RunDshPluginAddAsync` 在 1955 行用全局 `_opCts?.Token`（撤销路径下为 `CancellationToken.None`），而非调用方 token；
- 撤销成功后 `await LoadPluginsAsync()`（884 行）只查 modeGeneration，60 秒撤销窗口内用户切到「DSH版本」等其它模式时，会把插件列表刷进错误模式的列表框。
- 修法：撤销走标准 BeginOp/EndOp；刷新前校验 `_currentMode == 插件列表`。

### P2-3 MainWindow.RunCaptureAsync 取消时不杀进程，且超时异常逃逸
**位置**：MainWindow.xaml.cs:2096-2109（RunCaptureAsync）、1914（InstallFromGithubSpecAsync 的 20s probeCts 调用）
- `WaitForExitAsync(ct)` 取消抛 OCE，`using var p` 不杀进程 → npm view 进程泄漏；
- 20 秒探测超时后 OCE 一路抛到 `InstallPluginAsync` 的调用方（被外层泛泛 catch 显示「失败」），用户无法区分「网络超时」与「安装失败」。
- 修法：对照 2090-2091 行补上 OCE→Kill；GitHub 探测处单独 catch OCE 并回退为「跳过预检继续装」。

### P2-4 翻页加载中滚轮把用户拽回列表顶部
**位置**：MainWindow.xaml.cs:1811-1831
- `_fetchBusy` 且 `_fetchHasMore` 时在底部向下滚 → 落入 1823-1826 的 `else if` → `ScrollToTop()`。用户视角：每次滚到底都被甩回开头。修法：`_fetchBusy` 时该分支直接 return（不滚动）。

### P2-5 DshPluginService.ComparePre 预发布段长度不同判定反向
**位置**：DshPluginService.cs:871-892
- `alpha` vs `alpha.1`：i=1 时 x=""（非数字）、y="1"（数字）→ 888 行 `if (yNum) return 1` → 判定 1.0.0-alpha **>** 1.0.0-alpha.1，违反 semver（应为 <）。
- 后果：已装 `x-alpha`、远端 `x-alpha.1` 时 `PluginInfo.HasUpdate` 漏报更新。
- 注意 PluginHealthService.CompareSemVer:686-700 有正确的 `i >= pa.Length` 越界检查——两处实现不一致，建议统一为后者逻辑。

### P2-6 「体检」按钮可开任意多个 PluginHealthWindow
**位置**：MainWindow.xaml.cs:813-818
- 每次点击 `new PluginHealthWindow(_paths).Show()`。建议持有单例引用：已打开则 `Activate()`。

---

## P3 建议

| # | 位置 | 问题 |
|---|------|------|
| 1 | MainWindow.xaml.cs:2280-2328 | `SetWebUiTheme`：settings.yaml 若把 ui-theme 写成行内标量 `ui-theme: dark`（2295 行 `StartsWith("ui-theme: ")` 会命中），会在其下插入缩进的 `  preference:` → 同键既标量又映射，产出非法 YAML |
| 2 | MainWindow.xaml.cs:527-530 | `CheckIntegrityAsync` 提示硬编码「E盘=」，根目录可在任意盘（标签误导） |
| 3 | MainWindow.xaml.cs:114 vs 132 | 自动扫描实际 5 分钟，注释写「每 1 分钟」——注释过时 |
| 4 | MainWindow.xaml.cs:1733-1739 | `IsInstalledRemote` 用裸 repo 名匹配已装集合，常见重名仓库（如 `dsh-plugin`）误判「已安装」而不显示 |
| 5 | MainWindow.xaml.cs:446-454 | `SortVersions` 临时 json/js 文件在 try 内异常时泄漏（delete 走不到） |
| 6 | MainWindow.xaml.cs:946-956 | `GetTrayIcon` 的 `ExtractAssociatedIcon` 返回的 Icon 未随 NotifyIcon.Dispose 显式释放（进程生命周期一次，轻微） |
| 7 | App.xaml.cs:23-29 | 单实例唤出竞态：第二实例 `EventWaitHandle.OpenExisting` 早于第一实例创建事件时，唤出静默失败、实例直接退出，用户无感知 |
| 8 | dsh-compat-patch.mjs:55-66 | `walk` 用 `Dirent.isDirectory()`，symlink/junction 返回 false → pnpm 布局下 `@deepseek-ai/*` 链接目录被整体跳过，补丁静默失效（当前 npm 平铺安装不受影响，属前瞻风险） |
| 9 | PluginHealthWindow.xaml.cs:60-107 | 连续点「重新体检」：旧任务的 finally 会提前把按钮重新置亮（新任务还在跑），且新旧 `_cts` 未串行 await；无实际数据错乱（旧任务写回前有 ct 检查），仅按钮状态抖动 |
| 10 | app.manifest:8 | `requireAdministrator` 使启动器及其拉起的所有子进程（含 dsh web、浏览器）长期提权运行——设计取舍，建议复核是否仍然必须 |
| 11 | migrate-sessions.mjs:15 | 固定 `setTimeout(800)` 等插件就绪，慢机器上可能不够；可接受，留档 |

---

## 已排除的怀疑点（审计后确认无 bug）

1. **DshPluginService.FetchPackageJsonAsync（635-659）URL 构造**：`LastIndexOf('@')` 对 `@scope/name`（at=0，跳过拆分）与 `name@ver` 均正确；registry.npmmirror.com 接受未编码的 scoped 路径。IsSafeToken 虽允许 `..`，但仅用于 Directory.Exists 与带引号命令行参数，无注入面。
2. **PluginHealthService.SemVerSatisfies（480-510）与 CompareSemVer（676-701）**：^/~/通配/||/连写区间实现核对无误；连字符范围返回 null（未知）按放行，预发布门槛含 dsh 的 `-0` 约定。FindOrphans 的 .package-map.json + BFS 依赖闭包、并发限流 4 均正确。
3. **SetPluginEnabled（DshPluginService.cs:420-468）**：YAML 行级改写（移除本插件 disabled 记录 → 按需补 → 空则补 `[]`）逻辑闭环。
4. **动画竞争**：PlayClickEffect（2337-2381）与 LayoutSidebar（2518-2553）共用同一 ScaleTransform，但弹跳动画 FillBehavior.Stop 结束后回落本地值，无持久劫持；EntranceCascade（611-623）作用于容器 Opacity、WireSidebar（2407-2417）作用于子按钮 Opacity，属性层级不同。
5. **DshPaths.ProfileAi 路径**：`profiles\node_modules\@deepseek-ai` 看似缺 profile 段，经真实磁盘验证 `C:\Users\19773\.dsh\profiles\node_modules\@deepseek-ai\dsh\package.json` 存在，CheckIntegrityAsync 对比路径正确。
6. **contrib/dsh-settings-scope-shim/client.js**：describe/update + revision 乐观并发、写入被拒后重读对齐、document-updated 失效重读，逻辑闭环；cordis.patch.yml 与 package.json 的 dsh.bundle 声明一致。

## 修复优先级建议

1. 先修 P1-1（一行移动即可，消除双进程+孤儿）与 P1-2（回滚 _fetchEndPage，一行级改动）——成本最低、收益最大。
2. P1-3 退出清理与 P2-3 取消杀进程可合并做：统一所有 Run*Async 的取消语义。
3. P2-5 semver 比较建议直接让 DshPluginService 复用 PluginHealthService.CompareSemVer，消除双实现。
4. P2-1 正则放宽 + Interlocked/锁保护两个字段。
