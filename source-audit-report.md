# DSH-Launcher v0.0.5 alpha 源码审计报告

> 只读审计，未改动任何源码。审计范围：MainWindow.xaml/.cs、DshPluginService.cs、DshPaths.cs、App.xaml/.cs、K_launcher.csproj、migrate-sessions.mjs、dsh-compat-patch.mjs。
> 已排除 v0.0.5 已修项。整体架构清晰（单窗口 + 静态服务类 + 两个 node 脚本），单实例/托盘/昼夜切换/侧栏交互均正常。

## P1 功能性缺陷（3 项）

1. **远程列表分页记账按"条"而非"页"递增** — MainWindow.xaml.cs:1165-1168（AppendRemotePageAsync）超 500 条时逐条 RemoveAt(0) 且每删 1 条 `_fetchStartPage++`；1219-1223（PrependRemotePageAsync）逐条删尾部且 `_fetchEndPage--`。10 条=1 页：删整页后 _fetchStartPage 从 1→11 而非 2；向上翻页 PrependRemotePageAsync(_fetchStartPage-1) 会重复请求已在列表中的页→条目重复；删不足整页时页号与剩余条目错位→空洞。修复：按删除条数/10 折算页数，或由首条 serial 反推页号。
2. **web 进程 Exited 回调与手动重启竞态** — MainWindow.xaml.cs:601-636：Exited 在线程池触发，605-606 无条件 `_webRunning=false`、`_webProcess=null`。(a) RestartWebAsync(661) Kill+WaitForExit 期间事件异步送达，606 可能在 597 已赋新进程后把 _webProcess 清 null → 启动器失去对运行中 web 的掌控（停止按钮失效）；(b) 旧进程 exitcode!=0 且 628 解析出故障包时，631 `_ = StartWebAsync()` 会在新进程已运行后再次启动 → 双 web 进程争 3080 端口。修复：回调内先比对闭包捕获的进程与 _webProcess 再清理状态。
3. **搜索网络异常被吞、伪装成"没有更多"** — DshPluginService.cs:573 SearchDshPluginReposAsync `catch{}` 返回空表（注释称"交给调用方处理"但无异常上抛）；MainWindow.xaml.cs:1174-1178 把空页解释为 `_fetchHasMore=false`。一次 DNS/限流抖动 = 用户被告知插件只有这么多。修复：异常上抛，调用方 catch 后提示可重试。

## P2 体验/资源/安全（8 项）

4. **UI 线程同步阻塞**：446-447 CheckIntegrity 内 `Task.Run(...).GetAwaiter().GetResult()`（UI 线程跑 node --check 卡数秒）；486/667 StopWebProcess、RestartWebAsync 在 UI 线程 `Kill+WaitForExit(5000)` 最长冻结 5 秒。全部改 await。
5. **ScanPlugins 同步 IO 跑在 UI 线程**：984/1014/1037 及定时器 113 调用 LoadPluginsAsync 首句即 ScanPlugins（node_modules 目录枚举）→ 每次刷新列表卡顿。
6. **逐行日志洪泛**：AppendCore(298) 每行 File.AppendAllText（逐行开关句柄）+ Dispatcher.BeginInvoke 逐行 ScrollToEnd；ConsoleBox 无长度上限 → pnpm 重输出时 IO/UI 双洪泛、内存无限涨。建议批量落盘（定时 flush）+ ConsoleBox 保留最近 N 行。
7. **HttpClient 逐次新建**：DshPluginService.cs:240/522/550/581 每次 `new HttpClient` → TIME_WAIT 累积（自动扫描每分钟一轮）；799 与 MainWindow.xaml.cs:1403 的 `new CancellationTokenSource(timeoutMs)` 未 Dispose。改进程级 static client。
8. **UiItem 通知不完整**：DshPluginService.cs:63-131 仅 Desc 有 INPC；Text/Suffix/State 无通知 → RenumberRemoteItems(1252-1262) 修改已有条目 Text 时 UI 不刷新，目前靠布局时序侥幸显示，prepend 后必现旧序号残留。
9. **自动扫描扰民**：MainWindow.xaml.cs:102-126 每分钟逐插件 npm view / GitHub releases 查询且 `_items.Clear()` 重填 → 限流风险 + 选中项/滚动位置每分钟被打断。建议缓存 30 分钟 + 仅可见时扫。
10. **命令拼接注入面**（外部数据落 shell/PS）：699-702 update-dsh.ps1 `-TargetVersion '<npm 版本串>'`（单引号 PS 注入）；DshPluginService.cs:484 `npm view "<远端 package.json name>"`；1340 clone 的 GithubUrl 未加引号。低概率但修复便宜：ArgumentList 传参或白名单 `^[\w@/.:-]+$`。
11. **SetWebUiTheme 正则跨段风险**：1702-1724 `(?s)` 从第一个 ui-theme: 懒匹配到其后第一个 preference:，settings.yaml 中间夹其它带 preference 的段会改错键。
12. **StartButton 文案不一致**：XAML"从当前版本启动" vs 代码运行后"启动/重启"（宽度 113 固定，文案变长截断）。

