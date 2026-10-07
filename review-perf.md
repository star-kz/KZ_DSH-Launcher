# K_launcher 性能评审报告

评审范围：D:\AI_Workplace\K_launcher 全部启动器源码（MainWindow.xaml/.cs、DshPluginService.cs、PluginHealthService.cs、PluginHealthWindow.xaml/.cs、SplashWindow.xaml/.cs、Motion.cs、DshPaths.cs、App.xaml/.cs、AppVersion.cs、AssemblyInfo.cs、K_launcher.csproj、app.manifest、dsh-compat-patch.mjs、migrate-sessions.mjs、contrib/dsh-settings-scope-shim/client.js）及 texture 资源。

总体结论：代码的异步纪律整体不错（文件 IO 基本都 Task.Run 下线、HttpClient 共享、体检已用并发限流），线程/定时器/事件订阅没有泄漏。**性能问题集中在四处：启动链上的串行子进程、日志控制台的热路径、两张全尺寸背景图、插件版本检查的串行联网**。以下按优先级排列。

---

## 高优先级

### P1-1 启动链串行等待两轮 node 子进程（含一次全量目录扫描）
- 位置：MainWindow.xaml.cs:958-1068 StartWebAsync → L963 串行 await CheckIntegrityAsync（L476-533，spawn `node --check`）→ L984 串行 await CompatPatchAsync（spawn `node dsh-compat-patch.mjs`）→ 才 p.Start()。
- 雪上加霜的是 dsh-compat-patch.mjs:55-121 的实现：walk() 递归遍历 `node_modules\@deepseek-ai` 下**全部** js/cjs/mjs，每个文件 readFileSync 全量读入内存（50MB/文件上限），逐文件对 3 条规则做 while(includes)+replace 全串扫描。**即使所有文件都已打过补丁，每次启动仍然全量重扫几百个 JS 文件**，再叠加 node 进程启动本身 ~100-300ms。
- 影响：用户每次点"启动"，先白等 1~3 秒（SSD 上，文件数多时更久），期间 web 服务进程尚未拉起。
- 建议：
  1. CheckIntegrity 与 CompatPatch 互不依赖，改为 `Task.WhenAll` 并行；
  2. CompatPatch 加"已打补丁"快路径：把上次的 DSH 版本号+规则哈希写进 marker 文件（如 `node_modules\@deepseek-ai\.dsh-compat-stamp`），版本未变且 marker 匹配就整段跳过（O(1) 替代全目录扫描）；
  3. 更彻底：补丁检查结果不阻塞启动——先 p.Start()，补丁在后台跑，失败了再提示（补丁幂等且带回滚，风险可控）。

### P1-2 日志追加：每行一个 Dispatcher 工作项 + 整串去重比较
- 位置：MainWindow.xaml.cs:287-353 Append/AppendCore。
- 问题：dsh 子进程 stdout 按行回调，每行都 `Dispatcher.BeginInvoke`（默认 Normal 优先级）。web 服务启动阶段一次吐出几百上千行时，UI 消息循环被海量工作项淹没，输入响应被拖慢；Append 里 lock 内做 `text == _lastAppendText` 的**整串比较**，重复刷屏日志（npm 进度条式输出）每行都付一次 O(行长) 比较。
- 建议：
  1. 生产端按时间窗聚合（如 50ms 或 64 行一批，拼好后一次 BeginInvoke），BeginInvoke 用 `DispatcherPriority.Background` 让输入消息优先；
  2. 去重比较先 `ReferenceEquals` + 长度 + 首/尾字符短路，或直接比较 StringBuilder 尾部区间。

### P1-3 控制台用 TextBox：追加引发全文本重布局，裁剪是整串拷贝
- 位置：MainWindow.xaml:127-132（ConsoleBox 为 IsReadOnly+Wrap 的 TextBox）；MainWindow.xaml.cs AppendCore 中 200K 字符上限裁剪 `ConsoleBox.Text[cut..]`。
- 问题：TextBox 无虚拟化，AppendText 后带 Wrap 的全文本重新测距/布局，日志越长每行追加越贵（接近 O(n)）；到上限后每次裁剪再复制约 15 万字符。高频日志下这条路径是 UI 线程最大的稳定 CPU 来源。
- 建议：换"按行存储"的控件——ListBox/ListView（VirtualizingStackPanel）或 FlowDocument；退而求其次可把上限降到 50K 并只在超过 1.2 倍上限时才裁剪（摊销）。

