using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Controls;
using System.Windows.Threading;
using Draw = System.Drawing;
using Forms = System.Windows.Forms;
// 消歧：UseWindowsForms 带来的隐式全局 using 与 WPF 类型撞名，统一锚定到 WPF 侧
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Orientation = System.Windows.Controls.Orientation;

namespace K_launcher;

public partial class MainWindow : Window
{
    private DshPaths? _paths;
    private readonly ObservableCollection<UiItem> _items = new();
    private string[] _versionCache = Array.Empty<string>();
    private CurrentModeCollection _currentMode = CurrentModeCollection.DSH版本;
    private Process? _webProcess;
    private bool _webRunning;
    private bool _busy;
    private readonly object _logLock = new();
    private string _logFile = "";
    // 控制台防刷屏折叠状态：连续重复输出的内容只计次不逐条显示
    private string? _lastAppendText;
    private int _lastAppendRepeat;
    private Forms.NotifyIcon? _trayIcon;
    private bool _reallyExit;
    private BitmapImage? _iconNight, _iconDay;
    private readonly List<System.Windows.Controls.Button> _sideButtons = new();
    private double _sideAngle;
    // （侧栏惯性/归位计时器已迁移到 CompositionTarget.Rendering 帧循环，见 SideRenderTick）

    /// <summary>F16 web 状态灯三态。</summary>
    private enum WebStatus { Stopped, Starting, Running }

    // 日志批量落盘（P2：避免逐行 IO 洪泛）
    private readonly StringBuilder _logBuffer = new();
    private readonly DispatcherTimer _logFlushTimer;
    // 控制台批量聚合（P2-perf：攒批后 Background 优先级统一刷新，最多每 ~100ms 一次）
    private readonly StringBuilder _consoleBuffer = new();
    private bool _consoleFlushScheduled;
    private DateTime _lastConsoleFlush = DateTime.MinValue;
    // F16 web 三态状态灯
    private WebStatus _webStatus = WebStatus.Stopped;
    // 启动器设置持久化（夜间模式 / 自动打开浏览器 / 上次模式）
    private readonly LauncherSettings _settings = LauncherSettings.Load();
    // Web 就绪后从输出解析出的完整 URL（含 token）
    private string? _webUrl;
    // 每次启动进程只自动打开一次浏览器
    private bool _webAutoOpened;
    // 插件体检窗单实例（P2-6：已打开则激活，不再 new）
    private PluginHealthWindow? _healthWindow;
    // 刚被本启动器停止的 web 进程 PID（端口占用预检的宽限判断用）
    private int _lastKilledWebPid;
    // F1：版本 -> 发布日期(yyyy-MM-dd)，取自 npm view time
    private Dictionary<string, string> _versionDates = new(StringComparer.OrdinalIgnoreCase);
    // 鼠标悬停找 URL 的节流时间戳
    private DateTime _lastUrlHoverCheck = DateTime.MinValue;
    // F17 侧边栏滚轮惯性（CompositionTarget.Rendering 帧驱动，与界面刷新同帧，杜绝 DispatcherTimer 卡顿）
    private double _sideWheelVelocity;
    private bool _sideRenderHooked;
    private DateTime _sideLastFrame;
    // 归位/归中动画状态（_sideAnimSw 非 null 表示进行中）
    private double _sideAnimFrom, _sideAnimTo;
    private int _sideAnimMs;
    private System.Diagnostics.Stopwatch? _sideAnimSw;

    // 插件获取（GitHub 主题搜索分页）状态
    private string? _fetchQuery;
    private int _fetchStartPage = 1;
    private int _fetchEndPage;
    private bool _fetchHasMore = true;
    private bool _fetchBusy;
    private readonly HashSet<string> _installedKeys = new(StringComparer.OrdinalIgnoreCase);

    // 模式切换 / 拉取并发的保护：切换模式时 +1 使所有在途加载器失效；拉取页用 _fetchSeq 归属当前“全新加载”
    private int _modeGeneration;
    private int _fetchSeq;

    private string _fetchTopic = "dsh-plugin";

    /// <summary>web 启动因插件崩溃后自动禁用+重启的修复轮数（手动启动时清零，限制循环）。</summary>
    private int _bootRepairTries;
    /// <summary>插件自动扫描定时器：窗口显示、置顶且处于"DSH插件"模式时每 1 分钟自动扫描一次。</summary>
    private readonly DispatcherTimer _pluginAutoScanTimer;
    private readonly DispatcherTimer _orbGuardTimer;   // 悬浮球存活守卫（构造函数里启动）

