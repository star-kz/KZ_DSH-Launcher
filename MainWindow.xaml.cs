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
            // Ctrl/Shift 多选：跳过介绍文档加载，只显示占位提示（底部操作按钮仍按 SelectedItem 单条处理）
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
    /// 定时器回调：窗口显示、置顶且处于"DSH插件"模式时，每 1 分钟自动扫描一次插件。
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
            _ = Task.Run(LoadVersionsAsync);
            // 设置持久化：恢复上次使用的侧栏模式（0=DSH版本 为默认，无需再切）
            if (_settings.LastMode is >= 0 and <= 4 && _settings.LastMode != (int)CurrentModeCollection.DSH版本)
                SetMode((CurrentModeCollection)_settings.LastMode);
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
    private void Append(string text)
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
                string old = File.ReadAllText(_logFile);
                File.WriteAllText(_logFile, old[(old.Length / 2)..], new UTF8Encoding(false));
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
            "启动DSH-WebUI.bat",
            "update-dsh.ps1",
            "start-dsh-webui.ps1",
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

        return problems;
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

    private async Task StopWebProcessAsync()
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

    /// <summary>web 就绪后统一处理被门禁跳过的插件：逐个授予精确版本豁免，全部授完后重启一次使其加载。</summary>
    private async Task ProcessGateSkipsAsync()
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
            var gm = System.Text.RegularExpressions.Regex.Match(line, @"Plugin\s+(?<pkgver>\S+?)\s+is incompatible with dsh\s+(?<rt>\S+)");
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
            try
            {
                Append("==== 安装 settingsScope 兼容层（dsh-settings-scope-shim） ====\n");
                string args = "\"" + _paths.DshBin + "\" plugin --profile web add \"" + shimDir + "\"";
                int code = await RunStreamingAsync(_paths.Node, args, _paths.ProfileWeb, CancellationToken.None);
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
    private void EnsureBundleRegistered(string name)
    {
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
    }

    /// <summary>F16：输出里出现就绪特征（监听地址/http/ready）时把状态灯置为运行中；顺手解析出完整 web URL（含 token）。</summary>
    private void MarkWebReady(string line)
    {
        if (line.Contains("http", StringComparison.OrdinalIgnoreCase))
        {
            var um = System.Text.RegularExpressions.Regex.Match(line, @"https?://[^\s""'<>\]]+");
            if (um.Success && (um.Value.Contains("127.0.0.1") || um.Value.Contains("localhost")))
                _webUrl = um.Value.TrimEnd('.', ',', ';', ':', ')', '。');
        }
        if (_webStatus != WebStatus.Starting) return;
        if (line.Contains("127.0.0.1") || line.Contains("http", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("listen", StringComparison.OrdinalIgnoreCase) || line.Contains("ready", StringComparison.OrdinalIgnoreCase))
            SetWebStatus(WebStatus.Running);
    }

    /// <summary>在默认浏览器打开 Web UI（用解析出的完整 URL，兜底 127.0.0.1:3080）。</summary>
    private void OpenWebUi()
    {
        string url = _webUrl ?? "http://127.0.0.1:3080";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Append("[已打开浏览器] " + url + "\n");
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

    // ---- F10 删除撤销（程序化 chip，挂在终端标题行状态灯左边，60 秒内有效） ----
    private Border? _undoChip;
    private DispatcherTimer? _undoTimer;
    private string _undoName = "", _undoSpec = "";

    private void ShowUndoChip(string name, string reinstallSpec)
    {
        System.Windows.Controls.Panel host = StatusActionPanel;
        _undoName = name; _undoSpec = reinstallSpec;
        if (_undoChip is null)
        {
            var label = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(8, 0, 4, 0),
                Foreground = TryFindResource("ListFgBrush") as Brush ?? Brushes.White
            };
            var undoBtn = new System.Windows.Controls.Button { Content = "撤销", FontSize = 10, Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "重新安装刚删除的插件" };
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
        if (_undoChip.Tag is TextBlock t) t.Text = "已删除 " + name;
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
        _undoSpec = "";
    }

    /// <summary>F10：撤销删除=按删除时记录的精确规格重装（GitHub 插件用原 spec，npm 插件锁回原版本）。</summary>
    private async Task UndoDeleteAsync()
    {
        if (_paths is null || _busy) return;
        string name = _undoName, spec = _undoSpec;
        if (string.IsNullOrEmpty(spec)) return;
        HideUndoChip();
        SetBusy(true);
        try
        {
            Append("==== 撤销删除：重新安装 " + name + " （" + spec + "） ====\n");
            int code = await InstallPluginAsync(spec);
            Append(code == 0 ? "已恢复 " + name + "。\n" : "恢复失败（exit code: " + code + "），可到插件获取页重新安装。\n");
            TrayBalloon("撤销删除", code == 0 ? name + " 已恢复" : name + " 恢复失败", code == 0 ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            await LoadPluginsAsync();
        }
        catch (Exception ex) { Append("!! [错误] 撤销删除失败: " + ex.Message + "\n"); }
        finally { SetBusy(false); }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_reallyExit) { FlushLogBuffer(); return; }
        e.Cancel = true;
        FlushLogBuffer();
        if (_settings.OrbEnabled)
        {
            // 悬浮球模式：窗口缩小成球再隐藏（动画见 CloseToOrbAsync）
            _ = CloseToOrbAsync();
            return;
        }
        Hide();
        Append("[窗口已隐藏到系统托盘；双击托盘图标重新打开，右键托盘图标选“关闭启动器”彻底退出]\n");
    }

    private void CreateTrayIcon()
    {
        try
        {
            var menu = new Forms.ContextMenuStrip();

            var show = new Forms.ToolStripMenuItem("显示启动器");
            show.Click += (_, _) => ShowFromTray();
            var quit = new Forms.ToolStripMenuItem("关闭启动器");
            quit.Click += (_, _) => ExitApplication();
            var stopWeb = new Forms.ToolStripMenuItem("停止DSH Web进程");
            stopWeb.Click += async (_, _) => await StopWebProcessAsync();
            // 悬浮球开关：点击切换 OrbEnabled（关窗缩小成球的前提）
            var orbItem = new Forms.ToolStripMenuItem("启动悬浮球");
            orbItem.Click += (_, _) =>
            {
                _settings.OrbEnabled = !_settings.OrbEnabled;
                _settings.Save();
                if (_settings.OrbEnabled)
                {
                    if (!IsVisible) ShowOrb();
                    Append("[悬浮球] 已启动（关闭窗口时窗口会缩小成球）。\n");
                }
                else
                {
                    HideOrb();
                    Append("[悬浮球] 已禁用。\n");
                }
            };
            menu.Opening += (_, _) => { orbItem.Text = _settings.OrbEnabled ? "禁用悬浮球" : "启动悬浮球"; };
            menu.Items.Add(show);
            menu.Items.Add(orbItem);
            menu.Items.Add(stopWeb);
            menu.Items.Add(quit);

            _trayIcon = new Forms.NotifyIcon
            {
                Text = "KZ的DSH Launcher",
                Icon = GetTrayIcon(),
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => ShowFromTray();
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
        HideOrb();   // 主窗打开时悬浮球退场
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
            double win = ballSize + OrbWindow.GlowPad * 2;   // 窗口 = 球 + 光晕边距
            var wa = SystemParameters.WorkArea;
            double toLeft = _settings.OrbX >= 0 ? _settings.OrbX : wa.Right - win - 12;
            double toTop = _settings.OrbY >= 0 ? _settings.OrbY : wa.Bottom - win - 12;

            const int durMs = 320;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                double t = Math.Min(1.0, sw.ElapsedMilliseconds / (double)durMs);
                double k = t * t * (3 - 2 * t);   // smoothstep 缓动
                Left = fromLeft + (toLeft - fromLeft) * k;
                Top = fromTop + (toTop - fromTop) * k;
                Width = Math.Max(win, fromW + (win - fromW) * k);
                Height = Math.Max(win, fromH + (win - fromH) * k);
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
        if (!_settings.OrbEnabled || _paths is null) return;
        try
        {
            if (_orb is null)
            {
                _orb = new OrbWindow(_settings);
                _orb.OpenLauncherRequested += (_, _) => ShowFromTray();
                _orb.HideRequested += (_, _) =>
                {
                    _settings.OrbEnabled = false;
                    _settings.Save();
                    HideOrb();
                    Append("[悬浮球] 已通过右键菜单隐藏（托盘菜单可重新启动）。\n");
                };
            }
            _orb.Show();
            if (_monitor is null)
            {
                _monitor = new SessionMonitorService(_paths);
                _monitor.StateChanged += (_, a) =>
                {
                    try { _ = Dispatcher.BeginInvoke(new Action(() => _orb?.SetState(a.Text, OrbStateColor(a.State)))); }
                    catch { }
                };
            }
            _monitor.Start();
            _orb.SetState(SessionMonitorService.TextOf(_monitor.Current), OrbStateColor(_monitor.Current));
        }
        catch (Exception ex) { Append("!! [警告] 悬浮球显示失败: " + ex.Message + "\n"); }
    }

    private void HideOrb()
    {
        try { _monitor?.Stop(); } catch { }
        try { _orb?.Hide(); } catch { }
    }

    private static string OrbStateColor(SessionMonitorService.OrbState s) => s switch
    {
        SessionMonitorService.OrbState.Thinking => "#FF8B5CF6",   // 思考=主题紫
        SessionMonitorService.OrbState.Ready => "#FF34D399",      // 准备好=绿
        SessionMonitorService.OrbState.Error => "#FFEF4444",      // 错误=红
        _ => "#FF9AA0B4",                                         // 待机=灰
    };

    private void ExitApplication()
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
        _busy = true;
        try
        {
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

            var webOutput = new StringBuilder();
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _webProcess = p;

            p.OutputDataReceived += (_, d) => { if (string.IsNullOrEmpty(d.Data)) return; lock (webOutput) webOutput.AppendLine(d.Data); Append(d.Data + "\n"); MarkWebReady(d.Data); InspectBootLine(d.Data); _monitor?.NoteWebOutputLine(d.Data); };
            p.ErrorDataReceived += (_, d) => { if (string.IsNullOrEmpty(d.Data)) return; lock (webOutput) webOutput.AppendLine(d.Data); Append(d.Data + "\n"); MarkWebReady(d.Data); InspectBootLine(d.Data); _monitor?.NoteWebOutputLine(d.Data); };
            p.Exited += (_, _) =>
            {
                int code = 0;
                try { code = p.ExitCode; } catch { }
                // P1 竞态修复：退出事件可能晚到（如重启已换上新进程），
                // 仅当退出的就是当前登记的进程时才清理状态并触发自动修复。
                if (!ReferenceEquals(_webProcess, p)) return;
                _webRunning = false;
                _webProcess = null;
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

            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            _webRunning = true;
            SetWebStatus(WebStatus.Starting);
            // 10s 兜底：输出迟迟未出现就绪特征，但进程仍活着 → 视为运行中
            var started = p;
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(10_000); } catch { return; }
                if (ReferenceEquals(_webProcess, started) && _webStatus == WebStatus.Starting)
                    SetWebStatus(WebStatus.Running);
            });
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
            _busy = false;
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
            using var op = Process.GetProcessById(pid);
            op.Kill(entireProcessTree: true);
            await Task.Delay(800);
            Append("已结束占用进程 " + pname + " (PID " + pid + ")，继续启动。\n");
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

        if (_webRunning)
        {
            Append("!! [提示] 正在运行 web ui，请先停止后再更新。\n");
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

        SetBusy(true);
        StartButton.IsEnabled = false;
        var ct = BeginOp("更新 DSH 到 " + target);
        try
        {
            Append("==== 开始更新 @deepseek-ai/dsh 到 " + target + " ====\n");
            string ps1 = Path.Combine(_paths.Root, "update-dsh.ps1");
            string psCmd = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; & '" + ps1 + "' -TargetVersion '" + target + "'";
            int code = await RunStreamingAsync(
                "powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"" + psCmd + "\"",
                _paths.Root,
                ct);

            Append(code == 0
                ? "更新流程结束（成功）。\n"
                : "更新流程结束（exit code: " + code + "）。\n");
            TrayBalloon("DSH 更新", code == 0 ? "已更新到 " + target : "更新失败（exit code: " + code + "）", code == 0 ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);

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
        _currentMode = mode;
        if (_settings.LastMode != (int)mode)   // 设置持久化：记录上次使用的侧栏模式
        {
            _settings.LastMode = (int)mode;
            _settings.Save();
        }
        ApplyMode();
        CenterSidebarOn((int)mode);   // F17：选中模式自动转到视野正中
    }

    private void SideBtnVersions_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.DSH版本);
    private void SideBtnPlugins_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.DSH插件);
    private void SideBtnFetch_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.插件获取);
    private void SideBtnSkills_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.技能);
    private void SideBtnFetchSkills_Click(object sender, RoutedEventArgs e) => SideBtnNavigate(CurrentModeCollection.获取技能);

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
        System.Windows.Media.Brush activeBg = BrushOf("#7C3AED");   // UX 对比度：夜间主按钮 #8B5CF6(4.23:1) → #7C3AED(5.70:1)
        System.Windows.Media.Brush idleBg = BrushOf("#5F333333");
        SideBtnVersions.Background = _currentMode == CurrentModeCollection.DSH版本 ? activeBg : idleBg;
        SideBtnPlugins.Background = _currentMode == CurrentModeCollection.DSH插件 ? activeBg : idleBg;
        SideBtnFetch.Background = _currentMode == CurrentModeCollection.插件获取 ? activeBg : idleBg;
        SideBtnSkills.Background = _currentMode == CurrentModeCollection.技能 ? activeBg : idleBg;
        SideBtnFetchSkills.Background = _currentMode == CurrentModeCollection.获取技能 ? activeBg : idleBg;
        SideBtnVersions.FontWeight = _currentMode == CurrentModeCollection.DSH版本 ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
        SideBtnPlugins.FontWeight = _currentMode == CurrentModeCollection.DSH插件 ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
        SideBtnFetch.FontWeight = _currentMode == CurrentModeCollection.插件获取 ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
        SideBtnSkills.FontWeight = _currentMode == CurrentModeCollection.技能 ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
        SideBtnFetchSkills.FontWeight = _currentMode == CurrentModeCollection.获取技能 ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;

        // F17：活动按钮主题紫光晕（每次新建实例，避免共享 Effect 的潜在问题）
        System.Windows.Media.Effects.DropShadowEffect Glow() => new()
        {
            Color = System.Windows.Media.Color.FromRgb(0x8B, 0x5C, 0xF6),
            BlurRadius = 14,
            ShadowDepth = 0,
            Opacity = 0.9
        };
        SideBtnVersions.Effect = _currentMode == CurrentModeCollection.DSH版本 ? Glow() : null;
        SideBtnPlugins.Effect = _currentMode == CurrentModeCollection.DSH插件 ? Glow() : null;
        SideBtnFetch.Effect = _currentMode == CurrentModeCollection.插件获取 ? Glow() : null;
        SideBtnSkills.Effect = _currentMode == CurrentModeCollection.技能 ? Glow() : null;
        SideBtnFetchSkills.Effect = _currentMode == CurrentModeCollection.获取技能 ? Glow() : null;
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
            _ = Task.Run(LoadSkillsAsync);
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
    private async Task LoadPluginsAsync(bool AutoScan = false)
    {

        if (_paths is null) return;
        int gen = _modeGeneration;
        try
        {
            if (!AutoScan)
            {
                Append("正在扫描本地已安装插件 (profile web) ...\n");
                ShowSkeleton();
            }
            // P2：扫描是同步文件 IO，移到线程池避免卡 UI
            List<PluginInfo> plugins = await Task.Run(() => DshPluginService.ScanPlugins(_paths)).ConfigureAwait(false);
            await DshPluginService.ResolveLatestVersionsAsync(_paths, plugins, Append).ConfigureAwait(false);

            if (gen != _modeGeneration) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (gen != _modeGeneration) return;
                // 模式已切走时不覆盖当前显示（gen 在线程池捕获，可能晚于下次模式切换）
                if (_currentMode != CurrentModeCollection.DSH插件) return;
                // 重扫保留选中项：自动刷新不再打断用户选择
                string? selectedName = (VersionList.SelectedItem as UiItem)?.Plugin?.Name;
                _items.Clear();
                UiItem? reselect = null;
                foreach (PluginInfo p in plugins)
                {
                    var it = UiItem.PluginItem(p);
                    _items.Add(it);
                    if (selectedName is not null && p.Name == selectedName) reselect = it;
                }
                if (reselect is not null) VersionList.SelectedItem = reselect;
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

    private async Task LoadSkillsAsync()
    {
        if (_paths is null) return;
        int gen = _modeGeneration;
        try
        {
            Append("正在扫描 ~/.dsh/skills 下的技能...\n");
            ShowSkeleton();
            var skills = await Task.Run(() => DshPluginService.ScanSkillsWithState(_paths)).ConfigureAwait(false);
            if (gen != _modeGeneration) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (gen != _modeGeneration) return;
                // 模式已切走时不覆盖当前显示
                if (_currentMode != CurrentModeCollection.技能) return;
                _items.Clear();
                foreach (var (name, enabled) in skills)
                    _items.Add(UiItem.Skill(name, enabled));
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

        // 技能管理模式：整个目录移入回收站（可从回收站还原，比直接删安全）
        if (_currentMode == CurrentModeCollection.技能)
        {
            if (VersionList.SelectedItem is not UiItem { SkillName: { } delSkill }) return;
            var confirm = System.Windows.MessageBox.Show(
                "确定删除技能 " + delSkill + " 吗？\n整个目录将移入回收站（需要时可从回收站还原）。",
                "删除技能", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            SetBusy(true);
            try
            {
                Append("==== 删除技能 " + delSkill + " ====\n");
                DshPluginService.DeleteSkill(_paths, delSkill);
                Append("已移入回收站。\n");
                await LoadSkillsAsync();
            }
            catch (Exception ex)
            {
                Append("!! [错误] 删除技能失败: " + ex.Message + "\n");
            }
            finally { SetBusy(false); }
            return;
        }

        if (VersionList.SelectedItem is not UiItem { Plugin: { } plugin }) return;

        SetBusy(true);
        var ct = BeginOp("删除插件 " + plugin.Name);
        try
        {
            Append("==== 删除插件 " + plugin.Name + " ====\n");
            string args = "\"" + _paths.DshBin + "\" plugin --profile web remove \"" + plugin.Name + "\"";
            int code = await RunStreamingAsync(_paths.Node, args, _paths.ProfileWeb, ct);
            Append(code == 0 ? "删除完成。\n" : "删除结束（exit code: " + code + "）。\n");
            if (code == 0)
            {
                // F10：记录可撤销的重装规格（GitHub 插件用原始 spec，npm 插件锁回当前版本）
                string spec = plugin.IsGithub ? plugin.Spec : plugin.Name + "@" + plugin.InstalledVersion;
                ShowUndoChip(plugin.Name, spec);
                TrayBalloon("插件已删除", plugin.Name + " 已删除，60 秒内可在底部点「撤销」恢复。", Forms.ToolTipIcon.Info);
            }
            await LoadPluginsAsync();
        }
        catch (Exception ex)
        {
            Append("!! [错误] 删除插件失败: " + ex.Message + "\n");
        }
        finally
        {
            EndOp(ct.IsCancellationRequested);
            SetBusy(false);
        }
    }

    private async void UpdatePluginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_paths is null || _busy) return;
        if (VersionList.SelectedItem is not UiItem { Plugin: { } plugin }) return;

        string target;
        if (plugin.IsGithub)
            target = plugin.Spec;
        else if (!string.IsNullOrEmpty(plugin.LatestVersion))
            target = plugin.Name + "@" + plugin.LatestVersion;   // 指定具体版本，绕过 pnpm 的 minimumReleaseAge 拦截
        else
            target = plugin.Name + "@latest";
        SetBusy(true);
        var ct = BeginOp("更新插件 " + plugin.Name);
        try
        {
            Append("==== 更新插件 " + plugin.Name + " （" + target + "） ====\n");
            int code = await InstallPluginAsync(target);
            Append(code == 0 ? "更新完成。\n" : "更新结束（exit code: " + code + "）。\n");
            TrayBalloon("插件更新", code == 0 ? plugin.Name + " 更新完成" : plugin.Name + " 更新失败（exit code: " + code + "）", code == 0 ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            await LoadPluginsAsync();
        }
        catch (Exception ex)
        {
            Append("!! [错误] 更新插件失败: " + ex.Message + "\n");
        }
        finally
        {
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
            if (VersionList.SelectedItem is not UiItem { SkillName: { } skillName } skillItem) return;
            bool enableSkill = !skillItem.SkillEnabled;
            SetBusy(true);
            try
            {
                Append("==== " + (enableSkill ? "启用" : "禁用") + "技能 " + skillName + " ====\n");
                DshPluginService.SetSkillEnabled(_paths, skillName, enableSkill);
                Append(enableSkill ? "已启用（SKILL.md 恢复，DSH 下次扫描即可发现）。\n"
                                   : "已禁用（SKILL.md 改名标记，DSH 不再发现该技能）。\n");
                await LoadSkillsAsync();
            }
            catch (Exception ex)
            {
                Append("!! [错误] 技能状态切换失败: " + ex.Message + "\n");
            }
            finally { SetBusy(false); }
            return;
        }

        if (VersionList.SelectedItem is not UiItem { Plugin: { } plugin }) return;

        bool enable = !plugin.IsEnabled;
        SetBusy(true);
        try
        {
            Append("==== " + (enable ? "开启" : "禁用") + "插件 " + plugin.Name + " ====\n");
            DshPluginService.SetPluginEnabled(_paths, plugin, enable);
            Append("已写入 cordis.patch.yml（" + (enable ? "开启" : "禁用") + "）。\n");
            await LoadPluginsAsync();
        }
        catch (Exception ex)
        {
            Append("!! [错误] 插件状态切换失败: " + ex.Message + "\n");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void UpdateButtonsForSelection()
    {
        var item = VersionList.SelectedItem as UiItem;
        bool versions = _currentMode == CurrentModeCollection.DSH版本;
        bool plugins = _currentMode == CurrentModeCollection.DSH插件;
        bool fetch = _currentMode == CurrentModeCollection.插件获取;
        bool skills = _currentMode == CurrentModeCollection.技能;
        bool fetchSkills = _currentMode == CurrentModeCollection.获取技能;
        bool skillSel = skills && item?.SkillName is not null;

        UpdateButton.IsEnabled = versions && item != null && !_busy && !_webRunning && item.Plugin == null;
        DeletePluginButton.IsEnabled = (plugins && item?.Plugin != null && !_busy) || (skillSel && !_busy);
        UpdatePluginButton.IsEnabled = plugins && item?.Plugin is { HasUpdate: true } && !_busy;
        if (plugins && item?.Plugin is { } pl)
            TogglePluginButton.Content = pl.IsEnabled ? "禁用" : "开启";
        else if (skillSel)
            TogglePluginButton.Content = item!.SkillEnabled ? "禁用" : "开启";
        TogglePluginButton.IsEnabled = (plugins && item?.Plugin is { } && !_busy && item.Plugin.CanToggle) || (skillSel && !_busy);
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
        else if (down && sv.VerticalOffset >= sv.ScrollableHeight - 1)
        {
            // P2-4 修复：翻页加载中滚到底直接忽略，不再 ScrollToTop 把用户拽回列表顶部
            if (!_fetchBusy) sv.ScrollToTop();
        }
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
    private async Task<int> InstallPluginAsync(string spec)
    {
        if (_paths is null) return -1;

        // 装前预检：仅作兼容性提示，不再拦截安装（用户要求"不适配也照装，只提示"）。
        // 覆盖全部安装入口：获取页下载 / 插件更新 / 撤销删除重装。
        string? compatWarning = await DshPluginService.PreflightInstallCheckAsync(_paths, spec).ConfigureAwait(false);
        if (compatWarning is not null)
        {
            Append(compatWarning);
            TrayBalloon("兼容性提示", spec + " 未适配当前 dsh，仍继续安装", Forms.ToolTipIcon.Warning);
        }

        // github 形态：优先解析 npm 包名从 registry 安装（registry 包自带构建产物，避免 git 缺 lib），
        // npm 不可用或失败时再回退到 git；git 被 pnpm 拦构建时自动补 allowBuilds 并重试一次。
        if (DshPluginService.TryGetOwnerRepo(spec) is not null)
            return await InstallFromGithubSpecAsync(spec);

        // 其余（npm name 或 name@version）直接交给 dsh plugin add
        Append("安装 " + spec + " ...\n");
        return (await RunDshPluginAddAsync(spec)).Code;
    }

    private async Task<int> InstallFromGithubSpecAsync(string spec)
    {
        if (_paths is null) return -1;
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
                string npmSpec = npmVer is not null ? npmName + "@" + npmVer : npmName;
                Append("优先从 npm 安装 " + npmSpec + "（registry 包自带构建产物，避免 git 缺失）...\n");
                var r = await RunDshPluginAddAsync(npmSpec);
                if (r.Code == 0) return 0;
                Append("npm 安装失败（exit " + r.Code + "），回退 GitHub 安装。\n");
            }
            else
            {
                Append(npmName + " 未在 npm 发布，直接从 GitHub 安装。\n");
            }
        }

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

    private async Task<(int Code, string Text)> RunDshPluginAddAsync(string spec)
    {
        if (_paths is null) return (-1, "");
        if (!DshPluginService.IsSafeToken(spec))
        {
            Append("!! [错误] 插件标识含非法字符，已阻止执行（命令行注入防护）。\n");
            return (-1, "");
        }
        string args = "\"" + _paths.DshBin + "\" plugin --profile web add \"" + spec + "\"";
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
    /// 官方输出形如：Plugin <pkg>@<ver> is incompatible with dsh <rt>: peerDependencies {"@deepseek-ai/dsh-x":">=..."}...
    /// </summary>
    private static (string Package, string Runtime, string PeerSummary)? ParseCompatibilityIssue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            text, @"Plugin\s+(?<pkg>\S+?)\s+is incompatible with dsh\s+(?<rt>\S+?):\s+peerDependencies\s+(?<peers>\{.*?\})");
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

        if (lines.Exists(l => l.TrimEnd() == keyLine)) { Append("allowBuilds 条目已存在，跳过。\n"); return; }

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
            if (tex is null) return;

            BgNightLayer.Source = LoadBitmapImage(Path.Combine(tex, "Background_0.png"), 1600);
            BgDayLayer.Source = LoadBitmapImage(Path.Combine(tex, "Background_1.png"), 1600);

            _iconNight = LoadBitmapImage(Path.Combine(tex, "CurrentNight.png"));
            _iconDay = LoadBitmapImage(Path.Combine(tex, "CurrentDaytime.png"));

            BgNightLayer.Opacity = _timeMode == TimeMode.Night ? 1.0 : 0.0;
            BgDayLayer.Opacity = _timeMode == TimeMode.Daytime ? 1.0 : 0.0;

            UpdateSwitchIcon();
            ApplyUiTheme(_timeMode == TimeMode.Daytime);
        }
        catch (Exception ex)
        {
            Append("!! [警告] 背景贴图加载失败: " + ex.Message + "\n");
        }
    }

    private void UpdateSwitchIcon()
    {
        // 胶囊轨道开关：图标贴在圆形滑钮上（轨道保持半透明底，不再被图标刷盖住）
        var icon = _timeMode == TimeMode.Night ? _iconNight : _iconDay;
        if (icon is not null)
            NightSwitchKnob.Background = new ImageBrush(icon) { Stretch = Stretch.Uniform };

        // 滑钮滑动：夜间靠右(X=0, 基准 Margin 281)，白天靠左(X=-40 = 轨道86 - 滑钮40 - 两侧边距3×2)
        if (NightSwitchKnob.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform(0, 0);
            NightSwitchKnob.RenderTransform = tt;   // 首次按当前态直接定位，不播动画
            tt.X = _timeMode == TimeMode.Night ? 0 : -40;
            return;
        }
        double targetX = _timeMode == TimeMode.Night ? 0 : -40;
        if (Math.Abs(tt.X - targetX) > 0.01)
            tt.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(tt.X, targetX, TimeSpan.FromMilliseconds(270)) { EasingFunction = Motion.Fluent });
    }

    // 白天黑夜渐变：两张背景图交叉淡化
    private void CrossfadeBackground(bool daytime)
    {
        var dur = Motion.Ambient;          // F21 统一动效规范
        var ease = Motion.Fluent;
        BgNightLayer.BeginAnimation(OpacityProperty,
            new DoubleAnimation(BgNightLayer.Opacity, daytime ? 0.0 : 1.0, dur) { EasingFunction = ease });
        BgDayLayer.BeginAnimation(OpacityProperty,
            new DoubleAnimation(BgDayLayer.Opacity, daytime ? 1.0 : 0.0, dur) { EasingFunction = ease });
    }

    private void NightOrDaytimeSwitch_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool daytime = _timeMode == TimeMode.Night;
            _timeMode = daytime ? TimeMode.Daytime : TimeMode.Night;
            ApplyUiTheme(daytime);
            CrossfadeBackground(daytime);
            UpdateSwitchIcon();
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
        double cx = w / 2, cy = h / 2;
        const double bw = 92, bh = 40;
        for (int i = 0; i < n; i++)
        {
            double a = _sideAngle + i * (2 * Math.PI / n);
            a = ((a % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);   // 0..2π
            double y = cy - r + (a / (2 * Math.PI)) * (2 * r);         // 竖直投影：a=π 正中，0/2π 贴顶/底（视野外）
            double op = FadeOpacity(y, h);
            // 美化 14：远近景深——离正中(a=π)越远按钮越小（1.06→0.76 连续映射）
            double d = Math.Abs(a - Math.PI) / Math.PI;                // 0=正中 1=视野外
            double scale = 1.06 - 0.3 * d * d;
            var b = _sideButtons[i];
            Canvas.SetLeft(b, cx - bw / 2);
            Canvas.SetTop(b, y - bh / 2);
            b.Opacity = op;
            b.Visibility = op <= 0.01 ? Visibility.Hidden : Visibility.Visible;
            if (b.RenderTransform is not ScaleTransform st) { st = new ScaleTransform(); b.RenderTransform = st; }
            st.ScaleX = st.ScaleY = scale;
            // 美化 16：选中光晕随距中心连续衰减（常驻实例只调 Opacity，不重建）
            if (b.Effect is System.Windows.Media.Effects.DropShadowEffect fx)
                fx.Opacity = 0.9 * (1 - d);
        }
        // 美化 15：轨道线覆盖圆环竖直行程，定位珠标记正中焦点(y=cy)
        Canvas.SetLeft(SideTrackLine, cx - 1);
        Canvas.SetTop(SideTrackLine, Math.Max(0, cy - r));
        SideTrackLine.Height = Math.Min(2 * r, h);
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
