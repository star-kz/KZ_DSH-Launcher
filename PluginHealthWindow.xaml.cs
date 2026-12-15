using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
// 消歧：UseWindowsForms 带来的隐式全局 using(System.Drawing/System.Windows.Forms) 与 WPF 类型撞名
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Clipboard = System.Windows.Clipboard;

namespace K_launcher;

/// <summary>
/// F4「插件体检」窗口：非模态展示 PluginHealthService.CheckAsync 的结果。
/// 打开即自动体检；期间显示"体检中…"占位，不阻塞窗口交互。
/// 用法：<code>new PluginHealthWindow(paths).Show();</code>
/// </summary>
public partial class PluginHealthWindow : Window
{
    private readonly DshPaths _paths;
    private readonly ObservableCollection<HealthRow> _rows = new();
    private readonly DispatcherTimer _copiedTimer;
    private CancellationTokenSource? _cts;
    private string _dshVersion = "未知";
    private bool _night = true;   // 当前主题：true=深色（默认），false=浅色

    public PluginHealthWindow(DshPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        InitializeComponent();
        ItemsHost.ItemsSource = _rows;

        // "已复制"提示 3 秒后自动消失
        _copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _copiedTimer.Tick += (_, _) => { _copiedTimer.Stop(); StatusText.Text = ""; };

        Loaded += async (_, _) => await RunCheckAsync();
        Closed += (_, _) => { try { _cts?.Cancel(); } catch { } };
    }

    /// <summary>
    /// 随主窗昼夜主题切换配色：night=true 深色（默认现状），false 浅色（白底/深字/浅色边框，
    /// 色值对齐 MainWindow.ApplyUiTheme 的昼间风格）。只改写 Window.Resources 画刷的 Color +
    /// 状态点配色；幂等，可重复调用（需在 UI 线程调用）。
    /// </summary>
    public void ApplyTheme(bool night)
    {
        _night = night;

        SetBrushColor("BgBrush", night ? "#FF0F0F1E" : "#FFECEAF8");
        SetBrushColor("CardBrush", night ? "#14FFFFFF" : "#10000000");
        SetBrushColor("AccentBrush", night ? "#FF8B5CF6" : "#FF7C3AED");
        SetBrushColor("AccentHoverBrush", night ? "#FF9D71F7" : "#FF8B5CF6");
        SetBrushColor("TextBrush", night ? "#FFE6E6F0" : "#FF1C1C28");
        SetBrushColor("DimBrush", night ? "#FF9AA0B4" : "#FF66667A");
        SetBrushColor("OverlayBrush", night ? "#CC0F0F1E" : "#CCECEAF8");
        SetBrushColor("GhostBorderBrush", night ? "#668B5CF6" : "#667C3AED");
        SetBrushColor("GhostHoverBrush", night ? "#228B5CF6" : "#227C3AED");

        // 已有行的状态色点/状态文字也跟随主题（HealthRow 无 INPC，Refresh 重建容器重读属性）
        foreach (HealthRow row in _rows)
        {
            row.DotBrush = MakeBrush(DotColor(row.Status));
            bool exempted = row.Status == PluginHealthService.StatusExempted;
            row.StatusMainBrush = MakeBrush(DotColor(exempted ? PluginHealthService.StatusIncompatible : row.Status));
            row.StatusExtraBrush = MakeBrush(DotColor(PluginHealthService.StatusOk));
        }
        ItemsHost.Items.Refresh();
    }

    private void SetBrushColor(string key, string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        if (Resources[key] is not SolidColorBrush b)
        {
            Resources[key] = new SolidColorBrush(c);
            return;
        }
        if (b.IsFrozen)
            Resources[key] = new SolidColorBrush(c);   // 画刷被冻结时整只替换；DynamicResource 引用自动跟随新实例
        else
            b.Color = c;
    }