## P3 工程卫生（择要）

- 869-874 ApplyMode 与 1128-1133 LoadRemotePluginsFreshAsync 双重重置 fetch 状态（_fetchSeq 双递增）；1107 与 1130 重复赋 _fetchQuery。
- 1250 魔法数 `(int)_currentMode != 2 && != 4` 耦合枚举序，CurrentModeCollection 顺序一变即静默失效。
- 557 GetTrayIcon：Draw.Icon 未释放、硬编码 "DSH-Launcher.exe"；829-840 UpdateSidebarSelection/BrushOf 每次新建 Brush 未 Freeze。
- 879 FillVersions 与 336-338 内联填充两份近似逻辑；DshPluginService.cs:768-812 与 MainWindow.xaml.cs:1577-1590 RunCaptureAsync 双实现应合并。
- DshPaths.cs:47-49 找不到 node.exe 时报"未找到 DSH 安装目录"——真实原因是 PATH 缺 node，误导。
- 日志 DSH-Launcher.log 无轮转无上限；ScanPlugins 每插件触发 ReadDisabledIds → cordis.patch.yml 整读 N 遍（382 行 catch 吞错）。

## 辅助脚本

**migrate-sessions.mjs**：整体干净（锁定/失败分类、退出码规范）。弱点：15 行固定 `sleep 800ms` 等插件启动属竞态启发，冷启动慢机 sessionPersistence 可能未就绪直接 TypeError；每个会话 `open("write")` 无超时，单个损坏会话可挂起整个脚本（C# 侧 CTS 可兜底，建议脚本内也加）。

**dsh-compat-patch.mjs**：幂等 + 语法校验 + 回滚设计值得肯定。两个问题：
- 94 行仅在 .bak 不存在时备份 → DSH 升级后重打补丁若 --check 失败，回滚会把**旧版本**备份写回 → 版本错配损坏。应无条件重备或带时间戳备份。
- 纯字节特征串匹配：上游 DSH 重构（改空格/引号）后规则**静默失配**，"无待修补目标"与"已打补丁"不可区分 → 用户误以为已受保护。建议失配时显式告警。

## 构建（K_launcher.csproj）

- 15+21 行：根目录 CurrentDaytime.png 作 Resource 嵌入，但运行时从 texture\ 文件系统读取 → 死资源（体积白增）+ 根目录文件与 texture\ 重复。删 Resource 项与根目录冗余文件。
- 26-48 行 DeployToDshGui：硬编码 `D:\AI_Workplace\DeepSeek Harness GUI` 绝对路径（换机/CI 即坏），且无条件复制 .pdb 进发行目录。建议环境变量参数化 + Release 排除 pdb。

## 结论

基础功能可用。优先修 3 个 P1（分页记账、Exited 竞态、搜索吞异常）——均为用户可感知的正确性缺陷；P2 中 UI 冻结（4/5/6）与 HttpClient 复用（7）改动小收益大。
