using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace K_launcher;

public partial class App : System.Windows.Application
{
    // 单实例：命名互斥体标识“已有启动器实例（含隐藏在托盘的）”，命名事件用于通知它唤出主窗口
    private const string SingleInstanceMutexName = "KZ_DSH_Launcher_SingleInstance_Mutex";
    private const string ShowWindowEventName = "KZ_DSH_Launcher_ShowWindow_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private bool _coexisting;   // 与不同版本的已运行实例并存

    /// <summary>已在运行的实例是否与我是同一版本。找不到/判不准 → 按同版（保持单实例旧行为）。</summary>
    private static bool RunningInstanceIsSameVersion()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            string myExe = self.MainModule?.FileName ?? "";
            // 必须遍历全部实例：异版并存是本功能允许的场景，只查第一个会把
            // "先碰到异版实例" 误判成并存，导致两个同版实例同时写设置/日志/patch 文件
            foreach (var p in Process.GetProcessesByName("DSH-Launcher"))
            {
                using (p)
                {
                    if (p.Id == self.Id) continue;
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (string.IsNullOrEmpty(path)) continue;
                    if (OtherIsSameVersion(path, myExe)) return true;   // 任何一个同版即走唤出+退出
                }
            }
            return false;   // 所有其它实例都是异版 → 并存
        }
        catch { }
        return true;
    }

    /// <summary>同 exe 路径必然同版；不同路径则读对方 DLL 里编译进去的 AppVersion 字符串对比。</summary>
    private static bool OtherIsSameVersion(string otherExe, string myExe)
    {
        try
        {
            if (string.Equals(Path.GetFullPath(otherExe), Path.GetFullPath(myExe), StringComparison.OrdinalIgnoreCase))
                return true;
            string? dir = Path.GetDirectoryName(otherExe);
            if (dir is null) return true;
            string dll = Path.Combine(dir, "DSH-Launcher.dll");
            if (!File.Exists(dll)) return true;
            // AppVersion.Version 以 UTF-16 用户字符串编译进 DLL；
            // 版本形态含 v0.2.4 / v0.3.0 rc1 / v0.3.0-rc.1（预发布号可带点数字段，连字符或空格分隔）
            string text = System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(dll));
            var matches = System.Text.RegularExpressions.Regex.Matches(text, @"v\d+\.\d+\.\d+(?:[-\s](?:alpha|beta|rc)(?:\.\d+)?)?");
            bool any = false;
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                any = true;
                if (string.Equals(m.Value, AppVersion.Version, StringComparison.Ordinal)) return true;
            }
            // 对方有版本号但不含我的 → 不同版（并存）；一个版本号都读不出 → 判不准按同版
            return !any;
        }
        catch { return true; }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["--apply-launcher-update", var tag, var pid] && int.TryParse(pid, out var oldPid))
        {
            Shutdown(LauncherUpdateWorker.Apply(AppContext.BaseDirectory, tag, oldPid));
            return;
        }
        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // 已有实例在运行（可能正隐藏在系统托盘）：先比版本——
            // 版本相同 → 原逻辑（通知它显示自己，本实例退出）；版本不同 → 二者并存
            if (RunningInstanceIsSameVersion())
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(ShowWindowEventName);
                    ev.Set();
                }
                catch { }
                Shutdown();
                return;
            }
            _coexisting = true;
        }

        if (!_coexisting)
        {
            // 单实例权威实例：起后台线程监听“唤出主窗口”信号（并存实例不监听，共享事件归首实例）
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            var listener = new Thread(ShowWindowListenLoop) { IsBackground = true };
            listener.Start();
        }

        base.OnStartup(e);

        // 全局未处理异常兜底：记录到日志文件而不是静默崩溃（之前无任何 handler，
        // 主题切换等路径一旦抛异常就直接弹崩溃框且日志无痕迹）
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, ea) => { LogFatal(ea.Exception); ea.SetObserved(); };

        // F20 启动画面：先显示 Splash（无边框小窗），主窗口 Loaded 后延迟淡出关闭（最短展示 700ms 防闪烁）
        var splash = new SplashWindow();
        splash.Show();
        var main = new MainWindow();
        MainWindow = main;
        main.Loaded += (_, _) =>
        {
            Task.Delay(700).ContinueWith(_ =>
                splash.Dispatcher.BeginInvoke(new Action(splash.FadeOutAndClose)));
        };
        if (e.Args is ["--launcher-updated", var expected, var nonce] && expected == AppVersion.Version && Guid.TryParseExact(nonce, "N", out _))
        {
            main.ContentRendered += (_, _) => {
                try { using var ready = EventWaitHandle.OpenExisting(LauncherUpdateWorker.EventName(nonce)); ready.Set(); }
                catch (WaitHandleCannotBeOpenedException) { }
            };
        }
        main.Show();
    }

    private void App_DispatcherUnhandledException(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        LogFatal(e.Exception);
        e.Handled = true;   // 记录后不崩溃，保持启动器可用
        System.Windows.MessageBox.Show(
            "发生未处理异常，已写入日志：\n\n" + e.Exception.Message,
            "KZ的DSH Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void LogFatal(Exception ex)
    {
        try
        {
            string msg = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] !! [未处理异常] " + ex + "\n";
            string? log = null;
            try { var p = DshPaths.Locate(); if (p is not null) log = System.IO.Path.Combine(p.Root, "DSH-Launcher.log"); } catch { }
            log ??= System.IO.Path.Combine(AppContext.BaseDirectory, "DSH-Launcher-crash.log");
            System.IO.File.AppendAllText(log, msg, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    private void ShowWindowListenLoop()
    {
        while (true)
        {
            try { _showWindowEvent?.WaitOne(); }
            catch { break; }   // 事件已释放（应用退出中）→ 结束线程

            try
            {
                Dispatcher.Invoke(() =>
                {
                    if (MainWindow is K_launcher.MainWindow w)
                        w.ShowFromTray();
                });
            }
            catch { }   // 应用正在关闭时 Dispatcher 可能已不可用，忽略
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _showWindowEvent?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