### P1-4 两张 2336×1669 背景图在 UI 线程同步全尺寸解码
- 位置：MainWindow.xaml.cs:2115-2157 LoadBackground（OnLoaded 调用，CacheOption.OnLoad 立即解码）；texture/Background_0.png、Background_1.png 实测各 ~4.4MB、2336×1669（解码后位图各 ~15.6MB），窗口仅 1200×800。MainWindow.xaml 的 Image 未设 DecodePixelWidth。
- 影响：主窗口加载时 UI 线程解码约 31MB 位图，明显拖慢首屏；且两张常驻内存，其中一张大部分时间是透明的。
- 建议：`BitmapImage.DecodePixelWidth` 设为窗口实际像素宽（如 1600，含 DPI 缩放），解码量降到 1/4 以下；或 `CreateOptions=IgnoreImageCache`+后台线程解码后 Freeze。顺手可把 PNG 转成质量 85 的 JPEG/WebP，文件体积降一个量级。

### P1-5 鼠标移动对 200K 字符全文做无节流 URL 命中扫描
- 位置：MainWindow.xaml.cs:238-243 ConsoleBox_MouseMove。
- 问题：每次 mousemove（高回报率鼠标每秒上百次）都 GetCharacterIndexFromPoint + FindUrlAt 在整段文本上扫描。日志接近 200K 上限时这是纯 UI 线程的连续 CPU 占用。
- 建议：节流到 ~30-50ms 一次，或先用 GetCharacterIndexFromPoint 拿到偏移后只在当前"行/词"范围内找 URL（文本绝大多数情况没有 URL，可先做一次廉价的整串 IndexOf("http") 全局缓存结果，无 URL 时直接跳过）。

---

## 中优先级

### P2-1 SortVersions 为排序 spawn node 进程，且同步阻塞线程池线程
- 位置：MainWindow.xaml.cs:424-470，L451-452 `Task.Run(() => RunCaptureAsync(...)).GetAwaiter().GetResult()`：临时写两个文件、起一次 node 跑 semver 排序（进程冷启动 300-500ms），然后在**线程池线程**上同步等它退出（调用链 L195 LoadVersionsAsync 已在 Task.Run 里，所以卡的是线程池线程而非 UI，但仍是一次无谓的进程往返 + 一个线程被占住数秒）。
- 建议：排序完全可以不 spawn 进程——项目里已有 `DshPluginService.CompareSemver`（DshPluginService.cs:836-892，支持预发布段比较），直接 `versions.Sort(CompareSemver)` 一行替换，省掉进程+临时文件。即使必须对齐 node-semver 语义，也应该 `await RunCaptureAsync(...)` 而不是 GetAwaiter().GetResult()。

### P2-2 插件最新版本检查：N 个插件 N 次串行往返/进程
- 位置：DshPluginService.cs:262-285 ResolveLatestVersionsAsync foreach 串行 await；npm 插件走 NpmLatestAsync（L508-523）**每个插件 spawn 一次 node+npm-cli**（90s 超时，每个进程数百毫秒到数秒）；GitHub 插件 GithubLatestAsync（L782-821）内部 releases/latest 失败后还要再串行请求 tags，最坏每插件 2 次 HTTP。
- 影响：装 5 个 npm 插件时，打开"DSH插件"页要等 5 个串行 npm 进程，常见 5-15 秒。且 MainWindow.xaml.cs:111-116 的 5 分钟自动扫描会反复支付这笔开销。
- 建议：照搬 PluginHealthService.cs:63-75 的成熟模式——HTTP 直查 `registry.npmmirror.com/<pkg>/latest`（HttpClient 已共享）+ SemaphoreSlim(4) 并发 + Task.WhenAll，比 spawn node 快一个数量级且天然并行；GitHub 侧同样 Task.WhenAll 并行（注意 GitHub 未认证限流 60 次/时，并发限流 4 即可）。

### P2-3 ScanPlugins 每插件重复读解析 cordis.patch.yml
- 位置：DshPluginService.cs:208 循环内 `IsPluginEnabled(paths, info)` → L412-417 → L399-409 ReadDisabledIds **每个插件重读+重扫一遍** cordis.patch.yml。PluginHealthService.cs:174 ScanLocal 复用 ScanPlugins，体检窗口也付这份成本。
- 建议：循环外读一次 ReadDisabledIds，传 HashSet 进循环（IsPluginEnabled 加个接受预读集合的重载）。N 个插件从 N+1 次文件读降为 1 次。

