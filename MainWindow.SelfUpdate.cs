using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using MessageBox = System.Windows.MessageBox;

namespace K_launcher;

public partial class MainWindow
{
    private async Task CheckLauncherUpdateAsync()
    {
        // Check only when launched from the installed root, outside an update transaction.
        if (_paths is null || !string.Equals(Path.TrimEndingDirectorySeparator(_paths.Root), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)) return;
        if (Environment.GetCommandLineArgs().Skip(1).Any(x => x.StartsWith("--launcher-", StringComparison.Ordinal))) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KZ-DSH-Launcher/" + AppVersion.Version[1..]);
        var updater = LauncherUpdate.Github(http);
        bool busySet = false;
        try
        {
            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var offer = await updater.CheckAsync(AppVersion.Version, check.Token);
            if (offer is null || _reallyExit || _busy) return;
            string notice = _webRunning ? "\n更新将停止当前启动器托管的 Web 服务，请先保存进行中的工作。" : "";
            if (MessageBox.Show(this, $"当前启动器 {AppVersion.Version}，可更新至 {offer.Version}。\n\n{offer.Notes}{notice}\n\n现在下载并重启启动器吗？", "启动器更新", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
            if (_busy || _reallyExit) return;
            SetBusy(true); busySet = true;
            var progress = new Progress<int>(p => { if (p % 10 == 0) Append($"启动器下载 {p}%\n"); });
            var ct = BeginOp("下载启动器 " + offer.Version);
            string stage;
            try { stage = await updater.StageAsync(offer, _paths.Root, progress, ct); }
            finally { EndOp(ct.IsCancellationRequested); }
            if (_reallyExit || ct.IsCancellationRequested) return;
            if (_webRunning) await StopWebProcessAsync();
            LauncherUpdateWorker.Start(Path.Combine(stage,"DSH-Launcher.exe"), "--apply-launcher-update",offer.Version,Environment.ProcessId.ToString()).Dispose();
            ExitApplication();
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception e) { Append("[启动器更新] " + e.Message + "\n"); }
        finally { if (busySet && !_reallyExit) SetBusy(false); }
    }
}