    /// <summary>列表行视图模型：画刷/文本在 UI 线程预算好，绑定层零转换器（除布尔显隐与勾选）。</summary>
    private sealed class HealthRow : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public string Name { get; set; } = "";
        public string VersionText { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Status { get; set; } = "";
        public Brush DotBrush { get; set; } = Brushes.Gray;
        public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
        /// <summary>可勾选处理：残留（可清理）/不兼容/损坏（可修复）。</summary>
        public bool IsActionable { get; set; }
        /// <summary>状态主文字（豁免条目显示"不兼容"红字部分）。</summary>
        public string StatusMain { get; set; } = "";
        /// <summary>状态附加文字（豁免条目显示"已豁免"绿字；其它为 null 不显示）。</summary>
        public string? StatusExtra { get; set; }
        public Brush StatusMainBrush { get; set; } = Brushes.Gray;
        public Brush StatusExtraBrush { get; set; } = Brushes.Gray;
        public bool HasStatusExtra => StatusExtra is not null;
        /// <summary>原始体检数据（清理/修复操作用）。</summary>
        public PluginHealthService.PluginHealth? Source { get; set; }
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    private async void RecheckButton_Click(object sender, RoutedEventArgs e) => await RunCheckAsync();

    private async Task RunCheckAsync()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        RecheckButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        _rows.Clear();
        SummaryText.Text = "体检中…";
        StatusText.Text = "";
        LoadingOverlay.Visibility = Visibility.Visible;

        // Progress<T> 在 UI 线程创建，回报自动封送回 UI
        var progress = new Progress<string>(msg => { if (!ct.IsCancellationRequested) StatusText.Text = msg; });
        try
        {
            List<PluginHealthService.PluginHealth> list =
                await PluginHealthService.CheckAsync(_paths, progress, ct);
            if (ct.IsCancellationRequested) return;

            try { _dshVersion = _paths.GetInstalledVersion() ?? "未知"; }
            catch { _dshVersion = "未知"; }

            // 严重的排前面：损坏 > 不兼容 > 残留 > 可更新 > 已禁用 > 正常
            foreach (PluginHealthService.PluginHealth h in list
                .OrderBy(h => SeverityRank(h.Status))
                .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
            {
                _rows.Add(ToRow(h));
            }
            SummaryText.Text = BuildSummary(list);
            StatusText.Text = "";
        }
        catch (OperationCanceledException)
        {
            // 被"重新体检"或关窗取消，静默
        }
        catch (Exception ex)
        {
            SummaryText.Text = "体检失败: " + ex.Message;
        }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            RecheckButton.IsEnabled = true;
            CopyButton.IsEnabled = true;
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            StatusText.Text = "没有可复制的体检结果";
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("==== 插件体检报告 ====");
        sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("DSH 版本: " + _dshVersion);
        sb.AppendLine(SummaryText.Text);
        sb.AppendLine();
        foreach (HealthRow row in _rows)
        {
            sb.Append('[').Append(row.Status).Append("] ")
              .Append(row.Name).Append("  ").Append(row.VersionText);
            if (row.HasDetail) sb.Append("  — ").Append(row.Detail);
            sb.AppendLine();
        }

        try
        {
            Clipboard.SetText(sb.ToString());
            StatusText.Text = "已复制 ✓（报告已写入剪贴板）";
            _copiedTimer.Stop();
            _copiedTimer.Start();
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败: " + ex.Message;
        }
    }

    /// <summary>全选/全不选可处理条目（残留/不兼容/损坏）。</summary>
    private void SelectActionableButton_Click(object sender, RoutedEventArgs e)
    {
        var actionable = _rows.Where(r => r.IsActionable).ToList();
        if (actionable.Count == 0) { StatusText.Text = "没有可处理的条目（残留/不兼容/损坏）。"; return; }
        bool allSelected = actionable.All(r => r.IsSelected);
        foreach (HealthRow r in actionable) r.IsSelected = !allSelected;
        StatusText.Text = allSelected ? "已全部取消勾选。" : "已选中 " + actionable.Count + " 个可处理条目。";
    }

    /// <summary>清理勾选的残留目录：移入系统回收站（可还原），完成后重新体检。</summary>
    private async void CleanButton_Click(object sender, RoutedEventArgs e)
    {
        var targets = _rows.Where(r => r.IsSelected && r.Status == PluginHealthService.StatusOrphan && r.Source?.TargetDir is not null).ToList();
        if (targets.Count == 0) { StatusText.Text = "未勾选任何「残留」条目（勾选用行首复选框）。"; return; }
        var confirm = System.Windows.MessageBox.Show(
            "将把以下 " + targets.Count + " 个残留目录移入回收站：\n\n" + string.Join("\n", targets.Select(t => "  " + t.Name)) + "\n\n确定继续？",
            "清理残留", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SetActionBusy(true, "正在清理残留…");
        try
        {
            int ok = 0;
            var fails = new List<string>();
            foreach (HealthRow row in targets)
            {
                string dirKey = row.Source!.TargetDir!;
                string? err = await Task.Run(() => PluginHealthService.CleanOrphan(_paths, dirKey));
                if (err is null) ok++; else fails.Add(row.Name + ": " + err);
            }
            StatusText.Text = "清理完成：" + ok + " 个已移入回收站" + (fails.Count > 0 ? "，" + fails.Count + " 个失败" : "") + "。";
            if (fails.Count > 0)
                System.Windows.MessageBox.Show("以下条目清理失败：\n" + string.Join("\n", fails), "清理残留", MessageBoxButton.OK, MessageBoxImage.Warning);
            await RunCheckAsync();
        }
        finally { SetActionBusy(false, null); }
    }

    /// <summary>修复勾选条目：不兼容→豁免；损坏→重装；其余（含体检正常的）→尝试性断链修复（没事不动）。逐条日志弹窗展示。</summary>
    private async void RepairButton_Click(object sender, RoutedEventArgs e)
    {
        var targets = _rows.Where(r => r.IsSelected && r.Status != PluginHealthService.StatusOrphan).ToList();
        if (targets.Count == 0) { StatusText.Text = "未勾选任何插件条目（勾选用行首复选框）。"; return; }
        var confirm = System.Windows.MessageBox.Show(
            "将对 " + targets.Count + " 个条目尝试修复：\n" +
            "  不兼容/已豁免 → 授予版本豁免（重启 web 后生效）\n" +
            "  损坏 → 重新安装\n" +
            "  其余（含体检正常的）→ 尝试性断链修复：\n" +
            "    导入冒烟确诊才动、没事绝不修改、失败自动回滚\n\n确定继续？",
            "修复选中问题", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SetActionBusy(true, "正在修复…");
        try
        {
            var log = new StringBuilder();
            foreach (HealthRow row in targets)
            {
                StatusText.Text = "正在修复 " + row.Name + " …";
                string stepLog = await PluginHealthService.RepairAsync(_paths, row.Source!, _cts?.Token ?? CancellationToken.None);
                log.Append('[').Append(row.Name).AppendLine("]").AppendLine(stepLog.TrimEnd()).AppendLine();
            }
            StatusText.Text = "修复流程结束（豁免需重启 web 后生效）。";
            System.Windows.MessageBox.Show(log.ToString(), "修复结果", MessageBoxButton.OK, MessageBoxImage.Information);
            await RunCheckAsync();
        }
        finally { SetActionBusy(false, null); }
    }

    /// <summary>操作期间禁用所有按钮并显示遮罩（文案换成当前操作）。</summary>
    private void SetActionBusy(bool busy, string? status)
    {
        RecheckButton.IsEnabled = !busy;
        CopyButton.IsEnabled = !busy;
        SelectActionableButton.IsEnabled = !busy;
        CleanButton.IsEnabled = !busy;
        RepairButton.IsEnabled = !busy;
        LoadingText.Text = busy ? (status ?? "处理中…") : "体检中…";
        LoadingOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private static int SeverityRank(string status) => status switch
    {
        PluginHealthService.StatusBroken => 0,
        PluginHealthService.StatusIncompatible => 1,
        PluginHealthService.StatusExempted => 2,
        PluginHealthService.StatusOrphan => 3,
        PluginHealthService.StatusUpdate => 4,
        PluginHealthService.StatusDisabled => 5,
        _ => 6,
    };

    private HealthRow ToRow(PluginHealthService.PluginHealth h)
    {
        bool exempted = h.Status == PluginHealthService.StatusExempted;
        return new HealthRow
        {
            Name = h.Name,
            Status = h.Status,
            Detail = h.Detail,
            VersionText = h.Latest is null ? h.Installed : h.Installed + "  →  " + h.Latest,
            DotBrush = MakeBrush(DotColor(h.Status)),
            IsActionable = PluginHealthService.IsActionable(h),
            Source = h,
            // 豁免条目：红"不兼容" + 绿"已豁免" 双色显示（与完全正常/纯不兼容区分）
            StatusMain = exempted ? PluginHealthService.StatusIncompatible : h.Status,
            StatusExtra = exempted ? "已豁免" : null,
            StatusMainBrush = MakeBrush(DotColor(exempted ? PluginHealthService.StatusIncompatible : h.Status)),
            StatusExtraBrush = MakeBrush(DotColor(PluginHealthService.StatusOk)),
        };
    }

    private string DotColor(string status) => status switch
    {
        PluginHealthService.StatusOk => _night ? "#34D399" : "#16A34A",
        PluginHealthService.StatusUpdate => _night ? "#60A5FA" : "#2563EB",
        PluginHealthService.StatusIncompatible => _night ? "#F87171" : "#DC2626",
        PluginHealthService.StatusExempted => _night ? "#A3E635" : "#65A30D",
        PluginHealthService.StatusBroken => _night ? "#EF4444" : "#B91C1C",
        PluginHealthService.StatusDisabled => "#6B7280",
        PluginHealthService.StatusOrphan => _night ? "#FBBF24" : "#D97706",
        _ => "#6B7280",
    };

    private static Brush MakeBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static string BuildSummary(IReadOnlyList<PluginHealthService.PluginHealth> list)
    {
        int ok = 0, upd = 0, inc = 0, exe = 0, brk = 0, dis = 0, orp = 0;
        foreach (PluginHealthService.PluginHealth h in list)
        {
            if (h.Status == PluginHealthService.StatusOk) ok++;
            else if (h.Status == PluginHealthService.StatusUpdate) upd++;
            else if (h.Status == PluginHealthService.StatusIncompatible) inc++;
            else if (h.Status == PluginHealthService.StatusExempted) exe++;
            else if (h.Status == PluginHealthService.StatusBroken) brk++;
            else if (h.Status == PluginHealthService.StatusDisabled) dis++;
            else if (h.Status == PluginHealthService.StatusOrphan) orp++;
        }
        return "共 " + list.Count + " 个 ｜ 正常 " + ok + " ｜ 可更新 " + upd +
               " ｜ 不兼容 " + inc + " ｜ 已豁免 " + exe + " ｜ 损坏 " + brk + " ｜ 已禁用 " + dis + " ｜ 残留 " + orp;
    }
}