### P2-4 日志落盘：每秒一次 Exists/Length/AppendAllText，超限截断读全文件
- 位置：MainWindow.xaml.cs:356-375 FlushLogBuffer（_logFlushTimer 每秒触发，L119-121）。
- 问题：每秒 File.Exists + FileInfo.Length + File.AppendAllText（每次开/关句柄）；文件超 5MB 时 File.ReadAllText 读入整个文件再写回后一半——一次 ~10MB 的同步 IO 发生在 UI 线程触发的回调里。
- 建议：保持 FileStream/StreamWriter 常开（进程退出时 flush）；大小检查可以每 30-60 秒一次；截断改为"重命名旧文件 + 新写"，避免全量读写；或至少把截断分支挪到 Task.Run。

### P2-5 模式切换反复创建 BrushConverter 与 DropShadowEffect
- 位置：MainWindow.xaml.cs:2209 BrushOf 每次 new BrushConverter()；L1260-1288 UpdateSidebarSelection 每次切换创建 2 个 BrushConverter + 10 个 DropShadowEffect。
- 问题：BrushConverter 可缓存静态实例（或直接用 (Brush)new BrushConverter() 一次转好缓存为 frozen SolidColorBrush）；DropShadowEffect 是软件渲染模糊，挂在按钮上会使其每次重绘走软渲路径，10 个按钮 × 每次切换新建也浪费。侧栏还有 CompositionTarget.Rendering 帧循环（L2438-2444）每帧改 5 个按钮的 DropShadowEffect.Opacity——帧循环本身逻辑正确无泄漏，但动画 DropShadowEffect 属性会让该按钮每帧重新软渲模糊。
- 建议：画刷/效果实例建一次复用；帧动画只动 Opacity/Transform（RenderTransform），避免在帧循环里碰 Effect 属性（可考虑把阴影透明度动画改为对一层纯色 Border 的 Opacity 动画，合成器就能处理）。

---

## 低优先级 / 可不改

- PluginHealthService.cs:331-413 FindOrphans：BFS 闭包对每个包串行 ReadAllText+JsonDocument.Parse，pnpm 平铺 node_modules 下是数百次小文件同步读。一次性操作、已在 Task.Run 里，可接受；想更快可 Parallel.ForEach + 解析用 JsonDocument 池化无必要。
- PluginHealthWindow.xaml.cs:85-90 逐行 ObservableCollection.Add：行数 = 插件数（几十），无所谓。
- DshPluginService.cs:351/364/380 MatchRowId/RowIsDisabled 用非编译 Regex 逐行：cordis.patch.yml 是小文件，影响可忽略；洁癖可改 [GeneratedRegex]。
- DshPaths.cs:108-115 ReadVersion 用 Regex 扫整个 package.json 文本：文件小，OK。
- migrate-sessions.mjs（38 行）：离线手动工具，性能无要求。L15 固定等 800ms 属保守初始化等待，可接受。

---

## 做得好的地方（值得保持）

- HttpClient 静态共享（DshPluginService.cs:243-257、PluginHealthService.cs:38-46），避免 TIME_WAIT 累积——注释也说明了对原因的认知。
- PluginHealthService 体检：本地扫描 Task.Run 下线 + npm 查询 SemaphoreSlim(4) 并发 + HTTP 直查 registry（L52-84）——这正是 DshPluginService.ResolveLatestVersionsAsync 应该抄的作业。
- UiItem 全属性 INotifyPropertyChanged（DshPluginService.cs:63-107），避免靠布局时序刷新。
- CompositionTarget.Rendering 订阅/退订成对（EnsureSideRenderLoop/StopSideRenderLoop，MainWindow.xaml.cs:2438-2444），帧循环按需启停，无泄漏；启动器托盘/子进程在 Closed 里正确清理（L122-128）。
- 单实例 Mutex + 命名事件唤出（App.xaml.cs:17-56）、Splash 最短 700ms 展示防闪烁，动效生命周期（Completed 移除泡沫、骨架屏 Storyboard 随触发器停止）都处理正确。
- 主列表 ListBox 未破坏虚拟化（自定义 DataTemplate 不影响 VirtualizingStackPanel），条目上限 500 可控。
- 安全细节到位：SafeTokenRe 白名单防命令注入（DshPluginService.cs:505）、compat-patch 幂等+备份+语法校验+失败回滚（dsh-compat-patch.mjs:107-120）。

---

## 建议的落地顺序

1. **P1-1** CompatPatch marker 快路径 + 启动链并行化（用户每次启动都感知）。
2. **P1-2 + P1-3** 日志聚合 + 控件替换或裁剪摊销（日志量大时 UI 卡顿的主因）。
3. **P1-4** 背景图 DecodePixelWidth（一行改动级别的收益）。
4. **P2-2** 版本检查并发化 + 改 HTTP 直查（有现成代码可抄）。
5. **P2-1** SortVersions 换用 C# 内 CompareSemver（删代码还变快）。
6. 其余按余力。