    /// <summary>防止自动扫描重入（扫描耗时可能超过 1 分钟）。</summary>
    private bool _autoScanRunning;
    public MainWindow()
    {
        InitializeComponent();

        // 标题处显示版本号（版本号单独储存在 AppVersion.cs）
        Title = Title + " " + AppVersion.Version;

        VersionList.ItemsSource = _items;
        VersionList.SelectionChanged += (_, _) =>
        {
            UpdateButtonsForSelection();
            // Ctrl/Shift 多选：跳过介绍文档加载，只显示占位提示；管理按钮读取完整 SelectedItems 快照
            if (VersionList.SelectedItems.Count > 1)
            {
                string hint = "已选 " + VersionList.SelectedItems.Count + " 项（多选时不加载介绍）";
                foreach (UiItem it in VersionList.SelectedItems)
                    if (it.CanExpand) it.Desc = hint;
                return;
            }
            if (VersionList.SelectedItem is UiItem sel && sel.CanExpand)
                _ = Task.Run(() => LoadItemDescAsync(sel));
        };

        Loaded += OnLoaded;
        Loaded += EntranceCascade;
        Closing += Window_Closing;
        CreateTrayIcon();

        _pluginAutoScanTimer = new DispatcherTimer
        {
            // P2 限流：每分钟逐插件联网查版本有限流风险且打断选中，降为 5 分钟
            Interval = TimeSpan.FromMinutes(5)
        };
        _pluginAutoScanTimer.Tick += PluginAutoScan_Tick;

        // 日志每秒批量落盘
        _logFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _logFlushTimer.Tick += (_, _) => FlushLogBuffer();
        _logFlushTimer.Start();

        // 悬浮球存活守卫（10s）：按模式"该显示"但球不可见（异常隐藏/动画事故）→ 自愈重开
        _orbGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _orbGuardTimer.Tick += (_, _) =>
        {
            try
            {
                int mode = _settings.EffectiveOrbMode;
                bool shouldShow = mode != 2 && (mode == 1 || !IsVisible);
                if (shouldShow && _paths is not null && (_orb is null || !_orb.IsVisible))
                    ShowOrb();
            }
            catch { }
        };
        _orbGuardTimer.Start();
        Closed += (_, _) =>
    {
        // P1-3：彻底退出时先取消在途安装/更新任务（Run*Async 取消时会 Kill 子进程树）
        try { _opCts?.Cancel(); } catch { }
        try { _webProcess?.Kill(entireProcessTree: true); }
        catch { }
        try { _trayIcon?.Dispose(); }
        catch { }
    };

    }
    /// <summary>
    /// 定时器回调：窗口显示、置顶且处于"DSH插件"模式时自动扫描一次插件（间隔见 _pluginAutoScanTimer 初始化，当前 5 分钟）。
    /// </summary>
    private async void PluginAutoScan_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible || _currentMode != CurrentModeCollection.DSH插件 || _busy)
            return;

        if (_autoScanRunning)
            return;

        _autoScanRunning = true;
        try
        {
            await LoadPluginsAsync(true);
        }
        catch
        {
            Append("!! [警告] 自动扫描插件失败" + "\n");

        }
        finally
        {
            _autoScanRunning = false;

        }

    }

    protected override void OnClosed(EventArgs e)
    {
        _pluginAutoScanTimer.Stop();
        base.OnClosed(e);
    }

    /// <summary>
    /// ================= 初始化 =================
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _pluginAutoScanTimer.Start();
        WireButtonEffects();
        WireSidebar();

        try
        {
            _paths = DshPaths.Locate();
            if (_paths is null)
            {
                Append("!! [错误] 未找到 DSH 安装目录（dsh.cmd / node_modules\\@deepseek-ai\\dsh）。\n");
                System.Windows.MessageBox.Show("未找到 DSH 安装目录。\n请将 DSH-Launcher.exe 放在 DSH 根目录，或与 \"DeepSeek Harness GUI\" 文件夹同级运行。",
                    "DSH Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _logFile = Path.Combine(_paths.Root, "DSH-Launcher.log");
            SetIcon();
            // 设置持久化：先按上次保存恢复昼夜，再加载背景（LoadBackground 内部按 _timeMode 应用主题）
            _timeMode = _settings.NightMode ? TimeMode.Night : TimeMode.Daytime;
            LoadBackground();
            EnsureWebActions();

            Append("==== DSH Launcher 启动 ====\n");
            Append("DSH 根目录: " + _paths.Root + "\n");
            Append("日志文件: " + _logFile + "\n");

            RefreshInstalledVersion();
            _ = CheckLauncherUpdateAsync();
            _ = Task.Run(LoadVersionsAsync);
            // 设置持久化：恢复上次使用的侧栏模式（0=DSH版本 为默认，无需再切）
            if (_settings.LastMode is >= 0 and <= 4 && _settings.LastMode != (int)CurrentModeCollection.DSH版本)
                SetMode((CurrentModeCollection)_settings.LastMode);
            // 并存模式：启动即出悬浮球（互斥模式下球在主窗关闭时才出现，此处不启动）
            if (_settings.EffectiveOrbMode == 1) ApplyOrbMode();
        }
        catch (Exception ex)
        {
            Append("!! [错误] 初始化失败: " + ex.Message + "\n");
        }
    }

    private void SetIcon()
    {
        try
        {
            Icon = new BitmapImage(new Uri("pack://application:,,,/DSH_ICO.ico"));
        }
        catch { }
    }


    private string? ResolveTexture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string texturePath = Path.Combine(dir.FullName, "texture");
            if (Directory.Exists(texturePath))
            {
                return texturePath;  
            }
            dir = dir.Parent;        
        }
        return null;                
    }

    private void ConsoleBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        int idx = ConsoleBox.GetCharacterIndexFromPoint(e.GetPosition(ConsoleBox), false);
        string? url = idx >= 0 ? FindUrlAt(ConsoleBox.Text, idx) : null;
        if (url is null) return;
        e.Handled = true;
        OpenUrl(url);
    }

    private void ConsoleBox_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // P2-perf：~100ms 节流 + 整串无 "http" 时短路，避免高回报率鼠标对长日志反复全文扫描
        var now = DateTime.UtcNow;
        if ((now - _lastUrlHoverCheck).TotalMilliseconds < 100) return;
        _lastUrlHoverCheck = now;
        string text = ConsoleBox.Text;
        if (text.IndexOf("http", StringComparison.OrdinalIgnoreCase) < 0)
        {
            if (ConsoleBox.Cursor != System.Windows.Input.Cursors.Arrow)
                ConsoleBox.Cursor = System.Windows.Input.Cursors.Arrow;
            return;
        }
        int idx = ConsoleBox.GetCharacterIndexFromPoint(e.GetPosition(ConsoleBox), false);
        bool over = idx >= 0 && FindUrlAt(text, idx) is not null;
        ConsoleBox.Cursor = over ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
    }

    private static string? FindUrlAt(string text, int idx)
    {
        if (idx < 0 || idx >= text.Length) return null;
        int s = idx, e2 = idx;
        while (s > 0 && !char.IsWhiteSpace(text[s - 1]) && text[s - 1] != '"' && text[s - 1] != '<') s--;
        while (e2 < text.Length && !char.IsWhiteSpace(text[e2]) && text[e2] != '"' && text[e2] != '>') e2++;
        string token = text.Substring(s, e2 - s).TrimEnd('.', ',', ';', ':', '!', '?');
        return token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               token.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? token
            : null;
    }

    private void VersionList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (VersionList.SelectedItem is not UiItem item) return;
        if (string.IsNullOrWhiteSpace(item.GithubUrl)) return;
        e.Handled = true;
        OpenUrl(item.GithubUrl);
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Append("!! [错误] 打开链接失败: " + ex.Message + "\n");
        }
    }

    private void RefreshInstalledVersion()
    {
        InstalledVerText.Text = _paths?.GetInstalledVersion() ?? "未知";
    }

    /// <summary>
    /// ================= 控制台 + 日志 =================
    /// </summary>
    /// <param name="text"></param>
    internal void Append(string text)
    {
        // 防刷屏：dsh 0.1.7+ 对不兼容插件在每次 profile 重载时都重复打印同一条长警告，
        // 完全相同的内容连续重复时折叠为计数提示，不再逐条刷屏。
        lock (_logLock)
        {
            if (text == _lastAppendText)
            {
                _lastAppendRepeat++;
                return;   // 重复内容先折叠，等到出现新内容时统一结算
            }
            _lastAppendText = text;
            text = FlushRepeatCountLocked() + text;
        }
        AppendCore(text);
    }

    /// <summary>生成折叠结算行（需在 _logLock 内调用）。</summary>
    private string FlushRepeatCountLocked()
    {
        if (_lastAppendRepeat == 0) return "";
        string note = "（上一条内容已连续重复 " + _lastAppendRepeat + " 次，后续相同内容将被折叠）\n";
        _lastAppendRepeat = 0;
        return note;
    }

    private int _pendingFlushDelay;

    private void AppendCore(string text)
    {
        // 日志聚合：生产端只攒缓冲，UI 侧批量 flush。聚合靠 _consoleFlushScheduled 标志去重，
        // 调度一律走 Normal 优先级——Background 优先级在持续动画（状态灯呼吸等）期间会被
        // 长时间压后，表现为"终端不刷新"。此处必须保证控制台一定能及时显示。
        lock (_logLock)
        {
            // 文件缓冲先做：修复 schedule==false 时提前 return 导致写盘丢行的问题
            if (!string.IsNullOrEmpty(_logFile))
                _logBuffer.Append(text);
            _consoleBuffer.Append(text);
            if (_consoleFlushScheduled) return;
            _consoleFlushScheduled = true;
            long elapsed = (long)(DateTime.UtcNow - _lastConsoleFlush).TotalMilliseconds;
            _pendingFlushDelay = elapsed >= 50 ? 0 : (int)(50 - elapsed);
        }
        try
        {
            // 关键：绝不能在这里(后台线程) new DispatcherTimer —— 它会绑到后台线程自己的
            // Dispatcher(没有消息泵, 永不到点), 导致 _consoleFlushScheduled 永久卡住、控制台冻结。
            // 一律回到 UI 线程; 需要凑批时 Task.Delay 后再刷。
            int delay = _pendingFlushDelay;
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (delay > 0) { try { await Task.Delay(delay); } catch { } }
                FlushConsoleBuffer();
            }), DispatcherPriority.Normal);
        }
        catch { _consoleFlushScheduled = false; }
    }

    /// <summary>把聚合缓冲区一次性刷到 ConsoleBox（Background 优先级，~100ms 一批）。</summary>
    private void FlushConsoleBuffer()
    {
        string text;
        lock (_logLock)
        {
            text = _consoleBuffer.ToString();
            _consoleBuffer.Clear();
            _consoleFlushScheduled = false;
            _lastConsoleFlush = DateTime.UtcNow;
        }
        if (text.Length == 0) return;
        ConsoleBox.AppendText(text);
        // P2 控制台上限：防止长跑日志无限膨胀（超出时裁掉最旧一段，对齐到换行）
        const int maxChars = 200_000;
        if (ConsoleBox.Text.Length > maxChars)
        {
            int cut = ConsoleBox.Text.Length - maxChars + 50_000;
            int nl = ConsoleBox.Text.IndexOf('\n', Math.Min(cut, ConsoleBox.Text.Length - 1));
            if (nl > 0) cut = nl + 1;
            ConsoleBox.Text = ConsoleBox.Text[cut..];
        }
        ConsoleBox.ScrollToEnd();
    }


    /// <summary>把日志缓冲区写盘（每秒一次 + 关窗前兜底）；超 5MB 时简易轮转保留末尾一半。</summary>
    private void FlushLogBuffer()
    {
        string pending;
        lock (_logLock)
        {
            if (_logBuffer.Length == 0 || string.IsNullOrEmpty(_logFile)) return;
            pending = _logBuffer.ToString();
            _logBuffer.Clear();
        }
        try
        {
            if (File.Exists(_logFile) && new FileInfo(_logFile).Length > 5 * 1024 * 1024)
            {
                // 轮转用改名+新建（原子），而不是整读 5MB 再截断写回（中途崩溃日志全毁）
                string rotated = _logFile + ".1";
                try { File.Move(_logFile, rotated, true); } catch { }
            }
            File.AppendAllText(_logFile, pending, new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>
    /// ================= 版本搜集 =================
    /// </summary>
    /// <returns></returns>
    private async Task LoadVersionsAsync()
    {
        if (_paths is null) return;
        int gen = _modeGeneration;

        try
        {
            Append("正在收集所有 DSH 版本（含 alpha，按版本从新到旧）...\n");
            ShowSkeleton();

            var versionsTask = RunCaptureAsync(
                _paths.Node,
                "\"" + _paths.NpmCli + "\" view @deepseek-ai/dsh versions --json",
                _paths.Root,
                CancellationToken.None);
            var timeTask = RunCaptureAsync(
                _paths.Node,
                "\"" + _paths.NpmCli + "\" view @deepseek-ai/dsh time --json",
                _paths.Root,
                CancellationToken.None);
            await Task.WhenAll(versionsTask, timeTask).ConfigureAwait(false);
            var r = versionsTask.Result;
            ParseVersionDates(timeTask.Result.Output);   // F1：更新确认框显示目标发布日期

            if (r.Code != 0 || string.IsNullOrWhiteSpace(r.Output))
            {
                Append("!! [错误] 无法获取版本列表（需要联网访问 npm registry）。\n");
                return;
            }

            string[] sorted = SortVersions(r.Output);
            string[] shown = FilterVersions(sorted);
            _versionCache = sorted;
            if (gen != _modeGeneration) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (gen != _modeGeneration) return;
                // 启动竞态修复：版本数据只进缓存，模式已切走时不覆盖当前显示
                if (_currentMode != CurrentModeCollection.DSH版本) return;
                _items.Clear();
                foreach (string v in shown)
                    _items.Add(UiItem.Version(v));
                Append("版本搜集完成，共 " + shown.Length + " 个版本。\n");
                UpdateButtonsForSelection();
                RefreshInstalledVersion();
            }));
        }
        catch (Exception ex)
        {
            Append("!! [错误] 版本搜集失败: " + ex.Message + "\n");
        }
    }

    private string[] SortVersions(string json)
    {
        var list = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string? v = el.GetString();
                if (!string.IsNullOrWhiteSpace(v)) list.Add(v);
            }
        }
        catch
        {
            return Array.Empty<string>();
        }

        // P2-perf：不再 spawn node 跑 semver 脚本（进程冷启动 300-500ms + 临时文件），
        // 直接用 DshPluginService 的 C# 比较器按 semver 降序（由新到旧）。
        list.Sort((a, b) => DshPluginService.CompareSemver(b, a));
        return list.ToArray();
    }

    /// <summary>F1：解析 npm view time --json（版本 -> 发布时间），失败静默忽略。</summary>
    private void ParseVersionDates(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is "created" or "modified") continue;
                string? v = prop.Value.GetString();
                if (v is { Length: >= 10 }) map[prop.Name] = v[..10];
            }
            _versionDates = map;
        }
        catch { }
    }

    /// <summary>
    /// ================= 完整性校验 =================
    /// </summary>
    /// <returns></returns>
    private async Task<List<string>> CheckIntegrityAsync()
    {
        var problems = new List<string>();
        if (_paths is null)
        {
            problems.Add("未找到 DSH 环境");
            return problems;
        }

        string[] eCritical =
        {
            "package.json",
            "package-lock.json",
            "dsh.cmd",
            "update-dsh.cmd",
            "启动DSH-WebUI.bat",
            "启动DSH.bat",
            "update-dsh.ps1",
            "start-dsh-webui.ps1",
            "dsh-compat-patch.mjs",
            "migrate-sessions.mjs",
            "session-states.mjs",
            "DSH-Launcher.exe",
            "DSH-Launcher.dll",
            "DSH-Launcher.runtimeconfig.json",
            "texture\\Background_1.png",
            "contrib\\dsh-settings-scope-shim\\package.json",
            "contrib\\dsh-settings-scope-shim\\client.js",
            "contrib\\dsh-settings-scope-shim\\cordis.patch.yml",
            "node_modules\\.bin\\dsh.cmd",
            "node_modules\\@deepseek-ai\\dsh\\package.json",
            "node_modules\\@deepseek-ai\\dsh\\lib\\bin.js"
        };
        foreach (string rel in eCritical)
        {
            if (!File.Exists(Path.Combine(_paths.Root, rel)))
                problems.Add("[E] 缺失: " + rel);
        }

        string[] cCritical =
        {
            "profiles\\web\\package.json",
            "profiles\\web\\cordis.yml",
            "profiles\\web\\pnpm-workspace.yaml",
            "profiles\\web\\pnpm-lock.yaml",
            "profiles\\node_modules\\@deepseek-ai\\dsh\\package.json",
            "profiles\\node_modules\\@deepseek-ai\\dsh\\lib\\bin.js"
        };
        foreach (string rel in cCritical)
        {
            if (!File.Exists(Path.Combine(_paths.Home, rel)))
                problems.Add("[C] 缺失: " + rel);
        }

        if (File.Exists(_paths.DshBin))
        {
            // P2 修复：不再 UI 线程同步等待（原 Task.Run().GetAwaiter().GetResult() 会卡界面数秒）
            var chk = await RunCaptureAsync(_paths.Node, "--check \"" + _paths.DshBin + "\"", _paths.Root, CancellationToken.None).ConfigureAwait(false);
            if (chk.Code != 0)
                problems.Add("[E] 损坏(JS语法错误): node_modules\\@deepseek-ai\\dsh\\lib\\bin.js");
        }

        string? ev = _paths.GetInstalledVersion();
        string cp = Path.Combine(_paths.ProfileAi, "dsh", "package.json");
        string? cv = DshPaths.ReadVersion(cp);
        if (ev is not null && cv is not null && ev != cv)
            problems.Add("[版本不一致] E盘=" + ev + " / profile=" + cv);

        // ---- 内嵌插件（@k-launcher/*）：安装器可用 options.installPlugins=false 明确退出自动修复 ----
        // 策略缺失、非布尔或 manifest 不可读均保持旧行为；用户主动推荐安装不走此门禁。
        bool autoInstallEmbedded = true;
        try
        {
            string manifestPath = Path.Combine(_paths.Root, "dsh-install-manifest.json");
            if (File.Exists(manifestPath))
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
                bool? installPlugins = null;
                if (manifest.RootElement.TryGetProperty("options", out var options) &&
                    options.ValueKind == JsonValueKind.Object &&
                    options.TryGetProperty("installPlugins", out var setting) &&
                    (setting.ValueKind == JsonValueKind.True || setting.ValueKind == JsonValueKind.False))
                    installPlugins = setting.GetBoolean();
                autoInstallEmbedded = BatchOperationPlanner.ShouldAutoInstallEmbeddedPlugins(installPlugins);
            }
        }
        catch (Exception ex)
        {
            problems.Add("[安装策略] dsh-install-manifest.json 读取失败，按旧行为检查内嵌插件: " + ex.Message);
        }

        if (autoInstallEmbedded)
        {
            var disabledIds = DshPluginService.ReadDisabledIds(_paths);
            foreach (var name in EmbeddedPlugins)
            {
                string rel = name.Replace('/', '\\');
                string dstDir = Path.Combine(_paths.ProfileWeb, "node_modules", rel);
                string srcDir = Path.Combine(_paths.Root, "bundled", "plugins", "node_modules", rel);

                bool notInstalled = !File.Exists(Path.Combine(dstDir, "package.json"));
                bool notRegistered = !ProfileHasBundle(name);
                var entryIds = DshPluginService.GetPluginEntryIds(_paths, name);
                bool allDisabled = entryIds.Count > 0 && entryIds.All(id => disabledIds.Contains(id));
                if (!notInstalled && !notRegistered && !allDisabled) continue;

                var why = new List<string>();
                if (notInstalled) why.Add("缺失");
                if (notRegistered) why.Add("未登记");
                if (allDisabled) why.Add("被禁用");
                try
                {
                    if (notInstalled)
                    {
                        if (!Directory.Exists(srcDir))
                        {
                            problems.Add("[内嵌插件] " + name + " 缺失且随包副本不存在，无法补回（请重新运行最新安装包）");
                            continue;
                        }
                        CopyDirectoryFresh(srcDir, dstDir);
                    }
                    if (notRegistered)
                    {
                        // 登记为 link: 指向随包副本——裸版本号会让 pnpm 全树解析 404（本地包不在 registry）
                        EnsureDependencyRegistered(name, "link:" + Path.GetFullPath(srcDir).Replace('\\', '/'));
                        EnsureBundleRegistered(name);
                    }
                    var idsNow = DshPluginService.GetPluginEntryIds(_paths, name);
                    if (idsNow.Count > 0)
                        DshPluginService.SetPluginEnabled(_paths, new PluginInfo { Name = name, EntryIds = idsNow }, true);
                    problems.Add("[内嵌插件] " + name + "（" + string.Join("；", why) + "）已自动装回/纠正");
                }
                catch (Exception ex)
                {
                    problems.Add("[内嵌插件] " + name + " 自动补回失败（" + string.Join("；", why) + "）: " + ex.Message);
                }
            }
        }

        // ---- @k-launcher/* 裸版本号排毒（存量安装自救）----
        string? detoxNote = DetoxKLauncherSpecs();
        if (detoxNote is not null) problems.Add(detoxNote);

        return problems;
    }

    /// <summary>
    /// 旧版安装器曾把 @k-launcher/* 本地插件以裸版本号写进 profile dependencies；之后任何 pnpm add
    /// 都会全树解析、去 registry 找这些不存在的包 → ERR_PNPM_FETCH_404 拖死一切联网安装。
    /// 本方法把这类条目改写为 link: 绝对路径（指向安装目录的 bundled 副本）并返回说明；
    /// 这是登记元数据修正，不是插件内容补装。启动完整性检测与推荐安装窗的联网安装前都会调用。
    /// </summary>
    internal string? DetoxKLauncherSpecs()
    {
        s_profileIo.Wait();
        try
        {
            if (_paths is null) return null;
            string pkgFile = Path.Combine(_paths.ProfileWeb, "package.json");
            if (!File.Exists(pkgFile)) return null;
            var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pkgFile))!;
            if (doc["dependencies"] is not System.Text.Json.Nodes.JsonObject deps) return null;
            var poisoned = new List<string>();
            foreach (var kv in deps.ToList())
            {
                if (!kv.Key.StartsWith("@k-launcher/", StringComparison.OrdinalIgnoreCase)) continue;
                string spec = kv.Value?.GetValue<string>() ?? "";
                if (spec.StartsWith("link:", StringComparison.OrdinalIgnoreCase) ||
                    spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                string bundledCopy = Path.Combine(_paths.Root, "bundled", "plugins", "node_modules", kv.Key.Replace('/', '\\'));
                if (!Directory.Exists(bundledCopy)) continue;   // 没本地副本可指，留给用户自行处理
                deps[kv.Key] = "link:" + Path.GetFullPath(bundledCopy).Replace('\\', '/');
                poisoned.Add(kv.Key);
            }
            if (poisoned.Count == 0) return null;
            File.WriteAllText(pkgFile, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
            return "[插件登记修正] " + string.Join("、", poisoned) + " 的依赖规格已从裸版本号改为 link: 本地路径（裸版本号会让 pnpm 全树解析 404，拖死联网安装）";
        }
        catch (Exception ex)
        {
            return "[插件登记修正] 执行失败: " + ex.Message;
        }
        finally { s_profileIo.Release(); }
    }

    /// <summary>内嵌进启动器的插件（直接装、不询问、缺失补回、不比版本）。</summary>
    private static readonly string[] EmbeddedPlugins =
    {
        "@k-launcher/dsh-launcher-adapter",
        "@k-launcher/dsh-auto-continue",
        "@k-launcher/dsh-subagent-model-switcher",
    };

    /// <summary>profile package.json 的 dsh.profile.bundles 是否已登记该插件。</summary>
    private bool ProfileHasBundle(string name)
    {
        try
        {
            string file = Path.Combine(_paths!.ProfileWeb, "package.json");
            if (!File.Exists(file)) return false;
            var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            var bundles = doc["dsh"]?["profile"]?["bundles"] as System.Text.Json.Nodes.JsonArray;
            if (bundles is null) return false;
            foreach (var b in bundles)
                if (b?.GetValue<string>() == name) return true;
        }
        catch { }
        return false;
    }

    /// <summary>把插件名+依赖规格补进 profile package.json 的 dependencies（若缺席），与 install-extras.ps1 的登记语义一致。推荐插件安装窗也会调用。copy 类插件必须传 link: 绝对路径（禁止裸版本号，否则 pnpm 全树解析 404）；registry 插件传版本号即可。</summary>
    internal void EnsureDependencyRegistered(string name, string version)
    {
        s_profileIo.Wait();
        try
        {
            string file = Path.Combine(_paths!.ProfileWeb, "package.json");
            if (!File.Exists(file)) return;
            var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            var deps = doc["dependencies"] as System.Text.Json.Nodes.JsonObject;
            if (deps is null)
            {
                deps = new System.Text.Json.Nodes.JsonObject();
                doc["dependencies"] = deps;
            }
            if (deps[name] is not null) return;   // 已有登记（哪怕是 link: 开发链）不动
            deps[name] = version;
            File.WriteAllText(file, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        }
        catch { }
        finally { s_profileIo.Release(); }
    }

    /// <summary>覆盖式目录拷贝：目标是符号链接时只摘除链接（绝不误删链接指向的源目录），真实目录则先清空再拷入；目标是普通文件（损坏安装的残留）时先删文件。</summary>
    private static void CopyDirectoryFresh(string src, string dst)
    {
        if (File.Exists(dst))
        {
            File.Delete(dst);                     // 损坏安装可能留下同名文件，Directory.Delete 会抛 IOException
        }
        else if (Directory.Exists(dst))
        {
            var di = new DirectoryInfo(dst);
            if (di.LinkTarget is not null || di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(dst);            // 只删链接本身
            else
                Directory.Delete(dst, true);
        }
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.GetDirectories(src))
            CopyDirectoryFresh(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    /// <summary>
    /// ================= 启动 / 重启 =================
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        _bootRepairTries = 0;
        if (_webRunning)
            await RestartWebAsync();
        else
            await StartWebAsync();
    }

    private async void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        await StopWebProcessAsync();
    }

    internal async Task StopWebProcessAsync()
    {
        if (_webProcess is { } p && !p.HasExited)
        {
            Append("正在停止当前 dsh web 进程 (PID " + p.Id + ") ...\n");
            // 先摘除登记再杀（P1 竞态修复）：退出事件不再误判为「插件崩溃」而触发自动禁用+重启
            _webProcess = null;
            _webRunning = false;
            _lastKilledWebPid = p.Id;
            try { p.Kill(entireProcessTree: true); } catch { }
            try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }   // P2：不再同步 WaitForExit 冻结 UI
        }
        else
        {
            Append("当前没有正在运行的 dsh web 进程。\n");
        }
        _webRunning = false;
        _webProcess = null;
        SetWebStatus(WebStatus.Stopped);
        StartButton.Content = "启动";
        SetBusy(false);
        Append("[dsh web 已停止]\n");
    }

    /// <summary>F16：更新 web 三态呼吸灯（绿呼吸=运行中 / 琥珀快闪=启动中 / 灰=已停止）+ 托盘提示同步。</summary>
    private void SetWebStatus(WebStatus s)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => SetWebStatus(s)); return; }
        _webStatus = s;
        WebStatusDot.BeginAnimation(OpacityProperty, null);
        switch (s)
        {
            case WebStatus.Running:
                WebStatusDot.Fill = BrushOf("#4ADE80");
                WebStatusText.Text = "运行中";
                AnimateStatusGlow("#4ADE80");
                TrayBalloon("DSH Web 已就绪", "DeepSeek Harness Web UI 正在运行。", Forms.ToolTipIcon.Info);
                TryAutoOpenBrowser();
                _ = ProcessGateSkipsAsync();   // 版本门禁：被跳过的插件统一豁免+重启一次
                WebStatusDot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.35, Motion.Breath)
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Motion.Fluent });
                break;
            case WebStatus.Starting:
                WebStatusDot.Fill = BrushOf("#FFD08A");
                WebStatusText.Text = "启动中";
                AnimateStatusGlow("#FBBF24");
                WebStatusDot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.25, Motion.Slow)
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Motion.Fluent });
                break;
            default:
                WebStatusDot.Fill = BrushOf("#888888");
                WebStatusText.Text = "已停止";
                AnimateStatusGlow("#888888");
                WebStatusDot.Opacity = 1;
                break;
        }
        try { if (_trayIcon != null) _trayIcon.Text = "KZ的DSH Launcher - " + WebStatusText.Text; } catch { }
    }

    /// <summary>美化 8：入场级联——主面板按 0/80/160ms 错峰淡入上浮，营造"涟漪排开"的开场。</summary>
    private void EntranceCascade(object? sender, RoutedEventArgs e)
    {
        Loaded -= EntranceCascade;
        (FrameworkElement el, double delayMs)[] seq = { (TerminalBorder, 0), (DisplayBorder, 80), (SideBar, 160) };
        foreach (var (el, delayMs) in seq)
        {
            var tt = new TranslateTransform(0, 18);
            el.RenderTransform = tt;
            el.Opacity = 0;
            el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Slow) { BeginTime = TimeSpan.FromMilliseconds(delayMs), EasingFunction = Motion.Entrance });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, Motion.Slow) { BeginTime = TimeSpan.FromMilliseconds(delayMs), EasingFunction = Motion.Entrance });
        }
    }

    /// <summary>美化 11：状态灯静态光晕的颜色随状态 250ms 平滑过渡（不重建实例）。</summary>
    private void AnimateStatusGlow(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex)!;
            var dur = new Duration(TimeSpan.FromMilliseconds(250));
            if (WebStatusGlow.Fill is SolidColorBrush b)
                b.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(b.Color, c, dur));
            if (WebStatusGlow.Effect is System.Windows.Media.Effects.DropShadowEffect fx)
                fx.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.ColorProperty, new ColorAnimation(fx.Color, c, dur));
        }
        catch { }
    }

    // ================= 插件激活失败检测与自愈（修复"装完插件报 waiting for service"） =================
    private readonly HashSet<string> _bootPendingPlugins = new(StringComparer.OrdinalIgnoreCase);
    private bool _shimAutoTried;
    // P2-1 线程安全：InspectBootLine 被 stdout/stderr 两线程池回调并发调用，集合与标志统一走这把锁
    private readonly object _bootLock = new();

    /// <summary>解析 web 启动日志里的 "插件名: pending (waiting for service: xxx)"，给出中文诊断并自动装兼容层。</summary>
    // ---- 版本门禁自动豁免（DSH 每升一级旧豁免即失效，需对新宿主重授） ----
    private readonly List<(string PkgVer, string Rt)> _gateSkips = new();
    private readonly HashSet<string> _gateSeen = new(StringComparer.Ordinal);        // 本轮启动已播报的
    private readonly HashSet<string> _gateAttempted = new(StringComparer.Ordinal);   // 本会话已尝试豁免的（防重启循环）
    private readonly HashSet<string> _gateBroken = new(StringComparer.Ordinal);      // 豁免后仍被跳过的（真不兼容）

    private void NoteGateSkip(string pkgVer, string rt)
    {
        pkgVer = pkgVer.TrimEnd('.', ',');
        rt = rt.TrimEnd('.', ',', ':');
        if (!DshPluginService.IsSafeToken(pkgVer) || !DshPluginService.IsSafeToken(rt)) return;
        string key = pkgVer + "|" + rt;
        lock (_bootLock)
        {
            if (_gateAttempted.Contains(key))
            {
                if (_gateBroken.Add(key))
                    Append("!! [版本门禁] " + pkgVer + " 豁免后仍被跳过——其代码确实不兼容新宿主，建议在插件列表禁用它。\n");
                return;
            }
            if (!_gateSeen.Add(key)) return;
            _gateSkips.Add((pkgVer, rt));
        }
        Append("!! [版本门禁] 插件 " + pkgVer + " 未适配 dsh " + rt + "，本次启动被跳过（未卸载）。web 就绪后将自动授予版本豁免并重启生效。\n");
    }

    /// <summary>web 就绪后（或门禁拦死启动时）统一处理被门禁跳过的插件：逐个授予精确版本豁免，全部授完后重启一次使其加载。
    /// restartIfStopped=false（就绪路径）：用户在豁免期间手动停了 web 则不拉起，豁免下次启动生效；
    /// restartIfStopped=true（拦死兜底路径）：web 本来就没能起来，授完豁免必须重启。</summary>
    private async Task ProcessGateSkipsAsync(bool restartIfStopped = false)
    {
        if (_paths is null) return;
        List<(string PkgVer, string Rt)> skips;
        lock (_bootLock)
        {
            if (_gateSkips.Count == 0) return;
            skips = new List<(string PkgVer, string Rt)>(_gateSkips);
            _gateSkips.Clear();
        }

        Append("==== 版本门禁自动处理：" + skips.Count + " 个插件被启动门禁跳过，开始逐个授予豁免 ====\n");
        int granted = 0;
        foreach (var (pkgVer, rt) in skips)
        {
            string key = pkgVer + "|" + rt;
            lock (_bootLock) { if (!_gateAttempted.Add(key)) continue; }
            try
            {
                string args = "\"" + _paths.DshBin + "\" plugin --profile web allow-version \"" + pkgVer
                            + "\" --dsh-version \"" + rt + "\" --accept-risk";
                var r = await RunCaptureAsync(_paths.Node, args, _paths.ProfileWeb, CancellationToken.None);
                if (r.Code == 0) { granted++; Append("[版本门禁] 已豁免 " + pkgVer + "（dsh " + rt + "）。\n"); }
                else Append("!! [版本门禁] 豁免失败 " + pkgVer + "（exit " + r.Code + "）。\n");
            }
            catch (Exception ex) { Append("!! [版本门禁] 豁免异常 " + pkgVer + ": " + ex.Message + "\n"); }
        }
        if (granted == 0) return;

        // 就绪路径：用户在豁免期间手动停了 web → 不自动拉起，豁免下次启动生效。
        // （拦死兜底路径 restartIfStopped=true 不受此限：web 本来就没能起来，授完豁免必须重启。）
        if (!restartIfStopped && !_webRunning)
        {
            Append("[版本门禁] web 已被停止，已授出的豁免将在下次启动时生效（不再自动拉起）。\n");
            return;
        }
        Append("已授予 " + granted + " 个插件的版本豁免，正在重启 web 使其加载...\n");
        Append("   （豁免只绕过版本门禁；若插件代码真不兼容新宿主，启动失败自动禁用机制会兜底。）\n");
        TrayBalloon("版本门禁已自动处理", granted + " 个被跳过的插件已授予豁免，web 正在重启加载它们。", Forms.ToolTipIcon.Info);
        await RestartWebAsync();
    }

    private void InspectBootLine(string line)
    {
        // P2-1 修复：去掉行首锚定 ^——dsh 日志可能带时间戳/ANSI 颜色前缀，行首锚定会永不匹配

        // 版本门禁：dsh 升级后 peerDependencies 不匹配的插件在 profile 启动时被跳过
        // （"skipping profile bundle"；插件没卸载，只是被拦）。豁免按"插件版本×dsh版本"精确绑定，
        // 先收集，web 就绪后统一授予豁免并重启一次生效（见 ProcessGateSkipsAsync）。
        if (line.Contains("skipping profile bundle", StringComparison.Ordinal))
        {
            // rt 必须限定版本字符集：dsh 原话是 "...incompatible with dsh 0.2.1-rc.4: requirements {...}"，
            // \S+ 会把行内冒号一起吞进来（"0.2.1-rc.4:"），按它授出的豁免永远不等于真实运行时版本，
            // 自动豁免会变成"每次启动都白忙一场"——这是门禁自愈完全失效的根因之一。
            var gm = System.Text.RegularExpressions.Regex.Match(line, @"Plugin\s+(?<pkgver>\S+?)\s+is incompatible with dsh\s+(?<rt>[0-9A-Za-z.+-]+)");
            if (gm.Success) NoteGateSkip(gm.Groups["pkgver"].Value, gm.Groups["rt"].Value);
        }

        var m = System.Text.RegularExpressions.Regex.Match(line, @"([\w@./-]+): pending \(waiting for service: ([\w-]+)\)");
        if (!m.Success) return;
        string plugin = m.Groups[1].Value, service = m.Groups[2].Value;
        lock (_bootLock)
        {
            if (!_bootPendingPlugins.Add(plugin)) return;   // 同一插件每次启动只诊断一次
        }

        if (service == "settingsScope")
        {
            Append("!! [插件兼容] 插件 " + plugin + " 需要旧版设置服务 settingsScope（DSH 0.1.7 已重构移除），正在自动安装兼容层...\n");
            TrayBalloon("插件兼容层", "正在为 " + plugin + " 自动安装 settingsScope 兼容层", Forms.ToolTipIcon.Info);
            TryAutoInstallSettingsScopeShim(plugin);
        }
        else
        {
            Append("!! [插件兼容] 插件 " + plugin + " 需要服务 " + service + "，当前 DSH 版本未提供，该插件未能激活。\n");
            Append("   建议：在插件列表里禁用/删除它，或等插件作者适配新版 DSH 后再更新。\n");
            TrayBalloon("插件未激活", plugin + " 缺少服务 " + service + "，与当前 DSH 不兼容", Forms.ToolTipIcon.Warning);
        }
    }

    /// <summary>
    /// profile 文件（package.json / cordis.patch.yml / pnpm-workspace.yaml）变更的进程内互斥：
    /// 兼容层后台安装（pnpm 会重写 package.json）与 UI 线程的 Ensure*/Detox 读-改-写无互斥会互相冲掉。
    /// </summary>
    private static readonly SemaphoreSlim s_profileIo = new(1, 1);

    /// <summary>自动安装随附的 settingsScope 兼容层（幂等，每次启动器会话最多尝试一次）。</summary>
    private void TryAutoInstallSettingsScopeShim(string pluginName)
    {
        lock (_bootLock)
        {
            if (_shimAutoTried || _paths is null) return;
            _shimAutoTried = true;
        }
        string shimDir = Path.Combine(AppContext.BaseDirectory, "contrib", "dsh-settings-scope-shim");
        if (!File.Exists(Path.Combine(shimDir, "package.json")))
        {
            Append("!! [插件兼容] 未找到随附兼容层目录: " + shimDir + "\n");
            return;
        }
        string profilePkg = Path.Combine(_paths.ProfileWeb, "package.json");
        try
        {
            if (File.Exists(profilePkg) && File.ReadAllText(profilePkg).Contains("dsh-settings-scope-shim"))
            {
                EnsureBundleRegistered("dsh-settings-scope-shim");
                Append("[插件兼容] 兼容层已在安装记录中，重启 web 后 " + pluginName + " 应可激活。\n");
                return;
            }
        }
        catch { }
        _ = Task.Run(async () =>
        {
            // pnpm add 会重写 profile 的 package.json/node_modules——与 UI 线程的 Ensure* 写互斥。
            // 注意：EnsureBundleRegistered 自身也取同一信号量（不可重入），必须在释放后调用。
            int code;
            await s_profileIo.WaitAsync().ConfigureAwait(false);
            try
            {
                Append("==== 安装 settingsScope 兼容层（dsh-settings-scope-shim） ====\n");
                string args = "\"" + _paths.DshBin + "\" plugin --profile web add \"" + shimDir + "\"";
                code = await RunStreamingAsync(_paths.Node, args, _paths.ProfileWeb, CancellationToken.None);
            }
            catch (Exception ex) { Append("!! [插件兼容] 兼容层安装异常: " + ex.Message + "\n"); return; }
            finally { s_profileIo.Release(); }
            try
            {
                if (code == 0)
                {
                    // reconcile 只对"新装"依赖补登 bundles，link 重装不进 —— 手动补登记
                    EnsureBundleRegistered("dsh-settings-scope-shim");
                    Append("[插件兼容] 兼容层安装完成。重启 web 后 " + pluginName + " 即可正常加载。\n");
                    TrayBalloon("插件兼容层已安装", "重启 web 后 " + pluginName + " 可正常加载", Forms.ToolTipIcon.Info);
                }
                else Append("!! [插件兼容] 兼容层安装失败（exit " + code + "）。可禁用 " + pluginName + " 或等其作者适配。\n");
            }
            catch (Exception ex) { Append("!! [插件兼容] 兼容层安装异常: " + ex.Message + "\n"); }
        });
    }

    /// <summary>把插件名补进 profile package.json 的 dsh.profile.bundles 加载列表（若缺席）。</summary>
    internal void EnsureBundleRegistered(string name)
    {
        s_profileIo.Wait();
        try
        {
            string file = Path.Combine(_paths!.ProfileWeb, "package.json");
            var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            var bundles = doc["dsh"]?["profile"]?["bundles"] as System.Text.Json.Nodes.JsonArray;
            if (bundles is null) return;
            foreach (var b in bundles)
                if (b?.GetValue<string>() == name) return;
            bundles.Add(name);
            File.WriteAllText(file, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
            Append("[插件兼容] 已把 " + name + " 登记进 profile bundles。\n");
        }
        catch (Exception ex) { Append("!! [插件兼容] bundles 登记失败: " + ex.Message + "\n"); }
        finally { s_profileIo.Release(); }
    }

    /// <summary>F16：就绪只认 dsh web 自己的播报行（形如 "dsh web: http://127.0.0.1:3080/?token=..."，历史日志实证），置 Running 并解析完整 URL（含 token）。</summary>
    private void MarkWebReady(string line)
    {
        // 收窄就绪特征：插件日志里任何含 "http"/"ready" 的行（如下载失败警告）都不该触发 Running——
        // 否则浏览器会打在尚未监听的 3080 上、门禁豁免重启链抢跑。dsh web 播报行的 "dsh web:" 前缀
        // 是服务开始监听后的判别签名。
        if (!line.Contains("dsh web:", StringComparison.OrdinalIgnoreCase)) return;
        var um = System.Text.RegularExpressions.Regex.Match(line, @"https?://(?:127\.0\.0\.1|localhost):\d+[^\s""'<>\]]*");
        if (!um.Success) return;
        _webUrl = um.Value.TrimEnd('.', ',', ';', ':', ')', '。');
        if (_webStatus == WebStatus.Starting) SetWebStatus(WebStatus.Running);
    }

    /// <summary>在默认浏览器打开 Web UI（用解析出的完整 URL，兜底 127.0.0.1:3080）。</summary>
    private void OpenWebUi()
    {
        string url = _webUrl ?? "http://127.0.0.1:3080";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Append("[已打开浏览器] " + url + "\n");
            // 「从启动器/悬浮球打开 web」→ 悬浮球进入「准备好」
            try { _monitor?.NoteWebOpened(); } catch { }
        }
        catch (Exception ex) { Append("!! [错误] 打开浏览器失败: " + ex.Message + "\n"); }
    }

    /// <summary>自动打开浏览器：每次启动进程只触发一次（_webAutoOpened 在 StartWebAsync 复位）。</summary>
    private void TryAutoOpenBrowser()
    {
        if (_webAutoOpened || !_settings.AutoOpenBrowser) return;
        _webAutoOpened = true;
        OpenWebUi();
    }

    /// <summary>
    /// 双击悬浮球：DSH 已在运行 → 直接打开 web 端；
    /// 未启动 → 走「启动」按钮同款流程（完整性校验+绑定插件修复+兼容补丁+拉起 web，就绪后按设置自动开浏览器）。
    /// 启动途中重复双击直接忽略（_busy/Starting 守卫）。
    /// </summary>
    private async void OrbDoubleClick()
    {
        if (_webRunning || _webStatus == WebStatus.Running)
        {
            OpenWebUi();
            return;
        }
        if (_busy || _webStatus == WebStatus.Starting) return;
        Append("[悬浮球] 双击启动 DSH ...\n");
        _bootRepairTries = 0;   // 与 StartButton_Click 一致：每轮主动启动重置修复计数
        try { await StartWebAsync(); }
        catch (Exception ex) { Append("!! [错误] 悬浮球启动失败: " + ex.Message + "\n"); }
    }

    /// <summary>托盘菜单「打开 WebUI」入口：与双击悬浮球同一逻辑（未启动走启动流程，已启动开页面）。</summary>
    internal void OpenWebOrStart() => OrbDoubleClick();

    /// <summary>推荐安装窗用：当前 DSH 路径集合与联网安装入口（安装前先做 @k-launcher 登记排毒）。</summary>
    internal DshPaths? Paths => _paths;
    internal Task<int> InstallPluginFromPickerAsync(string spec)
    {
        string? detox = DetoxKLauncherSpecs();
        if (detox is not null) Append(detox + "\n");
        return InstallPluginAsync(spec);
    }

    // ================= F15 托盘气泡 / F11 进度+取消 / F10 删除撤销 =================
    /// <summary>F15：托盘气泡通知——窗口隐藏在托盘时，把关键事件以气泡推给用户。</summary>
    private void TrayBalloon(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info)
    {
        if (IsVisible) return;   // 窗口正开着就不必打扰
        try { _trayIcon?.ShowBalloonTip(3500, title, message, icon); } catch { }
    }

    // ---- F11 进度条+取消（程序化创建，挂在终端标题行状态灯左边） ----
    private CancellationTokenSource? _opCts;

    // ---- 悬浮球（主窗隐藏到托盘时显示；监控会话状态） ----
    private OrbWindow? _orb;
    private SessionMonitorService? _monitor;
    private string _opName = "";
    private System.Windows.Controls.ProgressBar? _opProgress;
    private System.Windows.Controls.Button? _opCancelBtn;

    private void EnsureOpUi()
    {
        if (_opProgress is not null) return;
        System.Windows.Controls.Panel host = StatusActionPanel;
        _opProgress = new System.Windows.Controls.ProgressBar
        {
            Width = 110, Height = 10, IsIndeterminate = true,
            Margin = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Foreground = TryFindResource("AccentBrush") as Brush ?? Brushes.MediumPurple,
            Background = Brushes.Transparent
        };
        _opCancelBtn = new System.Windows.Controls.Button
        {
            Content = "取消", FontSize = 10, Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(2, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ToolTip = "中止当前任务"
        };
        if (TryFindResource("PrimaryButton") is Style cancelStyle) _opCancelBtn.Style = cancelStyle;
        _opCancelBtn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "AccentSubtleBrush");
        _opCancelBtn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TitleFgBrush");
        _opCancelBtn.BorderThickness = new Thickness(0);
        _opCancelBtn.Click += (_, _) => { try { _opCts?.Cancel(); } catch { } Append("[已请求取消 " + _opName + "]\n"); };
        WireButtonPress(_opCancelBtn);
        WireButtonHover(_opCancelBtn);
        host.Children.Insert(0, _opCancelBtn);
        host.Children.Insert(0, _opProgress);
    }

    /// <summary>F11：开始一个可取消的长任务——显示进度条+取消按钮，返回取消令牌。</summary>
    private CancellationToken BeginOp(string name)
    {
        EnsureOpUi();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        _opName = name;
        if (_opProgress is not null) _opProgress.Visibility = Visibility.Visible;
        if (_opCancelBtn is not null) _opCancelBtn.Visibility = Visibility.Visible;
        Append("⟳ " + _opName + "（可点上方「取消」中止）\n");
        return _opCts.Token;
    }

    /// <summary>F11：结束长任务——隐藏进度条；cancelled=true 时输出取消提示。</summary>
    private void EndOp(bool cancelled)
    {
        if (_opProgress is not null) _opProgress.Visibility = Visibility.Collapsed;
        if (_opCancelBtn is not null) _opCancelBtn.Visibility = Visibility.Collapsed;
        if (cancelled) Append("[已取消] " + _opName + "\n");
        _opCts?.Dispose();
        _opCts = null;
    }

    /// <summary>推荐安装窗用的 Op 入口：与主窗口下载同一套（进度条 + 取消按钮 + 禁用其他按钮）。
    /// 主窗口在途操作时返回 null——不能开第二个共享任务（两个 pnpm 并发改 profile 会双败）。</summary>
    internal CancellationToken? BeginSharedOp(string name)
    {
        if (_busy) return null;
        SetBusy(true);
        return BeginOp(name);
    }
    internal void EndSharedOp(bool cancelled)
    {
        EndOp(cancelled);
        SetBusy(false);
    }

    // ---- F4 插件体检入口（程序化按钮，挂底部按钮栏，仅插件模式显示） ----
    private System.Windows.Controls.Button? _healthBtn;

    private void EnsureHealthButton()
    {
        if (_healthBtn is not null) return;
        if (StartButton.Parent is not System.Windows.Controls.Panel host) return;
        _healthBtn = new System.Windows.Controls.Button
        {
            Content = "体检", Width = 70, Height = 36, FontSize = 14,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = System.Windows.Media.Brushes.White,
            Background = BrushOf("#4ADE80"),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        if (TryFindResource("PrimaryButton") is Style st) _healthBtn.Style = st;
        WireButtonPress(_healthBtn);
        WireButtonHover(_healthBtn);
        _healthBtn.Click += (_, _) =>
        {
            if (_paths is null) return;
            try
            {
                // P2-6 单实例：已打开则激活到前台，不再 new
                if (_healthWindow is not null && _healthWindow.IsLoaded)
                {
                    if (_healthWindow.WindowState == WindowState.Minimized)
                        _healthWindow.WindowState = WindowState.Normal;
                    _healthWindow.Activate();
                    return;
                }
                _healthWindow = new PluginHealthWindow(_paths);
                _healthWindow.ApplyTheme(_timeMode == TimeMode.Night);
                _healthWindow.Show();
            }
            catch (Exception ex) { Append("!! [错误] 打开插件体检失败: " + ex.Message + "\n"); }
        };
        host.Children.Add(_healthBtn);
    }

    // ---- F10 删除撤销（一批共用一个 chip，60 秒内逐项串行恢复） ----
    private Border? _undoChip;
    private DispatcherTimer? _undoTimer;
    private List<BatchUndoEntry> _undoEntries = new();

    private void ShowUndoChip(IEnumerable<BatchUndoEntry> entries)
    {
        var batch = entries.Where(entry => !string.IsNullOrEmpty(entry.Spec)).ToList();
        if (batch.Count == 0) return;
        System.Windows.Controls.Panel host = StatusActionPanel;
        _undoEntries = batch;
        if (_undoChip is null)
        {
            var label = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(8, 0, 4, 0),
                Foreground = TryFindResource("ListFgBrush") as Brush ?? Brushes.White
            };
            var undoBtn = new System.Windows.Controls.Button { Content = "撤销", FontSize = 10, Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "串行重新安装本批中规格已验证、可安全恢复的插件" };
            if (TryFindResource("PrimaryButton") is Style undoStyle) undoBtn.Style = undoStyle;
            undoBtn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "AccentBrush");
            undoBtn.Foreground = Brushes.White;
            undoBtn.BorderThickness = new Thickness(0);
            WireButtonPress(undoBtn);
            WireButtonHover(undoBtn);
            undoBtn.Click += async (_, _) => await UndoDeleteAsync();
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(label);
            panel.Children.Add(undoBtn);
            _undoChip = new Border
            {
                Child = panel, CornerRadius = new CornerRadius(12),
                Background = TryFindResource("CardBgBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderBrush = TryFindResource("PanelStrokeBrush") as Brush,
                BorderThickness = new Thickness(1), Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Tag = label
            };
            host.Children.Add(_undoChip);
        }
        if (_undoChip.Tag is TextBlock t)
            t.Text = batch.Count == 1 ? "可撤销 " + batch[0].Name : "可撤销 " + batch.Count + " 个插件";
        _undoChip.Visibility = Visibility.Visible;
        _undoTimer?.Stop();
        _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _undoTimer.Tick += (_, _) => HideUndoChip();
        _undoTimer.Start();
    }

    private void HideUndoChip()
    {
        _undoTimer?.Stop();
        if (_undoChip is not null) _undoChip.Visibility = Visibility.Collapsed;
        _undoEntries.Clear();
    }

    private async Task<int> InstallUndoEntryAsync(BatchUndoEntry entry)
    {
        if (entry.Kind == BatchUndoKind.Local && !BatchOperationPlanner.IsSafeLocalSpec(entry.Spec))
        {
            Append("!! [错误] 本地恢复规格未通过独立校验，已阻止: " + entry.Name + "\n");
            return -1;
        }
        return await InstallPluginAsync(
            entry.Spec,
            preserveGithubSpec: entry.Kind == BatchUndoKind.GitHub,
            allowVerifiedLocalSpec: entry.Kind == BatchUndoKind.Local);
    }

    /// <summary>按删除时记录的精确规格串行恢复整批；单项失败不妨碍后续项。</summary>
    private async Task UndoDeleteAsync()
    {
        if (_paths is null || _busy) return;
        var entries = _undoEntries.ToList();
        if (entries.Count == 0) return;
        HideUndoChip();
        SetBusy(true);
        var ct = BeginOp("撤销删除 " + entries.Count + " 个插件");
        try
        {
            Append("==== 撤销删除：串行恢复 " + entries.Count + " 个插件 ====\n");
            var results = await BatchOperationPlanner.RunSerialAsync(entries, async (entry, token) =>
            {
                Append("恢复 " + entry.Name + " （" + entry.Spec + "） ...\n");
                int code = await InstallUndoEntryAsync(entry);
                if (code != 0)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("exit code: " + code);
                }
                Append("已恢复 " + entry.Name + "。\n");
            }, ct);
            int failed = results.Count(result => result.Error is not null);
            foreach (var result in results.Where(result => result.Error is not null))
                Append("!! [错误] 恢复 " + result.Item.Name + " 失败: " + result.Item.Spec + "，" + result.Error!.Message + "\n");
            int restored = results.Count - failed;
            Append("撤销删除结束：恢复 " + restored + "，失败 " + failed + (ct.IsCancellationRequested ? "，已取消剩余项" : "") + "。\n");
            TrayBalloon("撤销删除", "恢复 " + restored + " 个，失败 " + failed + " 个",
                failed == 0 && !ct.IsCancellationRequested ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
        }
        catch (Exception ex) { Append("!! [错误] 撤销删除失败: " + ex.Message + "\n"); }
        finally
        {
            try { await LoadPluginsAsync(); }
            catch (Exception ex) { Append("!! [错误] 撤销后的插件刷新失败: " + ex.Message + "\n"); }
            EndOp(ct.IsCancellationRequested);
            SetBusy(false);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_reallyExit) { FlushLogBuffer(); return; }
        e.Cancel = true;
        FlushLogBuffer();
        int orbMode = _settings.EffectiveOrbMode;
        if (orbMode == 0)
        {
            // 互斥：窗口缩小成球再隐藏（动画见 CloseToOrbAsync）
            _ = CloseToOrbAsync();
            return;
        }
        // 并存/关闭：球已在外（并存）或本就没有（关闭），只藏主窗
        Hide();
        Append("[窗口已隐藏到系统托盘；双击托盘图标重新打开，右键托盘图标选“关闭启动器”彻底退出]\n");
    }

    private TrayMenuWindow CreateTrayMenu()
    {
        var menu = new TrayMenuWindow(this);
        menu.ApplyAppearance(_settings.Appearance, _timeMode == TimeMode.Daytime);
        return menu;
    }

    private void CreateTrayIcon()
    {
        try
        {
            // 右键托盘 → 弹 WPF 自定义菜单（启动器画风 + 弹性动效），替代原生白底菜单
            _trayIcon = new Forms.NotifyIcon
            {
                Text = "KZ的DSH Launcher",
                Icon = GetTrayIcon(),
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => ShowFromTray();
            _trayIcon.MouseUp += (_, e) =>
            {
                if (e.Button == Forms.MouseButtons.Right)
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal,
                        new System.Action(() => CreateTrayMenu().ShowAtCursor()));
            };
        }
        catch (Exception ex)
        {
            Append("!! [警告] 创建系统托盘图标失败: " + ex.Message + "\n");
        }
    }
    /// <summary>
    /// 重新显示（托盘菜单 / 第二个实例唤出本窗口时调用）
    /// </summary>
    public void ShowFromTray()
    {
        if (_settings.EffectiveOrbMode == 0) HideOrb();   // 互斥：主窗开则球退；并存则球继续留
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>悬浮球模式下的关窗：窗口向球的落点缩小+淡出，隐藏后显示悬浮球。</summary>
    private async Task CloseToOrbAsync()
    {
        double fromLeft = Left, fromTop = Top, fromW = ActualWidth, fromH = ActualHeight;
        try
        {
            double ballSize = _settings.OrbSize is >= 40 and <= 160 ? _settings.OrbSize : 64;
            OrbWindow.SizeForBall(ballSize, out double winW, out double winH);   // 高比宽多顶部头空间
            var wa = SystemParameters.WorkArea;
            double toLeft = _settings.OrbX >= 0 ? _settings.OrbX : wa.Right - winW - 12;
            double toTop = _settings.OrbY >= 0 ? _settings.OrbY : wa.Bottom - winH - 12;

            const int durMs = 320;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                double t = Math.Min(1.0, sw.ElapsedMilliseconds / (double)durMs);
                double k = t * t * (3 - 2 * t);   // smoothstep 缓动
                Left = fromLeft + (toLeft - fromLeft) * k;
                Top = fromTop + (toTop - fromTop) * k;
                Width = Math.Max(winW, fromW + (winW - fromW) * k);
                Height = Math.Max(winH, fromH + (winH - fromH) * k);
                Opacity = 1 - 0.75 * k;
                if (t >= 1) break;
                await Task.Delay(16);
            }

            Opacity = 1;
            Hide();
            // 还原窗口几何（下次打开时尺寸/位置正常）
            Width = fromW; Height = fromH; Left = fromLeft; Top = fromTop;
            Append("[窗口已缩小成悬浮球；双击托盘图标或右键悬浮球可重新打开]\n");
            ShowOrb();
        }
        catch
        {
            // 动画中途异常也要把窗口几何还原，否则下次打开会是个小球尺寸的窗口
            try { Opacity = 1; Width = fromW; Height = fromH; Left = fromLeft; Top = fromTop; Hide(); ShowOrb(); } catch { }
        }
    }

    /// <summary>显示悬浮球（并按需启动会话监控——球在才扫描，零后台开销）。</summary>
    private void ShowOrb()
    {
        if (_settings.EffectiveOrbMode == 2 || _paths is null) return;   // 关闭模式不出球
        try
        {
            if (_orb is null)
            {
                _orb = new OrbWindow(_settings);
                _orb.OpenWebRequested += (_, _) => OrbDoubleClick();    // 双击悬浮球 → 未启动则走启动流程，已启动则打开 web 端
                _orb.OpenLauncherRequested += (_, _) => ShowFromTray(); // 右键菜单 → 打开启动器
                _orb.HideRequested += (_, _) =>
                {
                    SetOrbMode(2);   // 右键隐藏 = 关闭悬浮窗
                };
                // 球菜单切换模式
                _orb.ModeChangeRequested += (_, mode) => SetOrbMode(mode);
            }
            _orb.ShowWithFade();   // 渐显
            if (_monitor is null)
            {
                _monitor = new SessionMonitorService(_paths);
                _monitor.StateChanged += (_, a) =>
                {
                    try { _ = Dispatcher.BeginInvoke(new Action(() => _orb?.SetState(a.State))); }
                    catch { }
                };
                // 进行中工作名单 → 悬浮球徽标 + 悬停列表
                _monitor.ActiveChanged += (_, names) =>
                {
                    try { _ = Dispatcher.BeginInvoke(new Action(() => _orb?.SetActiveSessions(names))); }
                    catch { }
                };
                // 状态切换气泡 → 悬浮球对话气泡
                _monitor.Bubble += (_, cue) =>
                {
                    try { _ = Dispatcher.BeginInvoke(new Action(() => _orb?.EnqueueBubble(cue))); }
                    catch { }
                };
            }
            _monitor.Start();
            _orb.SetState(_monitor.Current);
        }
        catch (Exception ex) { Append("!! [警告] 悬浮球显示失败: " + ex.Message + "\n"); }
    }

    private void HideOrb()
    {
        try { _monitor?.Stop(); } catch { }
        try { if (_orb is not null) _ = _orb.FadeOutHideAsync(); } catch { }   // 渐隐关闭
    }

    /// <summary>悬浮窗模式: 0互斥(只存一个) 1并存 2关闭。</summary>
    /// <summary>当前悬浮窗模式（供托盘菜单读取）。</summary>
    internal int CurrentOrbMode => _settings.EffectiveOrbMode;

    internal void SetOrbMode(int mode)
    {
        _settings.OrbMode = mode;
        _settings.Save();
        string[] names = { "仅隐藏启动器时显示（互斥）", "与启动器并存", "关闭悬浮窗" };
        Append("[悬浮球] 模式: " + names[mode] + "\n");
        ApplyOrbMode();
    }

    /// <summary>按当前模式与主窗可见性，刷新悬浮球的显示/隐藏。</summary>
    private void ApplyOrbMode()
    {
        int mode = _settings.EffectiveOrbMode;
        bool shouldShow = mode != 2 && (mode == 1 || !IsVisible);   // 并存总显示; 互斥仅主窗藏时; 关闭永不
        if (shouldShow) ShowOrb(); else HideOrb();
    }

    internal void ExitApplication()
    {
        _reallyExit = true;
        try { _monitor?.Dispose(); } catch { }
        try { _orb?.Close(); } catch { }
        // P1-3：退出前取消在途安装/更新任务（Run*Async 取消时会 Kill 子进程树，避免孤儿进程写半成品）
        try { _opCts?.Cancel(); } catch { }
        FlushLogBuffer();
        Close();
    }

    private Draw.Icon? GetTrayIcon()
    {
        try
        {
            string exe = Path.Combine(AppContext.BaseDirectory, "DSH-Launcher.exe");
            if (File.Exists(exe)) return Draw.Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        try { return Draw.SystemIcons.Application; }
        catch { return null; }
    }

    private async Task StartWebAsync()
    {
        // P1-1 竞态修复：检查与置位必须原子——原实现隔着 await CheckIntegrityAsync，
        // 双击「启动」会让两次调用都通过检查、拉起两个 web 进程（先起者成永久孤儿）。
        if (_paths is null || _busy) return;
        SetBusy(true);   // 走 SetBusy 同步禁用列表/按钮，与收尾的 SetBusy(false) 配套
        try
        {
        var prepare = Path.Combine(_paths.Root, "launcher-prepare.ps1");
        var root = Path.TrimEndingDirectorySeparator(_paths.Root);
        int prepareCode = await RunStreamingAsync("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{prepare}\" -Root \"{root}\"", root, CancellationToken.None);
        if (prepareCode != 0)
        {
            Append($"启动前适配失败（exit {prepareCode}），详见上方错误。\n");
            return;
        }
        Append("==== 文件完整性校验 + 兼容补丁（并行） ====\n");
        // P1-perf：完整性校验与兼容补丁互不依赖，并行执行（原串行白等两轮 node 子进程）
        var integrityTask = CheckIntegrityAsync();
        var patchTask = CompatPatchAsync();
        await Task.WhenAll(integrityTask, patchTask);
        var problems = integrityTask.Result;
        if (problems.Count == 0)
            Append("完整性检测通过。\n");
        else
        {
            Append("发现 " + problems.Count + " 个问题:\n");
            foreach (string p in problems)
                Append("  - " + p + "\n");
        }

        if (!File.Exists(_paths.DshBin))
        {
            Append("!! [错误] 未找到 dsh 入口: " + _paths.DshBin + "\n");
            return;
        }

        // 端口 3080 预检：被占用时询问是否结束占用进程，否则中止启动
        if (!await EnsurePort3080FreeAsync()) return;

        try
        {
            _webUrl = null;
            _webAutoOpened = false;
            lock (_bootLock)
            {
                _bootPendingPlugins.Clear();   // 新一轮启动重新诊断插件激活
                _gateSeen.Clear();             // 版本门禁播报去重按轮复位
                _gateSkips.Clear();            // 待豁免队列按轮复位（_gateAttempted 跨重启保留，防豁免-重启死循环）
            }

            // --no-open：dsh web 默认会自己打开默认浏览器；若启动器再自动打开就会双开两个页面。
            // 统一由启动器独占"打开浏览器"职责（自动打开勾选 / 手动「打开 UI」按钮）。
            var psi = NewProcessStartInfo(_paths.Node, "\"" + _paths.DshBin + "\" web --no-open", _paths.Root, Encoding.UTF8);

            psi.Environment["PATH"] = Path.GetDirectoryName(_paths.Node) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            var webOutput = new StringBuilder();
            // webOutput 只用于崩溃后特征分析——必须截尾：长跑数日的 web 日志全驻留内存可达数百 MB。
            // 崩溃特征（门禁拦截/loader 报错）总在末尾，留尾部 192KB 足够。
            void Accumulate(string data)
            {
                lock (webOutput)
                {
                    webOutput.AppendLine(data);
                    if (webOutput.Length > 256 * 1024)
                        webOutput.Remove(0, webOutput.Length - 192 * 1024);
                }
            }
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _webProcess = p;

            p.OutputDataReceived += (_, d) => { if (string.IsNullOrEmpty(d.Data)) return; Accumulate(d.Data); Append(d.Data + "\n"); MarkWebReady(d.Data); InspectBootLine(d.Data); _monitor?.NoteWebOutputLine(d.Data); };
            p.ErrorDataReceived += (_, d) => { if (string.IsNullOrEmpty(d.Data)) return; Accumulate(d.Data); Append(d.Data + "\n"); MarkWebReady(d.Data); InspectBootLine(d.Data); _monitor?.NoteWebOutputLine(d.Data); };
            p.Exited += (_, _) =>
            {
                int code = 0;
                try { code = p.ExitCode; } catch { }
                // Exited 不保证异步输出回调落地——末尾的门禁/崩溃特征行可能还在队列里；
                // 同步 WaitForExit()（此处为线程池线程）把 DataReceived 队列冲完再分析。
                try { p.WaitForExit(); } catch { }
                // P1 竞态修复：退出事件可能晚到（如重启已换上新进程），
                // 仅当退出的就是当前登记的进程时才清理状态并触发自动修复。
                if (!ReferenceEquals(_webProcess, p)) return;
                _webRunning = false;
                _webProcess = null;
                try { p.Dispose(); } catch { }   // 释放进程句柄（长跑多次重启会累积）
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    StartButton.Content = "启动";
                    SetBusy(false);
                    SetWebStatus(WebStatus.Stopped);
                    Append("[web 已退出，exit code: " + code + "]\n");
                    if (code != 0) TrayBalloon("DSH Web 已退出", "进程异常退出（exit code: " + code + "），详见控制台日志。", Forms.ToolTipIcon.Warning);
                    if (code != 0)
                    {
                        string text;
                        lock (webOutput) text = webOutput.ToString();
                        // P0 死锁修复：版本门禁拦死 required bundle 时 web 永不到 Running，
                        // 而旧逻辑的豁免只在 Running 后授予 → 永不豁免 → 永远启动失败。
                        // 输出里见到门禁拦截就直接授予豁免（不等 Running），授权后重启生效。
                        if (text.Contains("skipping profile bundle", StringComparison.Ordinal)
                            && text.Contains("is incompatible with dsh", StringComparison.Ordinal))
                        {
                            Append("==== 检测到版本门禁拦死启动（插件声明不兼容当前 dsh），直接授予豁免并重试 ====\n");
                            _ = ProcessGateSkipsAsync(restartIfStopped: true);
                            return;
                        }
                        string? broken = DshPluginService.ParseBootFailurePackage(text);
                        if (broken != null)
                        {
                            Append("==== 检测到插件 " + broken + " 导致 web 启动失败，自动禁用 ====\n");
                            bool ok = false;
                            string? err = null;
                            try { ok = _paths != null && DshPluginService.DisablePluginByName(_paths, broken, out err); }
                            catch (Exception ex) { err = ex.Message; }
                            Append(ok ? "已写入 cordis.patch.yml（禁用）。\n" : "!! 自动禁用失败: " + err + "\n");
                            if (_currentMode == CurrentModeCollection.DSH插件)
                                _ = Task.Run(() => LoadPluginsAsync());
                            if (ok && _bootRepairTries < 3)
                            {
                                _bootRepairTries++;
                                Append("正在重新启动 DeepSeek Harness Web UI ...\n");
                                _ = StartWebAsync();
                            }
                        }
                    }
                }));
            };

            SetWebStatus(WebStatus.Starting);
            p.Start();
            _webRunning = true;
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            StartButton.Content = "重启";
            SetBusy(false);
            Append("正在启动 DeepSeek Harness Web UI ...\n");
        }
        catch (Exception ex)
        {
            Append("!! [错误] 启动失败: " + ex.Message + "\n");
            _webRunning = false;
            _webProcess = null;
            SetWebStatus(WebStatus.Stopped);
            StartButton.Content = "启动";
            SetBusy(false);
        }
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>端口 3080 占用预检：被占时定位占用进程并询问是否结束后继续；刚被自己停掉的 web 进程宽限 1.5s 复查一次。</summary>
    private async Task<bool> EnsurePort3080FreeAsync()
    {
        int pid = await Task.Run(() => FindPortOwnerPid(3080)).ConfigureAwait(false);
        if (pid > 0 && pid == _lastKilledWebPid)
        {
            // 占用者是自己刚停止的 web 进程：等 1.5s 让端口释放后复查一次
            Append("端口 3080 仍被刚停止的 web 进程 (PID " + pid + ") 占用，等待释放...\n");
            await Task.Delay(1500);
            pid = await Task.Run(() => FindPortOwnerPid(3080)).ConfigureAwait(false);
        }
        if (pid <= 0) return true;

        string pname;
        try { pname = Process.GetProcessById(pid).ProcessName; } catch { pname = "未知进程"; }
        var answer = System.Windows.MessageBox.Show(
            "端口 3080 已被进程 " + pname + " (PID " + pid + ") 占用，Web UI 将无法启动。\n\n是否结束该进程并继续启动？",
            "端口被占用", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            Append("!! [提示] 已取消启动：端口 3080 被 " + pname + " (PID " + pid + ") 占用。\n");
            return false;
        }
        try
        {
            // 确认弹窗可能花了几十秒——Kill 前复查占用者仍是同一 PID（防 PID 复用杀错进程）
            int pidNow = await Task.Run(() => FindPortOwnerPid(3080)).ConfigureAwait(false);
            if (pidNow <= 0) { Append("端口 3080 已自行释放，继续启动。\n"); return true; }
            if (pidNow != pid)
            {
                Append("!! [提示] 端口 3080 的占用进程已变化（PID " + pid + " → " + pidNow + "），为防误杀已中止启动，请重试。\n");
                return false;
            }
            using var op = Process.GetProcessById(pid);
            op.Kill(entireProcessTree: true);
            // 轮询等端口真正释放（最多 5s），替代固定 800ms——socket 在进程树回收前可能仍在 LISTENING
            for (int i = 0; i < 20 && await Task.Run(() => FindPortOwnerPid(3080)).ConfigureAwait(false) > 0; i++)
                await Task.Delay(250);
            bool free = await Task.Run(() => FindPortOwnerPid(3080)).ConfigureAwait(false) <= 0;
            Append(free ? "已结束占用进程 " + pname + " (PID " + pid + ")，端口已释放，继续启动。\n"
                        : "!! [警告] 占用进程已结束但端口 3080 仍未释放，继续尝试启动。\n");
            return true;
        }
        catch (Exception ex)
        {
            Append("!! [错误] 结束占用进程失败: " + ex.Message + "\n");
            return false;
        }
    }

    /// <summary>查 3080 端口是否有监听；有则用 netstat -ano 反查 PID，查不到返回 -1。</summary>
    private static int FindPortOwnerPid(int port)
    {
        try
        {
            var listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            bool busy = false;
            foreach (var ep in listeners)
                if (ep.Port == port) { busy = true; break; }
            if (!busy) return -1;

            var psi = new ProcessStartInfo("netstat", "-ano")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return -1;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (string raw in output.Split('\n'))
            {
                string t = raw.Trim();
                if (!t.StartsWith("TCP", StringComparison.Ordinal)) continue;
                var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // 列：协议 本地地址 外部地址 状态 PID
                if (parts.Length >= 5 && parts[3] == "LISTENING" &&
                    parts[1].EndsWith(":" + port, StringComparison.Ordinal) &&
                    int.TryParse(parts[4], out int pid))
                    return pid;
            }
        }
        catch { }
        return -1;
    }

    private async Task RestartWebAsync()
    {
        if (_webProcess is { } p && !p.HasExited)
        {
            Append("正在停止当前 web 进程 (PID " + p.Id + ") ...\n");
            // 先摘除登记再杀（P1 竞态修复）：旧进程退出事件不会清理新进程状态、也不会触发自动修复重启
            _webProcess = null;
            _webRunning = false;
            _lastKilledWebPid = p.Id;
            try { p.Kill(entireProcessTree: true); } catch { }
            try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        else
        {
            _webRunning = false;
            _webProcess = null;
        }
        Append("正在重启 DeepSeek Harness Web UI ...\n");
        await StartWebAsync();
    }

    /// <summary>
    /// ================= 更新 =================
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy) return;
        if (VersionList.SelectedItem is not UiItem { Plugin: null } item) return;
        string target = item.Text;
        if (!DshPluginService.IsSafeToken(target))
        {
            Append("!! [错误] 版本号含非法字符，已阻止执行（命令行注入防护）。\n");
            return;
        }

        // F1：更新前确认——当前版本 → 目标版本 + 发布日期（若有）+ npm 页面
        string currentVer = _paths.GetInstalledVersion() ?? "未知";
        string dateLine = _versionDates.TryGetValue(target, out string? date) ? "\n目标发布日期: " + date : "";
        var confirm = System.Windows.MessageBox.Show(
            "即将更新 DSH：\n\n当前版本: " + currentVer + "\n目标版本: " + target + dateLine +
            "\n\nnpm 页面: https://www.npmjs.com/package/@deepseek-ai/dsh/v/" + target + "\n\n确定继续更新吗？",
            "确认更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            Append("已取消更新到 " + target + "。\n");
            return;
        }

        // 更新会重写 profiles\node_modules：web 运行会让脚本侧 Sync-ProfileAi 逐文件占用报错刷屏。
        // 原本在跑就先停（等进程树退出释放文件锁），finally 里无论成功/失败/取消都自动恢复；
        // 原本没开（webWasRunning=false）则不会多拉起一个 web。
        bool webWasRunning = _webRunning || (_webProcess is { } live && !live.HasExited);
        if (webWasRunning)
        {
            Append("更新需要先停止 dsh web，完成后会自动恢复运行。\n");
            await StopWebProcessAsync();
        }

        SetBusy(true);
        StartButton.IsEnabled = false;
        var ct = BeginOp("更新 DSH 到 " + target);
        try
        {
            Append("==== 开始更新 @deepseek-ai/dsh 到 " + target + " ====\n");
            string ps1 = Path.Combine(_paths.Root, "update-dsh.ps1");
            string psCmd = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; & '" + ps1.Replace("'", "''") + "' -TargetVersion '" + target + "'";
            int code = await RunStreamingAsync(
                "powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"" + psCmd + "\"",
                _paths.Root,
                ct);

            // 约定：exit 2 = 用户在脚本内确认环节主动跳过（非错误）
            Append(code == 0 ? "更新流程结束（成功）。\n"
                 : code == 2 ? "更新流程结束：已跳过更新，未做更改。\n"
                 : "更新流程结束（exit code: " + code + "）。\n");
            TrayBalloon("DSH 更新",
                code == 0 ? "已更新到 " + target : code == 2 ? "已跳过更新" : "更新失败（exit code: " + code + "）",
                code == 0 ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);

            RefreshInstalledVersion();

            // 更新成功后先打会话格式兼容补丁（旧版 plugin source 宽容化，幂等，
            // 防止旧插件触发 "format v4 message requires a producer-owned source kind"），
            // 再自动迁移历史会话到当前格式（此时 web 已停，迁移独占写锁不冲突）。
            // 避免用户首次打开旧会话时才触发迁移、一旦失败直接崩溃窗口。
            if (code == 0)
            {
                await CompatPatchAsync();
                await MigrateSessionsAsync();
            }
        }
        catch (Exception ex)
        {
            Append("!! [错误] 更新失败: " + ex.Message + "\n");
        }
        finally
        {
            EndOp(ct.IsCancellationRequested);
            StartButton.IsEnabled = true;
            SetBusy(false);
            // 恢复更新前自动停掉的 web：失败/取消同样恢复（会话迁移已在 try 内、web 停止时完成）；
            // 程序正在退出（_reallyExit）时不拉活，避免退出瞬间残留孤儿 web 进程。
            if (webWasRunning && !_reallyExit)
            {
                try
                {
                    Append("正在恢复 dsh web ...\n");
                    await StartWebAsync();
                }
                catch (Exception ex2)
                {
                    Append("!! [警告] web 自动恢复失败: " + ex2.Message + "（可手动点「启动」重试）\n");
                }
            }
        }
    }

    /// <summary>
    /// 重装当前版本（版本界面的「重装」按钮）：卸载当前 dsh 后重新下载同一版本。
    /// 与 UpdateButton_Click 同一套纪律：确认框 → 停 web → BeginOp（进度条+取消）→ finally 恢复 web。
    /// </summary>
    private async void ReinstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy) return;
        string? target = _paths.GetInstalledVersion();
        if (string.IsNullOrEmpty(target))
        {
            Append("!! [错误] 未检测到已安装的 dsh 版本，无法重装。\n");
            return;
        }
        if (!DshPluginService.IsSafeToken(target))
        {
            Append("!! [错误] 版本号含非法字符，已阻止执行（命令行注入防护）。\n");
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            "即将重装 DSH：\n\n当前版本: " + target + "\n\n会先卸载当前版本、再重新下载同一版本（配置文件和会话不受影响）。\n\n确定重装吗？",
            "确认重装", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            Append("已取消重装 " + target + "。\n");
            return;
        }

        bool webWasRunning = _webRunning || (_webProcess is { } live && !live.HasExited);
        if (webWasRunning)
        {
            Append("重装需要先停止 dsh web，完成后会自动恢复运行。\n");
            await StopWebProcessAsync();
        }

        SetBusy(true);
        StartButton.IsEnabled = false;
        var ct = BeginOp("重装 DSH " + target);
        try
        {
            Append("==== 开始重装 @deepseek-ai/dsh " + target + "（先卸载再下载） ====\n");
            string ps1 = Path.Combine(_paths.Root, "update-dsh.ps1");
            string psCmd = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; & '" + ps1.Replace("'", "''") + "' -Reinstall -TargetVersion '" + target + "'";
            int code = await RunStreamingAsync(
                "powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"" + psCmd + "\"",
                _paths.Root,
                ct);

            Append(code == 0 ? "重装流程结束（成功）。\n"
                 : code == 2 ? "重装流程结束：已跳过，未做更改。\n"
                 : "重装流程结束（exit code: " + code + "）。\n");
            TrayBalloon("DSH 重装",
                code == 0 ? "已重装 " + target : code == 2 ? "已跳过重装" : "重装失败（exit code: " + code + "）",
                code == 0 ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);

            RefreshInstalledVersion();

            if (code == 0)
            {
                await CompatPatchAsync();
                await MigrateSessionsAsync();
            }
        }
        catch (Exception ex)
        {
            Append("!! [错误] 重装失败: " + ex.Message + "\n");
        }
        finally
        {
            EndOp(ct.IsCancellationRequested);
            StartButton.IsEnabled = true;
            SetBusy(false);
            // 恢复重装前自动停掉的 web：失败/取消同样恢复；程序退出中不拉活。
            if (webWasRunning && !_reallyExit)
            {
                try
                {
                    Append("正在恢复 dsh web ...\n");
                    await StartWebAsync();
                }
                catch (Exception ex2)
                {
                    Append("!! [警告] web 自动恢复失败: " + ex2.Message + "（可手动点「启动」重试）\n");
                }
            }
        }
    }

    /// <summary>
    /// ================= 会话格式自动迁移 =================
    /// 新版 dsh 可能引入更高的会话格式（如 v4）。调用 DSH 根目录下的
    /// migrate-sessions.mjs（由官方持久化层驱动）离线迁移全部历史会话。
    /// 脚本只输出会话 id 与统计信息，不输出任何对话内容。
    /// </summary>
    private async Task MigrateSessionsAsync()
    {
        if (_paths is null) return;

        string script = Path.Combine(_paths.Root, "migrate-sessions.mjs");
        // 启动器目录随附一份，每次更新后刷新到 DSH 根目录（保证脚本与启动器同版本）
        string local = Path.Combine(AppContext.BaseDirectory, "migrate-sessions.mjs");
        if (File.Exists(local))
        {
            try { File.Copy(local, script, true); }
            catch (Exception ex) { Append("!! 部署 migrate-sessions.mjs 失败: " + ex.Message + "\n"); }
        }
        if (!File.Exists(script))
        {
            Append("!! 未找到 migrate-sessions.mjs，跳过会话迁移。\n");
            return;
        }

        Append("==== 自动迁移历史会话到当前格式 ====\n");
        string sessions = Path.Combine(_paths.Home, "sessions");
        int code = await RunStreamingAsync(
            _paths.Node,
            "\"" + script + "\" \"" + sessions + "\"",
            _paths.Root,
            CancellationToken.None);
        Append(code == 0
            ? "会话迁移完成。\n"
            : "会话迁移结束（exit code: " + code + "，个别失败项见上方输出，不影响本次更新）。\n");
    }

    /// <summary>
    /// ================= 会话格式兼容补丁（旧版 plugin source 宽容化） =================
    /// dsh 0.1.5+ 的 V4 准入校验遇到旧写法 {kind:'plugin',plugin:'&lt;名&gt;'} 会直接抛
    /// "format v4 message requires a producer-owned source kind"，导致整轮运行失败。
    /// dsh-compat-patch.mjs 把 DSH 核心里的这类抛错改为「自动提升为 plugin:&lt;名&gt; +
    /// 控制台警告一次」，不报错不退出；补丁幂等、按特征串定位，对未来 v5 等新包内
    /// 同款校验同样生效。在「更新 DSH 后」与「每次启动 web 前」各运行一次，保证方案长期存在。
    /// </summary>
    private async Task CompatPatchAsync()
    {
        if (_paths is null) return;

        string script = Path.Combine(_paths.Root, "dsh-compat-patch.mjs");
        // 启动器目录随附一份，每次运行前刷新到 DSH 根目录（保证脚本与启动器同版本）。
        // 注意：启动器通常就放在 DSH 根目录运行，此时源与目标是同一文件，必须跳过复制，
        // 否则 File.Copy 会因「复制覆盖自身」报 being used by another process。
        string local = Path.Combine(AppContext.BaseDirectory, "dsh-compat-patch.mjs");
        bool sameFile = string.Equals(
            Path.GetFullPath(local), Path.GetFullPath(script), StringComparison.OrdinalIgnoreCase);
        if (File.Exists(local) && !sameFile)
        {
            try { File.Copy(local, script, true); }
            catch (Exception ex) { Append("!! 部署 dsh-compat-patch.mjs 失败: " + ex.Message + "\n"); }
        }
        if (!File.Exists(script))
        {
            Append("!! 未找到 dsh-compat-patch.mjs，跳过会话格式兼容补丁。\n");
            return;
        }

        Append("==== 应用会话格式兼容补丁（旧版 plugin source 仅警告不报错） ====\n");
        // Root 末尾自带反斜杠（如 E:\DeepSeek Harness GUI\），直接加引号会让
        // Windows 命令行把 \" 解析成转义引号，导致脚本 argv 多出杂散的引号字符。
        string rootArg = _paths.Root.TrimEnd('\\', '/');
        int code = await RunStreamingAsync(
            _paths.Node,
            "\"" + script + "\" \"" + rootArg + "\"",
            _paths.Root,
            CancellationToken.None);
        if (code != 0)
            Append("!! [警告] 兼容补丁执行存在失败项（exit code: " + code + "），详见上方输出。\n");
    }

    /// <summary>
    /// ================= 模式切换 / 插件管理 =================
    /// </summary>
    private void SetMode(CurrentModeCollection mode)
    {
        bool changed = mode != _currentMode;
        _currentMode = mode;
        if (_settings.LastMode != (int)mode)   // 设置持久化：记录上次使用的侧栏模式
        {
            _settings.LastMode = (int)mode;
            _settings.Save();
        }
        ApplyMode();
        if (changed) AnimateEditionPane(DisplayBorder);
        CenterSidebarOn((int)mode);   // F17：选中模式自动转到视野正中
    }

    private void SideBtnVersions_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.DSH版本);
    private void SideBtnPlugins_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.DSH插件);
    private void SideBtnFetch_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.插件获取);
    private void SideBtnSkills_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.技能);
    private void SideBtnFetchSkills_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.获取技能);

    // 轮盘第 6/7 位：推荐插件/技能——转到正中后打开多选安装窗（不是内容模式，不切 _currentMode）
    private void SideBtnRecPlugins_Click(object sender, RoutedEventArgs e) => SideBtnOpenPicker(5, plugins: true);
    private void SideBtnRecSkills_Click(object sender, RoutedEventArgs e) => SideBtnOpenPicker(6, plugins: false);

    private RecommendedPickerWindow? _pickerWindow;   // 单实例：快速连点不许多开（多个推荐窗可并发跑多组安装）

    private void SideBtnOpenPicker(int wheelIndex, bool plugins)
    {
        CenterSidebarOn(wheelIndex);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                if (_pickerWindow is not null && _pickerWindow.IsLoaded)
                {
                    _pickerWindow.Activate();
                    return;
                }
                _pickerWindow = new RecommendedPickerWindow(this, plugins);
                _pickerWindow.Closed += (_, _) => _pickerWindow = null;
                _pickerWindow.Show();
            }
            catch (Exception ex) { Append("!! [错误] 打开推荐列表失败: " + ex.Message + "\n"); }
        };
        timer.Start();
    }

    /// <summary>美化 17：点击不在正中的侧栏按钮——先把它转到正中（250ms），再切模式，手感更跟手。</summary>
    private void SideBtnNavigate(CurrentModeCollection mode)
    {
        if (mode == _currentMode) { SetMode(mode); return; }
        CenterSidebarOn((int)mode);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => { timer.Stop(); SetMode(mode); };
        timer.Start();
    }

    private void UpdateSidebarSelection()
    {
        bool themed = _edition is not null;
        var active = (SolidColorBrush)BrushOf(themed ? _inks[2] : "#7C3AED");
        var idle = BrushOf(themed ? _inks[3] : "#5F333333");
        var idleText = themed ? BrushOf(_inks[1]) : System.Windows.Media.Brushes.White;
        for (int i = 0; i < _sideButtons.Count; i++)
        {
            var button = _sideButtons[i];
            bool selected = i == (int)_currentMode;
            button.Background = selected ? active : idle;
            button.Foreground = selected ? System.Windows.Media.Brushes.White : idleText;
            button.FontWeight = selected ? FontWeights.Bold : FontWeights.Normal;
            button.Effect = selected ? new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = themed ? active.Color : System.Windows.Media.Color.FromRgb(0x8B, 0x5C, 0xF6),
                BlurRadius = 14, ShadowDepth = 0, Opacity = 0.9
            } : null;
        }
    }

    private void ApplyMode()
    {
        bool versions = _currentMode == CurrentModeCollection.DSH版本;
        bool plugins = _currentMode == CurrentModeCollection.DSH插件;
        bool fetch = _currentMode == CurrentModeCollection.插件获取;
        bool skills = _currentMode == CurrentModeCollection.技能;
        bool fetchSkills = _currentMode == CurrentModeCollection.获取技能;

        if (fetch) { _fetchTopic = "dsh-plugin"; }
        else if (fetchSkills) { _fetchTopic = "agent-skills"; }

        RightPanelTitle.Text = fetch ? "可获取的插件 (双击进入GitHub)"
                             : fetchSkills ? "可获取的skill (双击进入GitHub)"
                             : plugins ? "当前安装的插件 (双击进入GitHub)"
                             : skills ? "已安装的skills (双击进入GitHub)"
                             : "可用的DSH 版本 (双击进入GitHub)";

        UpdateButton.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;
        ReinstallButton.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;
        EnsureHealthButton();
        if (_healthBtn is not null) _healthBtn.Visibility = plugins ? Visibility.Visible : Visibility.Collapsed;
        DeletePluginButton.Visibility = (plugins || skills) ? Visibility.Visible : Visibility.Collapsed;
        UpdatePluginButton.Visibility = plugins ? Visibility.Visible : Visibility.Collapsed;
        TogglePluginButton.Visibility = (plugins || skills) ? Visibility.Visible : Visibility.Collapsed;
        DownloadPluginButton.Visibility = (fetch || fetchSkills) ? Visibility.Visible : Visibility.Collapsed;
        SearchBar.Visibility = (fetch || fetchSkills) ? Visibility.Visible : Visibility.Collapsed;

        // —— 切换模式：彻底清理旧内容、作废所有在途加载器，再按新模式重新加载 ——
        _modeGeneration++;
        _fetchSeq++;
        _fetchBusy = false;
        _fetchStartPage = 1;
        _fetchEndPage = 0;
        _fetchHasMore = true;
        _items.Clear();
        VersionList.SelectedItem = null;

        if (versions)
        {
            if (_versionCache.Length > 0) FillVersions(_versionCache);
            else _ = Task.Run(LoadVersionsAsync);
        }
        else if (plugins)
        {
            _ = Task.Run(() => LoadPluginsAsync());
        }
        else if (skills)
        {
            _ = Task.Run(() => LoadSkillsAsync());
        }
        else
        {
            // 插件获取 / 获取技能：每次切换都全新加载（topic 也随之不同）
            _ = LoadRemotePluginsFreshAsync(null);
        }
        UpdateButtonsForSelection();
        UpdateSidebarSelection();
    }

    /// <summary>F20 骨架屏：列表加载期间填充微光占位条（真数据到达时经 _items.Clear() 自动替换）。</summary>
    private void ShowSkeleton(int count = 5)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => ShowSkeleton(count)); return; }
        _items.Clear();
        for (int i = 0; i < count; i++) _items.Add(UiItem.SkeletonItem());
    }

    /// <summary>真数据到达/加载失败时清掉骨架占位条（修：获取列表骨架残留呼吸图标）。</summary>
    private void RemoveSkeletons()
    {
        for (int i = _items.Count - 1; i >= 0; i--)
            if (_items[i].State == "Skeleton") _items.RemoveAt(i);
    }

    private void FillVersions(IEnumerable<string> versions)
    {
        _items.Clear();
        foreach (string v in FilterVersions(versions))
            _items.Add(UiItem.Version(v));
        UpdateButtonsForSelection();
    }

    private string[] FilterVersions(IEnumerable<string> versions)
    {
        string? installed = _paths?.GetInstalledVersion();
        if (installed is null) return versions.ToArray();
        return versions.Where(v => !string.Equals(v, installed, StringComparison.Ordinal)).ToArray();
    }
    /// <summary>
    /// 插件扫描
    /// </summary>
    /// <returns></returns>
    private string[] GetSelectedPluginKeys() => VersionList.SelectedItems.OfType<UiItem>()
        .Where(item => item.SkillName is null && item.Plugin is not null)
        .Select(item => item.Plugin!.Name).ToArray();

    private string[] GetSelectedSkillKeys() => VersionList.SelectedItems.OfType<UiItem>()
        .Where(item => item.SkillName is not null)
        .Select(item => item.SkillName!).ToArray();

    private async Task LoadPluginsAsync(bool AutoScan = false, IReadOnlyCollection<string>? selectionKeys = null)
    {
        if (_paths is null) return;
        int gen = _modeGeneration;
        IReadOnlyCollection<string>? restoreKeys = selectionKeys?.ToArray();
        try
        {
            // 手工刷新必须在骨架清空选择前捕获完整 key 集；自动扫描则在最终提交前捕获最新选择。
            if (!AutoScan && restoreKeys is null)
            {
                restoreKeys = Dispatcher.CheckAccess()
                    ? GetSelectedPluginKeys()
                    : await Dispatcher.InvokeAsync(() => GetSelectedPluginKeys());
            }
            if (!AutoScan)
            {
                Append("正在扫描本地已安装插件 (profile web) ...\n");
                ShowSkeleton();
            }
            // P2：扫描是同步文件 IO，移到线程池避免卡 UI
            List<PluginInfo> plugins = await Task.Run(() => DshPluginService.ScanPlugins(_paths)).ConfigureAwait(false);
            await DshPluginService.ResolveLatestVersionsAsync(_paths, plugins, Append).ConfigureAwait(false);

            if (gen != _modeGeneration) return;
            // 等待真实 UI commit 完成，调用方才能安全地结束 busy。
            await Dispatcher.InvokeAsync(new Action(() =>
            {
                if (gen != _modeGeneration) return;
                // 批操作期间的旧自动扫描不得覆盖最终手工刷新；手工刷新允许在 busy 内提交。
                if (AutoScan && _busy) return;
                // 模式已切走时不覆盖当前显示（gen 在线程池捕获，可能晚于下次模式切换）
                if (_currentMode != CurrentModeCollection.DSH插件) return;
                restoreKeys ??= GetSelectedPluginKeys();
                _items.Clear();
                var newItems = plugins.Select(UiItem.PluginItem).ToList();
                foreach (UiItem item in newItems) _items.Add(item);
                foreach (UiItem selected in BatchOperationPlanner.RestoreSelection(
                    newItems, item => item.Plugin?.Name, restoreKeys))
                    VersionList.SelectedItems.Add(selected);
                if (!AutoScan)
                    Append("插件扫描完成，共 " + plugins.Count + " 个插件。\n");
                UpdateButtonsForSelection();
            }));
        }
        catch (Exception ex)
        {
            Append("!! [错误] 插件扫描失败: " + ex.Message + "\n");
        }
    }

    private async Task LoadSkillsAsync(IReadOnlyCollection<string>? selectionKeys = null)
    {
        if (_paths is null) return;
        int gen = _modeGeneration;
        IReadOnlyCollection<string>? restoreKeys = selectionKeys?.ToArray();
        try
        {
            if (restoreKeys is null)
            {
                restoreKeys = Dispatcher.CheckAccess()
                    ? GetSelectedSkillKeys()
                    : await Dispatcher.InvokeAsync(() => GetSelectedSkillKeys());
            }
            Append("正在扫描 ~/.dsh/skills 下的技能...\n");
            ShowSkeleton();
            var skills = await Task.Run(() => DshPluginService.ScanSkillsWithState(_paths)).ConfigureAwait(false);
            if (gen != _modeGeneration) return;
            await Dispatcher.InvokeAsync(new Action(() =>
            {
                if (gen != _modeGeneration) return;
                // 模式已切走时不覆盖当前显示
                if (_currentMode != CurrentModeCollection.技能) return;
                _items.Clear();
                var newItems = skills.Select(skill => UiItem.Skill(skill.Name, skill.Enabled)).ToList();
                foreach (UiItem item in newItems) _items.Add(item);
                foreach (UiItem selected in BatchOperationPlanner.RestoreSelection(
                    newItems, item => item.SkillName, restoreKeys))
                    VersionList.SelectedItems.Add(selected);
                Append("技能扫描完成，共 " + skills.Count + " 个技能。\n");
                UpdateButtonsForSelection();
            }));
        }
        catch (Exception ex)
        {
            Append("!! [错误] 技能扫描失败: " + ex.Message + "\n");
        }
    }

    private async void DeletePluginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy) return;

        // 技能：快照所有选中名字；成功删除的自然消失，失败项在最终刷新后仍保持选中。
        if (_currentMode == CurrentModeCollection.技能)
        {
            var selectedSkills = VersionList.SelectedItems.OfType<UiItem>()
                .Where(item => item.SkillName is not null)
                .Select(item => item.SkillName!).ToList();
            if (selectedSkills.Count == 0) return;
            var confirm = System.Windows.MessageBox.Show(
                "确定删除选中的 " + selectedSkills.Count + " 个技能吗？\n" +
                string.Join("、", selectedSkills.Take(6)) + (selectedSkills.Count > 6 ? " 等" : "") +
                "\n整个目录将移入回收站（需要时可从回收站还原）。",
                "删除技能", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            SetBusy(true);
            var skillCt = BeginOp("删除技能（" + selectedSkills.Count + " 项）");
            try
            {
                Append("==== 批量删除技能（" + selectedSkills.Count + " 项） ====\n");
                var results = await BatchOperationPlanner.RunSerialAsync(selectedSkills, (name, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    DshPluginService.DeleteSkill(_paths, name);
                    Append("已移入回收站：" + name + "。\n");
                    return Task.CompletedTask;
                }, skillCt);
                foreach (var result in results.Where(result => result.Error is not null))
                    Append("!! [错误] 删除技能 " + result.Item + " 失败: " + result.Error!.Message + "\n");
                int failed = results.Count(result => result.Error is not null);
                Append("技能删除结束：成功 " + (results.Count - failed) + "，失败 " + failed + "。\n");
            }
            catch (Exception ex)
            {
                Append("!! [错误] 批量删除技能失败: " + ex.Message + "\n");
            }
            finally
            {
                try { await LoadSkillsAsync(selectedSkills); }
                catch (Exception ex) { Append("!! [错误] 删除后的技能刷新失败: " + ex.Message + "\n"); }
                EndOp(skillCt.IsCancellationRequested);
                SetBusy(false);
            }
            return;
        }

        if (_currentMode != CurrentModeCollection.DSH插件) return;
        var selectedPlugins = VersionList.SelectedItems.OfType<UiItem>()
            .Where(item => item.SkillName is null && item.Plugin is not null)
            .Select(item => item.Plugin!).ToList();
        if (selectedPlugins.Count == 0) return;

        string names = string.Join("、", selectedPlugins.Take(6).Select(plugin => plugin.Name)) +
            (selectedPlugins.Count > 6 ? " 等" : "");
        var confirmDel = System.Windows.MessageBox.Show(
            "确定删除选中的 " + selectedPlugins.Count + " 个插件吗？\n" + names +
            "\n删除后 60 秒内可在底部点「撤销」串行恢复规格已验证的插件；无法可靠恢复的项会单独列出。",
            "删除插件", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmDel != MessageBoxResult.Yes) return;

        SetBusy(true);
        var ct = BeginOp("删除插件（" + selectedPlugins.Count + " 项）");
        try
        {
            Append("==== 批量删除插件（" + selectedPlugins.Count + " 项） ====\n");
            var results = await BatchOperationPlanner.RunSerialAsync(selectedPlugins, async (plugin, token) =>
            {
                Append("删除 " + plugin.Name + " ...\n");
                string args = "\"" + _paths.DshBin + "\" plugin --profile web remove \"" + plugin.Name + "\"";
                int code = await RunStreamingAsync(_paths.Node, args, _paths.ProfileWeb, token);
                if (code != 0)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("exit code: " + code);
                }
                Append("已删除 " + plugin.Name + "。\n");
            }, ct);
            foreach (var result in results.Where(result => result.Error is not null))
                Append("!! [错误] 删除插件 " + result.Item.Name + " 失败: " + result.Error!.Message + "\n");
            var successfulDeletes = results.Where(result => result.Succeeded).ToList();
            var undoEntries = new List<BatchUndoEntry>();
            int unrecoverable = 0;
            foreach (var result in successfulDeletes)
            {
                var plugin = result.Item;
                var entry = BatchOperationPlanner.CreateUndoEntry(
                    plugin.Name, plugin.Spec, plugin.InstalledVersion, plugin.IsLocal, plugin.IsGithub);
                if (entry is null)
                {
                    unrecoverable++;
                    Append("!! [撤销不可用] " + plugin.Name + " 已删除，但原规格/安装版本无法安全恢复，未加入撤销批次。\n");
                }
                else undoEntries.Add(entry);
            }
            if (undoEntries.Count > 0) ShowUndoChip(undoEntries);
            int deletedCount = successfulDeletes.Count;
            int failed = results.Count - deletedCount;
            Append("插件删除结束：成功 " + deletedCount + "，失败 " + failed + "，可撤销 " + undoEntries.Count +
                (unrecoverable > 0 ? "，不可安全恢复 " + unrecoverable : "") +
                (ct.IsCancellationRequested ? "，已取消剩余项" : "") + "。\n");
            TrayBalloon("插件批量删除", "成功 " + deletedCount + " 个，失败 " + failed + " 个" +
                (undoEntries.Count > 0 ? "；60 秒内可撤销 " + undoEntries.Count + " 个" : "") +
                (unrecoverable > 0 ? "；" + unrecoverable + " 个不可安全恢复。" : "。"),
                failed == 0 && !ct.IsCancellationRequested ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            Append("!! [错误] 批量删除插件失败: " + ex.Message + "\n");
        }
        finally
        {
            try { await LoadPluginsAsync(false, selectedPlugins.Select(plugin => plugin.Name).ToArray()); }
            catch (Exception ex) { Append("!! [错误] 删除后的插件刷新失败: " + ex.Message + "\n"); }
            EndOp(ct.IsCancellationRequested);
            SetBusy(false);
        }
    }

    private async void UpdatePluginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy || _currentMode != CurrentModeCollection.DSH插件) return;
        var selectedPlugins = VersionList.SelectedItems.OfType<UiItem>()
            .Where(item => item.SkillName is null && item.Plugin is not null)
            .Select(item => item.Plugin!).ToList();
        if (selectedPlugins.Count == 0 || !selectedPlugins.Any(plugin => !plugin.IsLocal)) return;

        SetBusy(true);
        var ct = BeginOp("检查并更新插件（" + selectedPlugins.Count + " 项）");
        int updated = 0, skipped = 0;
        try
        {
            Append("==== 逐项检查并更新插件（" + selectedPlugins.Count + " 项，严格串行） ====\n");
            var results = await BatchOperationPlanner.RunSerialAsync(selectedPlugins, async (selected, token) =>
            {
                token.ThrowIfCancellationRequested();
                // 前一项安装可能改变共享依赖：每项都重新读取当前安装信息，而不是信任旧 UiItem。
                var current = await Task.Run(() => DshPluginService.ScanPlugins(_paths)
                    .FirstOrDefault(plugin => string.Equals(plugin.Name, selected.Name, StringComparison.OrdinalIgnoreCase)));
                if (current is null)
                {
                    skipped++;
                    Append("跳过 " + selected.Name + "：插件已不存在。\n");
                    return;
                }
                await DshPluginService.ResolveLatestVersionsAsync(_paths, new List<PluginInfo> { current }, Append);
                token.ThrowIfCancellationRequested();
                var decision = BatchOperationPlanner.DecideUpdate(
                    current.Name, current.Spec, current.IsLocal, current.IsGithub, current.HasUpdate, current.LatestVersion);
                switch (decision.Kind)
                {
                    case BatchUpdateKind.SkipLocal:
                        skipped++;
                        Append("跳过 local 插件 " + current.Name + "。\n");
                        return;
                    case BatchUpdateKind.CheckFailed:
                        skipped++;
                        Append("!! [更新检查失败] " + current.Name + "：未取得最新版本，未执行安装。\n");
                        return;
                    case BatchUpdateKind.NoUpdate:
                        skipped++;
                        Append(current.Name + " 已是最新（" + current.InstalledVersion + "），跳过。\n");
                        return;
                }

                Append("更新 " + current.Name + " （" + decision.Target + "） ...\n");
                int code = await InstallPluginAsync(decision.Target!, preserveGithubSpec: decision.PreserveGithubSpec);
                if (code != 0)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("exit code: " + code);
                }
                updated++;
                Append(current.Name + " 更新完成。\n");
            }, ct);
            foreach (var result in results.Where(result => result.Error is not null))
                Append("!! [错误] 更新插件 " + result.Item.Name + " 失败: " + result.Error!.Message + "\n");
            int failed = results.Count(result => result.Error is not null);
            Append("插件更新结束：更新 " + updated + "，跳过 " + skipped + "，失败 " + failed +
                (ct.IsCancellationRequested ? "，已取消剩余项" : "") + "。\n");
            TrayBalloon("插件批量更新", "更新 " + updated + " 个，跳过 " + skipped + " 个，失败 " + failed + " 个",
                failed == 0 && !ct.IsCancellationRequested ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            Append("!! [错误] 批量更新插件失败: " + ex.Message + "\n");
        }
        finally
        {
            try { await LoadPluginsAsync(false, selectedPlugins.Select(plugin => plugin.Name).ToArray()); }
            catch (Exception ex) { Append("!! [错误] 更新后的插件刷新失败: " + ex.Message + "\n"); }
            EndOp(ct.IsCancellationRequested);
            SetBusy(false);
        }
    }
    private async void TogglePluginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy) return;

        // 技能管理模式：SKILL.md ↔ SKILL.md.disabled 改名标记实现启停（DSH 只发现含 SKILL.md 的目录）
        if (_currentMode == CurrentModeCollection.技能)
        {
            var selectedSkills = VersionList.SelectedItems.OfType<UiItem>()
                .Where(item => item.SkillName is not null).ToList();
            bool? requested = BatchOperationPlanner.SelectToggleTarget(selectedSkills.Select(item => item.SkillEnabled));
            if (requested is not { } enableSkill) return;

            SetBusy(true);
            var ct = BeginOp((enableSkill ? "启用" : "禁用") + "技能（" + selectedSkills.Count + " 项）");
            int changed = 0, skipped = 0;
            try
            {
                Append("==== 批量" + (enableSkill ? "启用" : "禁用") + "技能（" + selectedSkills.Count + " 项） ====\n");
                var results = await BatchOperationPlanner.RunSerialAsync(selectedSkills, (item, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (item.SkillEnabled == enableSkill)
                    {
                        skipped++;
                        return Task.CompletedTask;
                    }
                    DshPluginService.SetSkillEnabled(_paths, item.SkillName!, enableSkill);
                    changed++;
                    Append(item.SkillName + "：" + (enableSkill ? "已启用" : "已禁用") + "。\n");
                    return Task.CompletedTask;
                }, ct);
                foreach (var result in results.Where(result => result.Error is not null))
                    Append("!! [错误] 技能 " + result.Item.SkillName + " 状态切换失败: " + result.Error!.Message + "\n");
                int failed = results.Count(result => result.Error is not null);
                Append("技能状态切换结束：成功 " + changed + "，跳过 " + skipped + "，失败 " + failed + "。\n");
            }
            catch (Exception ex)
            {
                Append("!! [错误] 批量技能状态切换失败: " + ex.Message + "\n");
            }
            finally
            {
                try { await LoadSkillsAsync(selectedSkills.Select(item => item.SkillName!).ToArray()); }
                catch (Exception ex) { Append("!! [错误] 技能刷新失败: " + ex.Message + "\n"); }
                EndOp(ct.IsCancellationRequested);
                SetBusy(false);
            }
            return;
        }

        if (_currentMode != CurrentModeCollection.DSH插件) return;
        var selectedPlugins = VersionList.SelectedItems.OfType<UiItem>()
            .Where(item => item.SkillName is null && item.Plugin is not null)
            .Select(item => item.Plugin!).ToList();
        var toggleable = selectedPlugins.Where(plugin => plugin.CanToggle).ToList();
        bool? requestedPlugin = BatchOperationPlanner.SelectToggleTarget(toggleable.Select(plugin => plugin.IsEnabled));
        if (requestedPlugin is not { } enable) return;

        SetBusy(true);
        var pluginCt = BeginOp((enable ? "开启" : "禁用") + "插件（" + selectedPlugins.Count + " 项）");
        int changedPlugins = 0, skippedPlugins = 0;
        try
        {
            Append("==== 批量" + (enable ? "开启" : "禁用") + "插件（" + selectedPlugins.Count + " 项） ====\n");
            var results = await BatchOperationPlanner.RunSerialAsync(selectedPlugins, (plugin, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!plugin.CanToggle || plugin.IsEnabled == enable)
                {
                    skippedPlugins++;
                    if (!plugin.CanToggle) Append("跳过 " + plugin.Name + "：没有可切换的 EntryIds。\n");
                    return Task.CompletedTask;
                }
                DshPluginService.SetPluginEnabled(_paths, plugin, enable);
                changedPlugins++;
                Append(plugin.Name + "：已写入 cordis.patch.yml（" + (enable ? "开启" : "禁用") + "）。\n");
                return Task.CompletedTask;
            }, pluginCt);
            foreach (var result in results.Where(result => result.Error is not null))
                Append("!! [错误] 插件 " + result.Item.Name + " 状态切换失败: " + result.Error!.Message + "\n");
            int failed = results.Count(result => result.Error is not null);
            Append("插件状态切换结束：成功 " + changedPlugins + "，跳过 " + skippedPlugins + "，失败 " + failed + "。\n");
        }
        catch (Exception ex)
        {
            Append("!! [错误] 批量插件状态切换失败: " + ex.Message + "\n");
        }
        finally
        {
            try { await LoadPluginsAsync(false, selectedPlugins.Select(plugin => plugin.Name).ToArray()); }
            catch (Exception ex) { Append("!! [错误] 插件刷新失败: " + ex.Message + "\n"); }
            EndOp(pluginCt.IsCancellationRequested);
            SetBusy(false);
        }
    }

    private void UpdateButtonsForSelection()
    {
        var item = VersionList.SelectedItem as UiItem;
        var selectedItems = VersionList.SelectedItems.OfType<UiItem>().ToList();
        bool versions = _currentMode == CurrentModeCollection.DSH版本;
        bool plugins = _currentMode == CurrentModeCollection.DSH插件;
        bool fetch = _currentMode == CurrentModeCollection.插件获取;
        bool skills = _currentMode == CurrentModeCollection.技能;
        bool fetchSkills = _currentMode == CurrentModeCollection.获取技能;
        var selectedPlugins = plugins
            ? selectedItems.Where(selected => selected.SkillName is null && selected.Plugin is not null)
                .Select(selected => selected.Plugin!).ToList()
            : new List<PluginInfo>();
        var selectedSkills = skills
            ? selectedItems.Where(selected => selected.SkillName is not null).ToList()
            : new List<UiItem>();
        bool skillSel = selectedSkills.Count > 0;
        var toggleablePlugins = selectedPlugins.Where(plugin => plugin.CanToggle).ToList();
        bool? pluginTarget = BatchOperationPlanner.SelectToggleTarget(toggleablePlugins.Select(plugin => plugin.IsEnabled));
        bool? skillTarget = BatchOperationPlanner.SelectToggleTarget(selectedSkills.Select(selected => selected.SkillEnabled));

        // web 在跑也允许点更新：UpdateButton_Click 会自动停 web 并在结束后恢复
        UpdateButton.IsEnabled = versions && item != null && !_busy && item.Plugin == null;
        // 重装：只要求当前装了版本（不需要选中某个版本项——重装的就是当前装着的那个）
        ReinstallButton.IsEnabled = versions && !_busy && !string.IsNullOrEmpty(_paths?.GetInstalledVersion());
        DeletePluginButton.IsEnabled = !_busy && (selectedPlugins.Count > 0 || skillSel);
        // 更新按钮只负责选择门禁；每项是否有新版本必须点击后重新查询，不能依赖旧缓存。
        int updateCandidates = selectedPlugins.Count(plugin => !plugin.IsLocal);
        UpdatePluginButton.IsEnabled = updateCandidates > 0 && !_busy;
        UpdatePluginButton.Content = updateCandidates > 1 ? "更新 (" + updateCandidates + ")" : "更新插件";
        if (pluginTarget is { } enablePlugins)
            TogglePluginButton.Content = (enablePlugins ? "开启" : "禁用") +
                (toggleablePlugins.Count > 1 ? " (" + toggleablePlugins.Count + ")" : "");
        else if (skillTarget is { } enableSkills)
            TogglePluginButton.Content = (enableSkills ? "启用" : "禁用") +
                (selectedSkills.Count > 1 ? " (" + selectedSkills.Count + ")" : "");
        TogglePluginButton.IsEnabled = !_busy && (pluginTarget is not null || skillTarget is not null);
        DownloadPluginButton.IsEnabled = (fetch || fetchSkills) && item != null && !string.IsNullOrEmpty(item.GithubUrl) && !_busy;
    }
    /// <summary>
    /// ================= 插件介绍 / 插件获取（GitHub 主题搜索） =================
    /// </summary>
    private async Task LoadItemDescAsync(UiItem item)
    {
        if (item.DescLoading) return;
        int gen = _modeGeneration;
        item.DescLoading = true;
        string? intro = null;
        try
        {
            if (_paths is not null && item.Plugin is { IsGithub: true } gp &&
                DshPluginService.TryGetOwnerRepo(gp.Spec) is (string owner, string repo))
            {
                intro = await DshPluginService.FetchGithubReadmeAsync(owner, repo).ConfigureAwait(false);
            }
            if (intro is null && _paths is not null && item.Plugin is { } lp)
                intro = DshPluginService.FindLocalPluginIntro(_paths, lp);
            if (intro is null && item.RemoteDesc is { Length: > 0 } rd)
                intro = rd;
        }
        catch { }
        finally
        {
            item.DescLoading = false;
        }
        string final = TrimDesc(intro) ?? "（无介绍文本）";
        _ = Dispatcher.BeginInvoke(new Action(() => { if (gen != _modeGeneration) return; item.Desc = final; }));
    }

    private static string? TrimDesc(string? s, int max = 700)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string t = s.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (t.Length <= max) return t;
        return t[..max] + "…";
    }

    private void StartRemoteSearch()
    {
        if (_currentMode != CurrentModeCollection.插件获取 && _currentMode != CurrentModeCollection.获取技能) return;
        string? q = string.IsNullOrWhiteSpace(PluginSearchBox.Text) ? null : PluginSearchBox.Text.Trim();
        _fetchQuery = q;
        _ = LoadRemotePluginsFreshAsync(q);
    }

    private async void PluginSearchButton_Click(object sender, RoutedEventArgs e)
    {
        StartRemoteSearch();
    }

    private void PluginSearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
            StartRemoteSearch();
    }



    private async Task LoadRemotePluginsFreshAsync(string? query)
    {
        if (_paths is null) return;
        int gen = _modeGeneration;
        int seq = ++_fetchSeq;   // 作废旧页面拉取，允许新加载立刻开始
        _fetchBusy = false;
        _fetchQuery = query;
        _fetchStartPage = 1;
        _fetchEndPage = 0;
        _fetchHasMore = true;
        await Task.Run(LoadInstalledKeys).ConfigureAwait(false);   // P2：扫描 IO 下线
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (gen != _modeGeneration) return;
            ShowSkeleton();
            Append(query is null
                ? "正在获取 " + _fetchTopic + " 列表...\n"
                : "正在搜索关键字「" + query + "」的 " + _fetchTopic + " 列表...\n");
        }));
        await AppendRemotePageAsync(1, gen, seq).ConfigureAwait(false);
    }

    private async Task AppendRemotePageAsync(int page, int gen, int seq)
    {
        if (_paths is null) return;
        if (gen != _modeGeneration || seq != _fetchSeq) return;   // 过期的拉取直接放弃
        if (_fetchBusy) return;                                    // 同一时刻只加载一页
        if (!_fetchHasMore && page > 1) return;
        _fetchBusy = true;
        try
        {
            var repos = await DshPluginService.SearchDshPluginReposAsync(_fetchQuery, page, _fetchTopic).ConfigureAwait(false);
            if (gen != _modeGeneration || seq != _fetchSeq) return;
            // P1-2 修复：fetch 成功后才登记页号——失败时保留原 _fetchEndPage，滚动到底可重试该页
            _fetchEndPage = page;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (gen != _modeGeneration || seq != _fetchSeq) return;
                RemoveSkeletons();   // 真数据到达：清掉骨架占位
                int index = 0;
                foreach (RemotePluginInfo r in repos)
                {
                    if (IsInstalledRemote(r)) { index++; continue; }
                    if (_items.Count >= 500)
                        _items.RemoveAt(0);
                    _items.Add(UiItem.Remote(r, (page - 1) * 10 + index + 1));
                    index++;
                }
                // P1 修复：页号由首条目的稳定序号反推（每页 10 条），
                // 修掉原「删 1 条就 +1 页」造成的页号漂移（重复请求/条目重复/空洞）
                if (_items.Count > 0 && _items[0].Serial > 0)
                    _fetchStartPage = (_items[0].Serial - 1) / 10 + 1;
                RenumberRemoteItems();
                if (repos.Count < 10)
                {
                    _fetchHasMore = false;
                    Append("没有更多远程" + _fetchTopic + "了。\n");
                }
                Append("已加载远程" + _fetchTopic + "列表（第 " + _fetchEndPage + " 页）。\n");
                UpdateButtonsForSelection();
            }));
        }
        catch (Exception ex)
        {
            // P1 修复：网络/限流异常不再伪装成"没有更多"——保留 hasMore，滚动到底可重试
            Append("!! [错误] 获取" + _fetchTopic + "列表失败: " + ex.Message + "（可滚动到底重试）\n");
            if (page == 1) _ = Dispatcher.BeginInvoke(new Action(RemoveSkeletons));   // 首页失败也要清骨架
        }
        finally
        {
            if (gen == _modeGeneration && seq == _fetchSeq) _fetchBusy = false;
        }
    }

    private async Task PrependRemotePageAsync(int page, int gen, int seq)
    {
        if (_paths is null || _fetchStartPage <= 1) return;
        if (gen != _modeGeneration || seq != _fetchSeq) return;
        if (_fetchBusy) return;
        _fetchBusy = true;
        try
        {
            var repos = await DshPluginService.SearchDshPluginReposAsync(_fetchQuery, page, _fetchTopic).ConfigureAwait(false);
            if (gen != _modeGeneration || seq != _fetchSeq) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (gen != _modeGeneration || seq != _fetchSeq) return;
                RemoveSkeletons();
                var remote = new List<UiItem>();
                int index = 0;
                foreach (RemotePluginInfo r in repos)
                {
                    if (IsInstalledRemote(r)) { index++; continue; }
                    remote.Add(UiItem.Remote(r, (page - 1) * 10 + index + 1));
                    index++;
                }
                remote.Reverse();
                foreach (UiItem r in remote)
                {
                    _items.Insert(0, r);
                    if (_items.Count > 500)
                        _items.RemoveAt(_items.Count - 1);
                }
                _fetchStartPage = page;
                // P1 修复：末页号由末条目的稳定序号反推，修掉原「删 1 条就 -1 页」的漂移
                if (_items.Count > 0 && _items[_items.Count - 1].Serial > 0)
                    _fetchEndPage = (_items[_items.Count - 1].Serial - 1) / 10 + 1;
                RenumberRemoteItems();
                UpdateButtonsForSelection();
            }));
        }
        catch (Exception ex)
        {
            Append("!! [错误] 加载上一页失败: " + ex.Message + "\n");
        }
        finally
        {
            if (gen == _modeGeneration && seq == _fetchSeq) _fetchBusy = false;
        }
    }

    private bool IsInstalledRemote(RemotePluginInfo r)
    {
        if (_installedKeys.Contains(r.FullName)) return true;
        if (_installedKeys.Contains(r.Owner + "/" + r.Repo)) return true;
        if (_installedKeys.Contains(r.Repo)) return true;
        return false;
    }

    private void RenumberRemoteItems()      // fetch mode: prefix stable global serial number
    {
        if ((int)_currentMode != 2 && (int)_currentMode != 4) return;
        const int pageSize = 10;
        for (int i = 0; i < _items.Count; i++)
        {
            var it = _items[i];
            if (it.Plugin is { } p && !string.IsNullOrEmpty(p.Name))
            {
                int serial = it.Serial > 0
                    ? it.Serial
                    : Math.Max(1, (Math.Max(1, _fetchStartPage) - 1) * pageSize + i + 1);
                it.Text = serial + ". " + p.Name;
            }
        }
    }

    private void LoadInstalledKeys()
    {
        _installedKeys.Clear();
        if (_paths is null) return;
        try
        {
            foreach (PluginInfo p in DshPluginService.ScanPlugins(_paths))
            {
                _installedKeys.Add(p.Name);
                if (DshPluginService.TryGetOwnerRepo(p.Spec) is (string o, string r))
                {
                    _installedKeys.Add(o + "/" + r);
                    _installedKeys.Add(r);
                }
            }
                if (_currentMode == CurrentModeCollection.获取技能)
                    foreach (string sk in DshPluginService.ScanSkills(_paths))
                        _installedKeys.Add(sk);
        }
        catch { }
    }

    private ScrollViewer? GetListScrollViewer()
    {
        foreach (var child in FindVisualChildren<ScrollViewer>(VersionList))
            if (child.ViewportHeight > 0)
                return child;
        return null;
    }

    private static T? FindAncestor<T>(System.Windows.DependencyObject? d) where T : System.Windows.DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private void VersionList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentMode == CurrentModeCollection.DSH版本) return;
        if (e.ClickCount > 1) return; // 快速双击时跳过取消选中，让 MouseDoubleClick 正常触发打开GitHub
        // Ctrl/Shift 多选交给 ListBox 默认行为，不做"点已选则取消"切换
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        var lbItem = FindAncestor<ListBoxItem>(e.OriginalSource as System.Windows.DependencyObject);
        if (lbItem == null) return;
        if (lbItem.IsSelected)
        {
            e.Handled = true;
            VersionList.SelectedItem = null;
        }
    }

    private void VersionList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_currentMode != CurrentModeCollection.插件获取 && _currentMode != CurrentModeCollection.获取技能) return;
        var sv = GetListScrollViewer();
        if (sv == null) return;
        bool down = e.Delta < 0;
        bool up = e.Delta > 0;
        if (down && sv.VerticalOffset >= sv.ScrollableHeight - 1 &&
            _fetchHasMore && !_fetchBusy)
        {
            _ = AppendRemotePageAsync(_fetchEndPage + 1, _modeGeneration, _fetchSeq);
        }
        // 触底但没有更多（或加载中）：什么都不做——ScrollToTop 拽回顶部的旧行为已移除
        else if (up && sv.VerticalOffset <= 0 && _fetchStartPage > 1 && !_fetchBusy)
        {
            _ = PrependRemotePageAsync(_fetchStartPage - 1, _modeGeneration, _fetchSeq);
        }
    }

    private async void DownloadPluginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy) return;
        if (VersionList.SelectedItem is not UiItem item) return;
        if (DshPluginService.TryGetOwnerRepo(item.GithubUrl) is not (string owner, string repo)) return;

        bool isSkillMode = _currentMode == CurrentModeCollection.获取技能;
        string spec = "github:" + owner + "/" + repo;
        SetBusy(true);
        var ct = BeginOp(isSkillMode ? "克隆技能 " + repo : "下载插件 " + repo);
        try
        {
            if (isSkillMode)
            {
                Append("==== 克隆技能 " + spec + " 到 ~/.dsh/skills ====\n");
                string targetDir = Path.Combine(_paths.SkillsDir, repo);
                if (Directory.Exists(targetDir))
                {
                    Append("技能目录已存在: " + targetDir + "，跳过克隆。\n");
                }
                else
                {
                    Directory.CreateDirectory(_paths.SkillsDir);
                    if (!DshPluginService.IsSafeToken(item.GithubUrl))
                    {
                        Append("!! [错误] 仓库地址含非法字符，已阻止执行（命令行注入防护）。\n");
                        return;
                    }
                    string cloneArgs = "clone --depth 1 \"" + item.GithubUrl + "\" \"" + targetDir + "\"";
                    int code = await RunStreamingAsync("git", cloneArgs, _paths.SkillsDir, ct);
                    Append(code == 0 ? "技能克隆完成。\n" : "技能克隆结束（exit code: " + code + "）。\n");
                }
            }
            else
            {
                Append("==== 下载插件 " + item.GithubUrl + " ====\n");
                int code = await InstallPluginAsync(item.GithubUrl!);
                Append(code == 0 ? "下载安装完成。\n" : "下载结束（exit code: " + code + "）。\n");
                TrayBalloon("插件安装", code == 0 ? repo + " 安装完成" : repo + " 安装失败（exit code: " + code + "）", code == 0 ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            Append("!! [错误] 下载失败: " + ex.Message + "\n");
        }
        finally
        {
            EndOp(ct.IsCancellationRequested);
            SetBusy(false);
        }
    }
    private async Task<int> InstallPluginAsync(
        string spec,
        bool preserveGithubSpec = false,
        bool allowVerifiedLocalSpec = false)
    {
        if (_paths is null) return -1;
        bool verifiedLocal = allowVerifiedLocalSpec && BatchOperationPlanner.IsSafeLocalSpec(spec);

        // 本地撤销不做 registry 预检；其余入口保持仅提示、不拦截的兼容性预检。
        string? compatWarning = verifiedLocal
            ? null
            : await DshPluginService.PreflightInstallCheckAsync(_paths, spec).ConfigureAwait(false);
        if (compatWarning is not null)
        {
            Append(compatWarning);
            TrayBalloon("兼容性提示", spec + " 未适配当前 dsh，仍继续安装", Forms.ToolTipIcon.Warning);
        }

        // 本地撤销有独立出口，绝不进入 GitHub/registry 识别或改写。
        if (verifiedLocal)
        {
            Append("按原本地规格恢复 " + spec + " ...\n");
            return (await RunDshPluginAddAsync(spec, allowVerifiedLocalSpec: true)).Code;
        }

        // 批量 GitHub 更新/撤销必须保留原 spec，不能从 HEAD package.json 改选 registry 版本。
        if (DshPluginService.TryGetOwnerRepo(spec) is not null)
            return await InstallFromGithubSpecAsync(spec, preserveGithubSpec);

        // 其余 npm name@version 仍作为单个 quoted 参数交给 dsh。
        Append("安装 " + spec + " ...\n");
        return (await RunDshPluginAddAsync(spec)).Code;
    }

    private async Task<int> InstallFromGithubSpecAsync(string spec, bool preserveOriginalSpec = false)
    {
        if (_paths is null) return -1;
        if (preserveOriginalSpec)
        {
            Append("保留原 GitHub spec，跳过 registry 改写: " + spec + "\n");
            return await InstallOriginalGithubSpecAsync(spec);
        }
        (string? npmName, string? npmVer) = await DshPluginService.FetchRepoPackageJsonAsync(spec);
        if (!string.IsNullOrEmpty(npmName) && DshPluginService.IsSafeToken(npmName))
        {
            using var probeCts = new CancellationTokenSource(20_000);
            (int Code, string Output, string Error) probe;
            try
            {
                probe = await RunCaptureAsync(_paths.Node, "\"" + _paths.NpmCli + "\" view \"" + npmName + "\" version", _paths.Root, probeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 20s 预检超时：跳过预检直接从 GitHub 装（与「安装失败」区分开）
                Append("npm 预检超时（20s），跳过预检继续安装。\n");
                probe = (-1, "", "");
            }
            if (probe.Code == 0 && !string.IsNullOrWhiteSpace(probe.Output))
            {
                string? npmSpec = BatchOperationPlanner.BuildGithubRegistrySpec(npmName, npmVer);
                if (npmSpec is null)
                {
                    Append("package.json 未提供明确安全版本，保留原 GitHub spec，不使用裸 npm 包名。\n");
                }
                else
                {
                    Append("优先从 npm 安装 " + npmSpec + "（registry 包自带构建产物，避免 git 缺失）...\n");
                    var r = await RunDshPluginAddAsync(npmSpec);
                    if (r.Code == 0) return 0;
                    Append("npm 安装失败（exit " + r.Code + "），回退 GitHub 安装。\n");
                }
            }
            else
            {
                Append(npmName + " 未在 npm 发布，直接从 GitHub 安装。\n");
            }
        }
        else
        {
            // 仓库 package.json 拉取失败（raw.githubusercontent.com / api.github.com 被拒、DNS 污染等）：
            // 拿不到真实包名，用 repo 末段名猜一次 npm 包名探测 registry；探到就走 npm 安装，探不到才落 git。
            // 网络全挂时 npm view 同样失败 → 体面降级：提示后走原 git 路径（缺 git 会失败并返回非 0，不炸 UI）。
            string guess = DshPluginService.TryGetOwnerRepo(spec)?.repo ?? "";
            if (guess.Length > 0 && DshPluginService.IsSafeToken(guess))
            {
                Append("无法读取仓库 package.json（GitHub 可能被拒），改用仓库名探测 npm: " + guess + " ...\n");
                (int Code, string Output, string Error) gprobe;
                try
                {
                    using var gcts = new CancellationTokenSource(20_000);
                    gprobe = await RunCaptureAsync(_paths.Node, "\"" + _paths.NpmCli + "\" view \"" + guess + "\" version", _paths.Root, gcts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Append("npm 探测超时（20s），跳过探测继续安装。\n");
                    gprobe = (-1, "", "");
                }
                catch (Exception ex)
                {
                    Append("npm 探测异常: " + ex.Message + "，跳过探测继续安装。\n");
                    gprobe = (-1, "", "");
                }
                if (gprobe.Code == 0 && !string.IsNullOrWhiteSpace(gprobe.Output))
                {
                    string gver = gprobe.Output.Trim();
                    string? npmSpec = BatchOperationPlanner.BuildGithubRegistrySpec(guess, gver);
                    if (npmSpec is null)
                    {
                        Append("npm 探测未返回明确安全版本，保留原 GitHub spec，不使用裸包名。\n");
                    }
                    else
                    {
                        Append("npm 上存在 " + npmSpec + "，优先从 npm 安装（registry 包自带构建产物，无需 git）...\n");
                        var gr = await RunDshPluginAddAsync(npmSpec);
                        if (gr.Code == 0) return 0;
                        Append("npm 安装失败（exit " + gr.Code + "），回退 GitHub 安装。\n");
                    }
                }
                else
                {
                    Append("npm 探测不到 " + guess + "（包未发布或网络不可用），回退 Git 安装（需要本机 git）。\n");
                }
            }
        }

        return await InstallOriginalGithubSpecAsync(spec);
    }

    /// <summary>只按原 GitHub spec 安装；registry 预检与批量保留路径共用 allowBuilds 重试。</summary>
    private async Task<int> InstallOriginalGithubSpecAsync(string spec)
    {
        if (_opCts?.IsCancellationRequested == true) return -1;
        Append("从 GitHub 安装 " + spec + " ...\n");
        var r2 = await RunDshPluginAddAsync(spec);
        if (r2.Code == 0) return 0;

        string? key = ExtractAllowBuildsKey(r2.Text);
        if (key is null) return r2.Code;
        if (_opCts?.IsCancellationRequested == true) return r2.Code;
        Append("检测到 pnpm 需放行构建脚本，自动添加 allowBuilds 并重试...\n");
        AddAllowBuildsEntry(key);
        var r3 = await RunDshPluginAddAsync(spec);
        if (r3.Code == 0) Append("放行后安装成功。\n");
        else Append("放行后仍失败（exit " + r3.Code + "），请检查插件是否兼容当前 dsh 版本，可到插件列表里删除。\n");
        return r3.Code;
    }

    private async Task<(int Code, string Text)> RunDshPluginAddAsync(string spec, bool allowVerifiedLocalSpec = false)
    {
        if (_paths is null) return (-1, "");
        bool verifiedLocal = allowVerifiedLocalSpec && BatchOperationPlanner.IsSafeLocalSpec(spec);
        if (!DshPluginService.IsSafeToken(spec) && !verifiedLocal)
        {
            Append("!! [错误] 插件标识含非法字符，已阻止执行（命令行注入防护）。\n");
            return (-1, "");
        }
        string quotedSpec = verifiedLocal
            ? BatchOperationPlanner.QuoteLocalSpec(spec)!
            : "\"" + spec + "\"";
        string args = "\"" + _paths.DshBin + "\" plugin --profile web add " + quotedSpec;
        var r = await RunStreamingCaptureAsync(_paths.Node, args, _paths.ProfileWeb, _opCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        if (r.Code == 0) return r;

        // dsh 0.1.7+ 兼容性闸门：插件 peerDependencies 未覆盖当前 dsh 版本时会拒绝安装。
        // 用户要求：不适配也照装 —— 此处解析拦截详情，自动登记"精确版本豁免"后重试安装，
        // 并在终端显著提示该插件未适配（风险自负，启动时可能报错）。
        var issue = ParseCompatibilityIssue(r.Text);
        if (issue is null) return r;

        Append("\n!! [兼容性提示] 插件 " + issue.Value.Package + " 与当前 dsh " + issue.Value.Runtime + " 不兼容。\n");
        Append("   原因: 插件声明其依赖的 " + issue.Value.PeerSummary + " 不包含 dsh " + issue.Value.Runtime + "。\n");
        Append("   按你的设置继续安装：正在登记精确版本豁免 ...\n");

        // 防注入：包标识与运行时版本都来自 dsh 输出，仍按白名单校验一次
        if (!DshPluginService.IsSafeToken(issue.Value.Package) || !DshPluginService.IsSafeToken(issue.Value.Runtime))
        {
            Append("!! [错误] 解析出的包标识/版本含非法字符，已阻止执行（命令行注入防护）。\n");
            return r;
        }

        string allowArgs = "\"" + _paths.DshBin + "\" plugin --profile web allow-version \"" + issue.Value.Package
                         + "\" --dsh-version \"" + issue.Value.Runtime + "\" --accept-risk";
        var allow = await RunStreamingCaptureAsync(_paths.Node, allowArgs, _paths.ProfileWeb, _opCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        if (allow.Code != 0)
        {
            Append("!! 登记版本豁免失败（exit code: " + allow.Code + "），本次未安装。\n");
            return r;
        }
        Append("   版本豁免已登记，正在重试安装 ...\n");

        var retry = await RunStreamingCaptureAsync(_paths.Node, args, _paths.ProfileWeb, _opCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        if (retry.Code == 0)
        {
            Append("!! [警告] 已强制安装 " + issue.Value.Package + "（版本豁免已登记）。\n");
            Append("   该插件未适配当前 dsh " + issue.Value.Runtime + "，启动时可能报错或功能异常；如出问题请禁用它。\n");
            TrayBalloon("不兼容但已安装", issue.Value.Package + " 未适配当前 dsh，已按你的要求强制安装", Forms.ToolTipIcon.Warning);
        }
        else
        {
            Append("!! 强制安装仍失败（exit code: " + retry.Code + "），可能被 pnpm 或网络拦下，详见上方输出。\n");
        }
        return retry;
    }

    /// <summary>
    /// 从 dsh plugin add 的失败输出中解析兼容性拦截详情（包@版本、当前 dsh 运行时版本、不兼容的依赖范围）。
    /// 官方输出形如：Plugin <pkg>@<ver> is incompatible with dsh <rt>: requirements {...}...
    /// （dsh 0.2.x 措辞为 "requirements"，旧版为 "peerDependencies"——两种都认；版本号限定字符集，不吞行内冒号。）
    /// </summary>
    private static (string Package, string Runtime, string PeerSummary)? ParseCompatibilityIssue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            text, @"Plugin\s+(?<pkg>\S+?)\s+is incompatible with dsh\s+(?<rt>[0-9A-Za-z.+-]+):\s+(?:requirements|peerDependencies)\s+(?<peers>\{.*?\})");
        if (!m.Success) return null;

        // 把 peerDependencies JSON 里的范围值去重合并，避免几十条刷屏（通常所有范围都相同）
        string peerSummary;
        try
        {
            using var doc = JsonDocument.Parse(m.Groups["peers"].Value);
            var ranges = new List<string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string? range = prop.Value.GetString();
                if (!string.IsNullOrEmpty(range) && !ranges.Contains(range)) ranges.Add(range);
            }
            peerSummary = ranges.Count == 1
                ? "dsh 核心包版本范围 " + ranges[0]
                : "dsh 核心包版本范围（" + string.Join("；", ranges) + "）";
        }
        catch
        {
            peerSummary = "dsh 核心包版本范围（详见上方英文输出）";
        }
        return (m.Groups["pkg"].Value, m.Groups["rt"].Value, peerSummary);
    }

    private static string? ExtractAllowBuildsKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string? prev = null;
        foreach (string raw in text.Split('\r', '\n'))
        {
            string line = raw.Trim();
            if (prev == "allowBuilds:" && line.EndsWith(": true", StringComparison.Ordinal))
                return line;
            prev = line;
        }
        return null;
    }

    private void AddAllowBuildsEntry(string keyLine)
    {
        if (_paths is null) return;
        string wy = Path.Combine(_paths.ProfileWeb, "pnpm-workspace.yaml");
        var lines = new List<string>();
        if (File.Exists(wy)) lines.AddRange(File.ReadAllLines(wy, Encoding.UTF8));
        else lines.AddRange(new[] { "packages:", "  - .", "", "nodeLinker: hoisted", "autoInstallPeers: false" });

        if (lines.Exists(l => l.Trim() == keyLine.Trim())) { Append("allowBuilds 条目已存在，跳过。\n"); return; }

        int idx = lines.FindIndex(l => l.Trim() == "allowBuilds:");
        if (idx >= 0)
        {
            lines.Insert(idx + 1, "  " + keyLine);
        }
        else
        {
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[lines.Count - 1])) lines.RemoveAt(lines.Count - 1);
            lines.Add(""); lines.Add("allowBuilds:"); lines.Add("  " + keyLine);
        }
        File.WriteAllText(wy, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        Append("已添加 allowBuilds 条目: " + keyLine + "\n");
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateButtonsForSelection();
        VersionList.IsEnabled = !busy;
    }

    /// <summary>构造隐藏窗口、重定向标准输出/错误的子进程启动参数。</summary>
    private static ProcessStartInfo NewProcessStartInfo(string file, string args, string cwd, Encoding enc) => new()
    {
        FileName = file,
        Arguments = args,
        WorkingDirectory = cwd,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardOutputEncoding = enc,
        StandardErrorEncoding = enc
    };

    private async Task<int> RunStreamingAsync(string file, string args, string cwd, CancellationToken ct, Encoding? outputEncoding = null)
    {
        var psi = NewProcessStartInfo(file, args, cwd, outputEncoding ?? Encoding.UTF8);

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, d) => { if (!string.IsNullOrEmpty(d.Data)) Append(d.Data + "\n"); };
        p.ErrorDataReceived += (_, d) => { if (!string.IsNullOrEmpty(d.Data)) Append(d.Data + "\n"); };

        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        try { await p.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); } catch { } }
        // WaitForExitAsync 不等 BeginOutputReadLine 的异步回调落地——dsh/pnpm 的报错/特征行恰恰在输出尾部，
        // 退出后必须补一次同步 WaitForExit() 把 DataReceived 队列冲完（此刻只剩输出流 EOF 等待，毫秒级）。
        try { p.WaitForExit(); } catch { }

        try { return p.ExitCode; }
        catch { return -1; }
    }

    private async Task<(int Code, string Text)> RunStreamingCaptureAsync(string file, string args, string cwd, CancellationToken ct, Encoding? outputEncoding = null)
    {
        var psi = NewProcessStartInfo(file, args, cwd, outputEncoding ?? Encoding.UTF8);
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, d) => { if (!string.IsNullOrEmpty(d.Data)) { sb.AppendLine(d.Data); Append(d.Data + "\n"); } };
        p.ErrorDataReceived += (_, d) => { if (!string.IsNullOrEmpty(d.Data)) { sb.AppendLine(d.Data); Append(d.Data + "\n"); } };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try { await p.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); } catch { } }
        // WaitForExitAsync 不等异步输出回调落地——兼容性门禁/allowBuilds 的关键报错恰在输出尾部，
        // 必须补一次同步 WaitForExit() 把 DataReceived 队列冲完（毫秒级，此时只等输出流 EOF）。
        try { p.WaitForExit(); } catch { }
        int code; try { code = p.ExitCode; } catch { code = -1; }
        return (code, sb.ToString());
    }

    private static async Task<(int Code, string Output, string Error)> RunCaptureAsync(
        string file, string args, string cwd, CancellationToken ct)
    {
        var psi = NewProcessStartInfo(file, args, cwd, Encoding.UTF8);

        using var p = new Process { StartInfo = psi };
        try
        {
            p.Start();
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            string output = await outTask;
            string error = await errTask;
            return (p.ExitCode, output, error);
        }
        catch (OperationCanceledException)
        {
            // P1-3：取消时杀掉子进程树——using Dispose 不会杀进程，否则会泄漏 npm/node 孤儿
            try { p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
    enum TimeMode
    {
        Night = 0,
        Daytime = 1
    }
    private static TimeMode _timeMode = TimeMode.Night;
    private BitmapImage? LoadBitmapImage(string path, int decodePixelWidth = 0)
    {
        try
        {
            var b = new BitmapImage();
            b.BeginInit();
            b.CacheOption = BitmapCacheOption.OnLoad;
            // P1-perf：大图按窗口宽度解码（1200 宽留 DPI 余量取 1600），解码量降到 1/4 以下
            if (decodePixelWidth > 0) b.DecodePixelWidth = decodePixelWidth;
            b.UriSource = new Uri(path, UriKind.Absolute);
            b.EndInit();
            b.Freeze();
            return b;
        }
        catch
        {
            return null;
        }
    }

    private void LoadBackground()
    {
        try
        {
            string? tex = ResolveTexture();
            if (tex is not null)
            {
                BgNightLayer.Source = LoadBitmapImage(Path.Combine(tex, "Background_0.png"), 1600);
                BgDayLayer.Source = LoadBitmapImage(Path.Combine(tex, "Background_1.png"), 1600);
                _iconNight = LoadBitmapImage(Path.Combine(tex, "CurrentNight.png"));
                _iconDay = LoadBitmapImage(Path.Combine(tex, "CurrentDaytime.png"));
            }

            BgNightLayer.Opacity = _timeMode == TimeMode.Night ? 1.0 : 0.0;
            BgDayLayer.Opacity = _timeMode == TimeMode.Daytime ? 1.0 : 0.0;

            ApplyUiTheme(_timeMode == TimeMode.Daytime);
            // 启动时把主题偏好同步给 WebUI（幂等）——否则上次写入失败会让两端主题长期不一致
            SetWebUiTheme(_timeMode == TimeMode.Daytime);
        }
        catch (Exception ex)
        {
            Append("!! [警告] 背景贴图加载失败: " + ex.Message + "\n");
        }
    }

    private void UpdateSwitchIcon(bool daytime)
    {
        // 胶囊轨道开关：图标贴在圆形滑钮上（轨道保持半透明底，不再被图标刷盖住）
        SwitchFace.Margin = _edition is null ? new Thickness(236, 0, 0, 0) : new Thickness(0);
        ImageSource? icon = _edition is null
            ? (daytime ? _iconDay : _iconNight)
            : ThemedSwitchIcons.Get(_edition.Id, daytime);
        NightSwitchKnob.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = ((SolidColorBrush)BrushOf(_edition is null ? "#8B5CF6" : _inks[4])).Color,
            ShadowDepth = 0, BlurRadius = _edition is null ? 10 : 3, Opacity = _edition is null ? 0.6 : 0.35
        };
        NightOrDaytimeSwitch.ToolTip = daytime ? "切换到夜间模式" : "切换到日间模式";
        System.Windows.Automation.AutomationProperties.SetName(NightOrDaytimeSwitch, (string)NightOrDaytimeSwitch.ToolTip);
        NightOrDaytimeSwitch_Border.Background = BrushOf(_edition is null ? "#40000000" : _inks[3]);
        NightOrDaytimeSwitch_Border.BorderBrush = BrushOf(_edition is null ? "#33FFFFFF" : _inks[4]);
        if (icon is not null)
            NightSwitchKnob.Background = new ImageBrush(icon) { Stretch = Stretch.Uniform };

        double target = daytime ? -40 : 0;
        if (NightSwitchKnob.RenderTransform is not TranslateTransform translation)
        {
            NightSwitchKnob.RenderTransform = new TranslateTransform(target, 0);
            return;
        }
        // A rapid reversal starts at the displayed position and always commits the new endpoint.
        double from = translation.X;
        if ((double)translation.GetAnimationBaseValue(TranslateTransform.XProperty) == target) return;
        translation.BeginAnimation(TranslateTransform.XProperty, null);
        translation.X = target;
        if (SystemParameters.ClientAreaAnimation && Math.Abs(target - from) > 0.01)
            translation.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, target, Motion.Normal)
                { EasingFunction = Motion.Fluent, FillBehavior = FillBehavior.Stop });
    }

    // 白天黑夜渐变：两张背景图交叉淡化
    private void CrossfadeBackground(bool daytime)
    {
        FadeLayer(BgNightLayer, daytime ? 0 : 1);
        FadeLayer(BgDayLayer, daytime ? 1 : 0);

        static void FadeLayer(System.Windows.Controls.Image layer, double target)
        {
            double from = layer.Opacity;
            layer.BeginAnimation(OpacityProperty, null);
            layer.Opacity = target;
            if (SystemParameters.ClientAreaAnimation && Math.Abs(from - target) > 0.001)
                layer.BeginAnimation(OpacityProperty, new DoubleAnimation(from, target, Motion.Ambient)
                    { EasingFunction = Motion.Fluent, FillBehavior = FillBehavior.Stop });
        }
    }

    private void NightOrDaytimeSwitch_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool daytime = _timeMode == TimeMode.Night;
            _timeMode = daytime ? TimeMode.Daytime : TimeMode.Night;
            ApplyUiTheme(daytime);
            CrossfadeBackground(daytime);
            SetWebUiTheme(daytime);
        }
        catch (Exception ex)
        {
            Append("!! [错误] 主题切换失败: " + ex.Message + "\n");
        }
    }


    private static System.Windows.Media.Brush BrushOf(string hex) => (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(hex)!;

    // F19 标题栏沉浸：DWM 暗色模式 + 标题栏着色，随昼夜主题
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    private void ApplyTitleBarTheme(bool daytime)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = daytime ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));            // DWMWA_USE_IMMERSIVE_DARK_MODE
            int caption = Draw.ColorTranslator.ToWin32(daytime ? Draw.Color.FromArgb(250, 250, 252) : Draw.Color.FromArgb(11, 11, 42));
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));         // DWMWA_CAPTION_COLOR
        }
        catch { }
    }

    private void SetThemeColor(string key, System.Windows.Media.Color c)
    {
        if (Resources[key] is not SolidColorBrush b) return;
        if (b.IsFrozen)
            Resources[key] = new SolidColorBrush(c);   // 画刷被冻结(模板/样式封装所致)时整只替换；DynamicResource 引用会自动跟随新实例
        else
            b.Color = c;
    }

    // 根据黑夜/白天模式调整界面颜色（主题资源化：只改写 Window.Resources 画刷的 Color，
    // 所有 DynamicResource 引用——面板/控制台/列表/卡片模板/骨架屏/状态灯——自动跟随，不再逐控件赋值）
    private void ApplyUiTheme(bool daytime)
    {
        SetThemeColor("PanelStrokeBrush", daytime ? System.Windows.Media.Color.FromArgb(153, 51, 51, 85) : System.Windows.Media.Color.FromArgb(74, 68, 68, 102));
        SetThemeColor("TitleFgBrush", daytime ? System.Windows.Media.Color.FromArgb(221, 16, 16, 36) : System.Windows.Media.Color.FromArgb(128, 255, 255, 255));
        SetThemeColor("ConsoleBgBrush", daytime ? System.Windows.Media.Color.FromArgb(120, 255, 255, 252) : System.Windows.Media.Color.FromArgb(191, 7, 10, 18));
        // 美化 1 配色换代：语义色 + 新 Accent（与 Window.Resources 默认夜间值同步）
        // UX 对比度：夜间主按钮 #8B5CF6(4.23:1) → #7C3AED(5.70:1)，与昼间同族紫
        SetThemeColor("AccentBrush", System.Windows.Media.Color.FromArgb(255, 124, 58, 237));
        SetThemeColor("AccentSubtleBrush", daytime ? System.Windows.Media.Color.FromArgb(38, 139, 92, 246) : System.Windows.Media.Color.FromArgb(51, 139, 92, 246));
        SetThemeColor("SuccessBrush", daytime ? System.Windows.Media.Color.FromArgb(255, 22, 163, 74) : System.Windows.Media.Color.FromArgb(255, 74, 222, 128));
        SetThemeColor("WarningBrush", daytime ? System.Windows.Media.Color.FromArgb(255, 217, 119, 6) : System.Windows.Media.Color.FromArgb(255, 251, 191, 36));
        SetThemeColor("DangerBrush", daytime ? System.Windows.Media.Color.FromArgb(255, 220, 38, 38) : System.Windows.Media.Color.FromArgb(255, 248, 113, 113));
        SetThemeColor("InfoBrush", daytime ? System.Windows.Media.Color.FromArgb(255, 37, 99, 235) : System.Windows.Media.Color.FromArgb(255, 96, 165, 250));
        SetThemeColor("ConsoleFgBrush", daytime ? System.Windows.Media.Color.FromArgb(255, 10, 60, 30) : System.Windows.Media.Color.FromArgb(255, 154, 255, 154));
        SetThemeColor("ListBgBrush", daytime ? System.Windows.Media.Color.FromArgb(204, 250, 250, 255) : System.Windows.Media.Color.FromArgb(191, 11, 14, 28));
        SetThemeColor("ListFgBrush", daytime ? System.Windows.Media.Color.FromArgb(221, 46, 46, 56) : System.Windows.Media.Color.FromArgb(255, 255, 255, 255));
        SetThemeColor("BaseFgBrush", daytime ? System.Windows.Media.Color.FromArgb(204, 16, 16, 36) : System.Windows.Media.Color.FromArgb(204, 255, 255, 255));
        SetThemeColor("CardBgBrush", daytime ? System.Windows.Media.Color.FromArgb(16, 0, 0, 0) : System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
        SetThemeColor("CardHoverBrush", daytime ? System.Windows.Media.Color.FromArgb(28, 0, 0, 0) : System.Windows.Media.Color.FromArgb(38, 255, 255, 255));
        SetThemeColor("SuffixBrush", daytime ? System.Windows.Media.Color.FromArgb(255, 30, 100, 200) : System.Windows.Media.Color.FromArgb(255, 77, 166, 255));
        SetThemeColor("DescBrush", daytime ? System.Windows.Media.Color.FromArgb(200, 16, 16, 36) : System.Windows.Media.Color.FromArgb(204, 255, 255, 255));
        SetThemeColor("SkeletonBrush", daytime ? System.Windows.Media.Color.FromArgb(38, 0, 0, 0) : System.Windows.Media.Color.FromArgb(51, 255, 255, 255));
        SetThemeColor("SkeletonBrush2", daytime ? System.Windows.Media.Color.FromArgb(28, 0, 0, 0) : System.Windows.Media.Color.FromArgb(38, 255, 255, 255));
        // F19 面板"伪亚克力"渐变（顶亮到面色的极淡过渡，不动背景图交叉淡化这一核心视觉资产）
        if (Resources["PanelBgBrush"] is System.Windows.Media.LinearGradientBrush g)
        {
            var c0 = daytime ? System.Windows.Media.Color.FromArgb(150, 255, 255, 250) : System.Windows.Media.Color.FromArgb(166, 18, 18, 30);
            var c1 = daytime ? System.Windows.Media.Color.FromArgb(120, 255, 255, 247) : System.Windows.Media.Color.FromArgb(150, 16, 16, 24);
            if (g.IsFrozen)
                Resources["PanelBgBrush"] = new System.Windows.Media.LinearGradientBrush(c0, c1, 90);   // 冻结则整只替换
            else
            {
                g.GradientStops[0].Color = c0;
                g.GradientStops[1].Color = c1;
            }
        }
        var previousEdition = _edition;
        ApplyEdition(daytime);
        if (previousEdition != _edition)
        {
            AnimateEditionPane(TerminalBorder);
            AnimateEditionPane(DisplayBorder);
        }
        UpdateSwitchIcon(daytime);
        ApplyTitleBarTheme(daytime);
        // 设置持久化：夜间模式变化时落盘（含启动恢复时的一致性写回——值未变则不写）
        if (_settings.NightMode == daytime)
        {
            _settings.NightMode = !daytime;
            _settings.Save();
        }
        // 体检窗随主题（单实例，未打开时为空跳过）
        try { _healthWindow?.ApplyTheme(!daytime); } catch { }
    }

    // 动态修改 WebUI 的黑夜/白天模式。
    // dsh 0.1.7 起设置已迁入 profile 配置文档 cordis.patch.yml（~/.dsh/settings.yaml 只在启动时被
    // 一次性导入后改名 .imported，继续写它对 WebUI 完全无效）——这就是"白天黑夜不再同步"的根因。
    // 仅当 cordis.patch.yml 不存在（旧版 dsh）时才回退到写 settings.yaml。
    private void SetWebUiTheme(bool daytime)
    {
        if (_paths is null) return;
        string pref = daytime ? "light" : "dark";

        string patchFile = Path.Combine(_paths.ProfileWeb, "cordis.patch.yml");
        if (File.Exists(patchFile))
        {
            if (DshPluginService.SetWebUiThemePreference(_paths, daytime))
            {
                Append("[主题] WebUI 已同步为" + (daytime ? "白天" : "黑夜") + "模式（cordis.patch.yml，无需重启立即生效）。\n");
                return;
            }
            Append("!! [警告] 写入 cordis.patch.yml 失败，回退旧版 settings.yaml 路径。\n");
        }

        string settingsPath = Path.Combine(_paths.Home, "settings.yaml");
        try
        {
            var lines = File.Exists(settingsPath)
                ? new List<string>(File.ReadAllLines(settingsPath))
                : new List<string>();
            bool done = false;
            for (int i = 0; i < lines.Count && !done; i++)
            {
                // 顶层 ui-theme: 段（整行恰好是键，或带行内注释）
                string t = lines[i].TrimEnd();
                if (t != "ui-theme:" && !t.StartsWith("ui-theme: ")) continue;
                int j = i + 1;
                bool foundPref = false;
                while (j < lines.Count && (lines[j].StartsWith(" ") || lines[j].StartsWith("\t")))
                {
                    if (lines[j].TrimStart().StartsWith("preference:"))
                    {
                        string indent = lines[j][..(lines[j].Length - lines[j].TrimStart().Length)];
                        lines[j] = indent + "preference: " + pref;
                        foundPref = true;
                        done = true;
                        break;
                    }
                    j++;
                }
                if (!foundPref)
                {
                    lines.Insert(i + 1, "  preference: " + pref);
                    done = true;
                }
            }
            if (!done)
            {
                lines.Add("ui-theme:");
                lines.Add("  preference: " + pref);
            }
            File.WriteAllLines(settingsPath, lines, new UTF8Encoding(false));
            Append("[主题] WebUI 已标记为" + (daytime ? "白天" : "黑夜") + "模式 (ui-theme.preference=" + pref + ")。\n");
        }
        catch (Exception ex)
        {
            Append("!! [警告] 写入 WebUI 主题失败: " + ex.Message + "\n");
        }
    }

    // 为所有按钮挂上点击/按压/hover 动效
    private void WireButtonEffects()
    {
        RootGrid.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnEditionClick), true);
        foreach (System.Windows.Controls.Button b in FindVisualChildren<System.Windows.Controls.Button>(RootGrid))
        {
            b.PreviewMouseLeftButtonDown += (_, _) => PlayClickEffect(b);
            WireButtonPress(b);
            WireButtonHover(b);
        }
    }

    /// <summary>UX P1-B1 按压反馈：按下缩到 0.96，松开/移出回弹（FillBehavior.Stop 不长期占用 RenderTransform）。</summary>
    private void WireButtonPress(System.Windows.Controls.Button b)
    {
        b.PreviewMouseLeftButtonDown += (_, _) => ScaleButtonTo(b, 0.96, 90);
        // 松开时若仍悬停则回到悬停态 1.05，否则回 1.0（放大-缩小脉冲只属于点击过程）
        b.PreviewMouseLeftButtonUp += (_, _) => ScaleButtonTo(b, b.IsMouseOver ? 1.05 : 1.0, 160);
        b.MouseLeave += (_, _) => { if (!b.IsPressed) return; ScaleButtonTo(b, 1.0, 160); };
    }

    /// <summary>UX P1-B1 悬停反馈：进入轻微上浮放大 1.05，移出回落。</summary>
    private void WireButtonHover(System.Windows.Controls.Button b)
    {
        b.MouseEnter += (_, _) => ScaleButtonTo(b, 1.05, 120);
        b.MouseLeave += (_, _) => ScaleButtonTo(b, 1.0, 160);
    }

    /// <summary>
    /// 按钮缩放动画公共件：目标值先写成本地值再播放补间，FillBehavior.Stop 让时钟完成即释放——
    /// 动画结束后停在目标值（悬停可保持放大不回弹），同时不长期占用 RenderTransform（侧栏景深仍可用）。
    /// </summary>
    private static void ScaleButtonTo(System.Windows.Controls.Button b, double scale, int ms)
    {
        if (!SystemParameters.ClientAreaAnimation || b.Parent is Canvas) return;
        try
        {
            b.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            var t = b.RenderTransform as ScaleTransform ?? new ScaleTransform(1.0, 1.0);
            b.RenderTransform = t;
            double from = t.ScaleX;   // 含在途时钟的当前显示值
            t.BeginAnimation(ScaleTransform.ScaleXProperty, null);   // 摘走在途时钟，避免与本地值打架
            t.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            t.ScaleX = scale; t.ScaleY = scale;   // 目标值落地：动画结束后保持在此值
            if (Math.Abs(from - scale) < 0.001) return;
            var anim = new DoubleAnimation(from, scale, TimeSpan.FromMilliseconds(ms))
            { EasingFunction = Motion.Fluent, FillBehavior = FillBehavior.Stop };
            t.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            t.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }
        catch { }
    }

    // ---- 状态行右侧小组件：打开 UI / 自动打开 / 日志（程序化创建，挂 WebStatusPanel，不碰 XAML） ----
    private bool _webActionsReady;
    private System.Windows.Controls.CheckBox? _autoOpenCheck;

    private void EnsureWebActions()
    {
        if (_webActionsReady) return;
        _webActionsReady = true;

        var openBtn = new System.Windows.Controls.Button
        {
            Content = "打开 UI", FontSize = 10, Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "在默认浏览器中打开 DSH Web UI"
        };
        if (TryFindResource("PrimaryButton") is Style btnStyle) openBtn.Style = btnStyle;
        openBtn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "AccentBrush");
        openBtn.Foreground = Brushes.White;
        openBtn.BorderThickness = new Thickness(0);
        openBtn.Click += (_, _) => OpenWebUi();

        _autoOpenCheck = new System.Windows.Controls.CheckBox
        {
            Content = "自动打开", FontSize = 10, IsChecked = _settings.AutoOpenBrowser,
            Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Web 就绪后自动在浏览器打开（每次启动只开一次）"
        };
        _autoOpenCheck.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TitleFgBrush");
        _autoOpenCheck.Checked += (_, _) => { _settings.AutoOpenBrowser = true; _settings.Save(); };
        _autoOpenCheck.Unchecked += (_, _) => { _settings.AutoOpenBrowser = false; _settings.Save(); };

        var logBtn = new System.Windows.Controls.Button
        {
            Content = "日志", FontSize = 10, Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "打开日志文件"
        };
        if (TryFindResource("PrimaryButton") is Style logStyle) logBtn.Style = logStyle;
        logBtn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "AccentSubtleBrush");
        logBtn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TitleFgBrush");
        logBtn.BorderThickness = new Thickness(0);
        logBtn.Click += (_, _) => ShowLogMenu(logBtn);

        // 程序化创建的按钮不在 WireButtonEffects 的初始枚举里，单独接上按压/hover 反馈
        foreach (var b in new[] { openBtn, logBtn })
        {
            b.PreviewMouseLeftButtonDown += (_, _) => PlayClickEffect(b);
            WireButtonPress(b);
            WireButtonHover(b);
        }

        WebStatusPanel.Children.Add(openBtn);
        WebStatusPanel.Children.Add(_autoOpenCheck);
        WebStatusPanel.Children.Add(logBtn);
    }

    /// <summary>「日志」按钮菜单：三类日志用记事本打开，文件不存在则提示到控制台。</summary>
    private void ShowLogMenu(System.Windows.Controls.Button anchor)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        AddLogMenuItem(menu, "启动器日志 (DSH-Launcher.log)", "DSH-Launcher.log");
        AddLogMenuItem(menu, "Web 日志 (DSH-Log.log)", "DSH-Log.log");
        AddLogMenuItem(menu, "更新日志 (update-dsh.log)", "update-dsh.log");
        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }

    private void AddLogMenuItem(System.Windows.Controls.ContextMenu menu, string header, string file)
    {
        var item = new System.Windows.Controls.MenuItem { Header = header };
        item.Click += (_, _) => OpenLogFile(file);
        menu.Items.Add(item);
    }

    private void OpenLogFile(string file)
    {
        if (_paths is null) return;
        string path = Path.Combine(_paths.Root, file);
        if (!File.Exists(path))
        {
            Append("!! [提示] 日志文件不存在: " + path + "\n");
            return;
        }
        try { Process.Start(new ProcessStartInfo("notepad.exe", "\"" + path + "\"") { UseShellExecute = true }); }
        catch (Exception ex) { Append("!! [错误] 打开日志失败: " + ex.Message + "\n"); }
    }

    // 点击按钮：气泡波纹 + 缩放弹跳
    private void PlayClickEffect(System.Windows.Controls.Button b)
    {
        if (_edition != null || !SystemParameters.ClientAreaAnimation) return;
        try
        {
            var pos = b.TransformToAncestor(RootGrid).Transform(new System.Windows.Point(b.ActualWidth / 2.0, b.ActualHeight / 2.0));
            var bubble = new System.Windows.Shapes.Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(120, 255, 255, 255)),
                IsHitTestVisible = false,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5)
            };
            var st = new ScaleTransform(1.0, 1.0);
            bubble.RenderTransform = st;
            Canvas.SetLeft(bubble, pos.X - 7);
            Canvas.SetTop(bubble, pos.Y - 7);
            FxLayer.Children.Add(bubble);

            var grow = new DoubleAnimation(1.0, 6.0, TimeSpan.FromMilliseconds(450))
            { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            var fade = new DoubleAnimation(0.9, 0.0, TimeSpan.FromMilliseconds(450));
            fade.Completed += (_, _) => FxLayer.Children.Remove(bubble);
            st.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            bubble.BeginAnimation(OpacityProperty, fade);
        }
        catch { }

        try
        {
            b.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            var t = b.RenderTransform as ScaleTransform ?? new ScaleTransform(1.0, 1.0);
            b.RenderTransform = t;
            // FillBehavior.Stop：弹跳结束后归还 RenderTransform 控制权（侧栏圆环的景深缩放要长期占用它）
            var pop = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
            pop.KeyFrames.Add(new EasingDoubleKeyFrame(0.94, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
            pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(230))));
            t.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            t.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }
        catch { }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var c in FindVisualChildren<T>(child)) yield return c;
        }
    }

    // 侧边栏：圆圈循环滚动（半径随按钮数量），滚轮转动圈层，y 在 60~140 区间不透明，上下渐隐、循环出现
    private void WireSidebar()
    {
        _sideButtons.Add(SideBtnVersions);
        _sideButtons.Add(SideBtnPlugins);
        _sideButtons.Add(SideBtnFetch);
        _sideButtons.Add(SideBtnSkills);
        _sideButtons.Add(SideBtnFetchSkills);
        _sideButtons.Add(SideBtnRecPlugins);   // 轮盘第 6 位：推荐插件多选安装
        _sideButtons.Add(SideBtnRecSkills);    // 轮盘第 7 位：推荐技能多选安装
        SideBar.SizeChanged += (_, _) => LayoutSidebar();
        Dispatcher.BeginInvoke(new Action(LayoutSidebar), DispatcherPriority.Background);
        SetSideAngle(0.0);
        UpdateSidebarSelection();

        // F17：侧边按钮错峰淡入（60ms 级联）；FillBehavior.Stop 结束后回落到 LayoutSidebar 设置的透明度
        for (int i = 0; i < _sideButtons.Count; i++)
        {
            var b = _sideButtons[i];
            var fade = new DoubleAnimation(0, 1, Motion.Normal)
            {
                BeginTime = TimeSpan.FromMilliseconds(60.0 * i),
                EasingFunction = Motion.Entrance,
                FillBehavior = FillBehavior.Stop
            };
            b.BeginAnimation(OpacityProperty, fade);
        }
    }

    // F17：滚轮惯性——每个滚轮刻度叠加冲击量，CompositionTarget.Rendering 按帧推进并指数衰减，
    // 停下后吸附到最近按钮正面。渲染帧驱动与界面刷新同步，杜绝 DispatcherTimer 优先级不足导致的卡顿。
    private void SideBar_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_sideButtons.Count == 0) return;
        double step = 2 * Math.PI / _sideButtons.Count;
        _sideAnimSw = null;                                       // 打断进行中的归位动画
        _sideWheelVelocity += (e.Delta < 0 ? step : -step) * 3.0; // 冲击量（弧度/秒，单格约 2/3 个按钮位）
        EnsureSideRenderLoop();
        e.Handled = true;
    }

    // 渲染帧循环：归位动画优先 → 惯性推进 → 静止后吸附并退订
    private void EnsureSideRenderLoop()
    {
        if (_sideRenderHooked) return;
        _sideRenderHooked = true;
        _sideLastFrame = DateTime.UtcNow;
        CompositionTarget.Rendering += SideRenderTick;
    }

    private void StopSideRenderLoop()
    {
        if (!_sideRenderHooked) return;
        CompositionTarget.Rendering -= SideRenderTick;
        _sideRenderHooked = false;
    }

    private void SideRenderTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        double dt = Math.Min(0.05, (now - _sideLastFrame).TotalSeconds);
        _sideLastFrame = now;

        if (_sideAnimSw is not null)                      // 归位/归中动画优先
        {
            double t = _sideAnimSw.Elapsed.TotalMilliseconds / _sideAnimMs;
            if (t >= 1) { _sideAnimSw = null; SetSideAngle(_sideAnimTo); }
            else SetSideAngle(_sideAnimFrom + (_sideAnimTo - _sideAnimFrom) * Motion.Fluent.Ease(t));
            return;
        }

        if (Math.Abs(_sideWheelVelocity) >= 0.02)         // 惯性推进 + 指数衰减
        {
            SetSideAngle(_sideAngle + _sideWheelVelocity * dt);
            _sideWheelVelocity *= Math.Pow(0.01, dt);
            return;
        }

        _sideWheelVelocity = 0;                           // 静止：退订渲染帧并吸附
        StopSideRenderLoop();
        SnapSidebarToNearest();
    }

    /// <summary>F17：把指定下标的侧边按钮转到视野正中（a=π 即正面）。</summary>
    private void CenterSidebarOn(int index)
    {
        int n = _sideButtons.Count;
        if (n == 0 || index < 0 || index >= n) return;
        double step = 2 * Math.PI / n;
        double target = Math.PI - index * step;
        double delta = (target - _sideAngle) % (2 * Math.PI);
        if (delta > Math.PI) delta -= 2 * Math.PI;
        if (delta < -Math.PI) delta += 2 * Math.PI;
        SetSideAngleAnimation(_sideAngle, _sideAngle + delta, 260);
    }

    /// <summary>F17：惯性停下后吸附到最近的按钮正面。</summary>
    private void SnapSidebarToNearest()
    {
        int n = _sideButtons.Count;
        if (n == 0) return;
        double step = 2 * Math.PI / n;
        double best = _sideAngle, bestDist = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double target = Math.PI - i * step;
            double delta = (target - _sideAngle) % (2 * Math.PI);
            if (delta > Math.PI) delta -= 2 * Math.PI;
            if (delta < -Math.PI) delta += 2 * Math.PI;
            if (Math.Abs(delta) < bestDist) { bestDist = Math.Abs(delta); best = _sideAngle + delta; }
        }
        SetSideAngleAnimation(_sideAngle, best, 180);
    }

    private void SetSideAngle(double angle) { _sideAngle = angle; LayoutSidebar(); }

    // 平滑插值动画到目标角度（F21 统一 Fluent 缓动；渲染帧驱动；开始时打断滚轮惯性）
    private void SetSideAngleAnimation(double from, double to, int ms)
    {
        _sideWheelVelocity = 0;
        _sideAnimFrom = from;
        _sideAnimTo = to;
        _sideAnimMs = Math.Max(1, ms);
        _sideAnimSw = System.Diagnostics.Stopwatch.StartNew();
        EnsureSideRenderLoop();
    }

    private void LayoutSidebar()
    {
        int n = _sideButtons.Count;
        if (n == 0) return;
        double w = SideBarCanvas.ActualWidth > 0 ? SideBarCanvas.ActualWidth : 96;
        double h = SideBarCanvas.ActualHeight > 0 ? SideBarCanvas.ActualHeight : 500;
        double r = Math.Max(70.0, n * 30.0);            // radius per button count (reduced spacing)
        bool horizontal = HorizontalSidebar;
        double length = horizontal ? w : h;
        if (horizontal) r = Math.Max(length / 2, n * 51.0);
        double cx = w / 2, cy = h / 2;
        const double bw = 92, bh = 40;
        for (int i = 0; i < n; i++)
        {
            double a = _sideAngle + i * (2 * Math.PI / n);
            a = ((a % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);   // 0..2π
            double position = length / 2 - r + (a / (2 * Math.PI)) * (2 * r);         // 竖直投影：a=π 正中，0/2π 贴顶/底（视野外）
            double op = FadeOpacity(position, length);
            // 美化 14：远近景深——离正中(a=π)越远按钮越小（1.06→0.76 连续映射）
            double d = Math.Abs(a - Math.PI) / Math.PI;                // 0=正中 1=视野外
            double scale = 1.06 - 0.3 * d * d;
            var b = _sideButtons[i];
            Canvas.SetLeft(b, (horizontal ? position : cx) - bw / 2);
            Canvas.SetTop(b, (horizontal ? cy : position) - bh / 2);
            b.Opacity = op;
            b.Visibility = op <= 0.01 ? Visibility.Hidden : Visibility.Visible;
            if (b.RenderTransform is not ScaleTransform st) { st = new ScaleTransform(); b.RenderTransform = st; }
            st.ScaleX = st.ScaleY = scale;
            // 美化 16：选中光晕随距中心连续衰减（常驻实例只调 Opacity，不重建）
            if (b.Effect is System.Windows.Media.Effects.DropShadowEffect fx)
                fx.Opacity = 0.9 * (1 - d);
        }
        // 美化 15：轨道线覆盖圆环竖直行程，定位珠标记正中焦点(y=cy)
        SideBarCanvas.ClipToBounds = horizontal;
        SideTrackLine.Width = horizontal ? w : 2;
        Canvas.SetLeft(SideTrackLine, horizontal ? 0 : cx - 1);
        Canvas.SetTop(SideTrackLine, horizontal ? cy - 1 : Math.Max(0, cy - r));
        SideTrackLine.Height = horizontal ? 2 : Math.Min(2 * r, h);
        Canvas.SetLeft(SideCenterBead, cx - 3);
        Canvas.SetTop(SideCenterBead, cy - 3);
    }

    private static double FadeOpacity(double center, double height)
    {
        const double fullTop = 30.0;                        // fade zone compressed: keep 30 at top/bottom
        double fullBottom = height - 30.0;
        if (center <= 0 || center >= height) return 0.0;
        if (center <= fullTop) return center / fullTop;
        if (center <= fullBottom) return 1.0;
        return (height - center) / (height - fullBottom);
    }
    private void NightOrDaytimeSwitch_MouseEnter(object sender, RoutedEventArgs e)
    {
        NightOrDaytimeSwitch_Border2.Opacity = 0.2;
    }

    private void NightOrDaytimeSwitch_MouseLeave(object sender, RoutedEventArgs e)
    {
        NightOrDaytimeSwitch_Border2.Opacity = 0.0;
    }
}
