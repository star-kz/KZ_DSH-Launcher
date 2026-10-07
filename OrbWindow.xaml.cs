using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
// 消歧：UseWindowsForms 隐式全局 using 与 WPF 类型撞名
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace K_launcher;

/// <summary>
/// 悬浮球：主窗隐藏到托盘时显示在屏幕角落的小球。
/// 当前视觉：粉色圆环 + 白色填充，正中间写会话状态文字（贴图/动效后续任务补充）。
/// 交互：左键按住拖动位置（位置/大小持久化到 LauncherSettings）；
/// 右键弹出面板：大小滑条、隐藏悬浮球、打开启动器。
/// </summary>
public partial class OrbWindow : Window
{
    /// <summary>球体周围留给光晕的透明边距（窗口比球大两圈它，防止 DropShadow 被矩形边界截断）。</summary>
    public const double GlowPad = 16;

    private readonly LauncherSettings _settings;

    /// <summary>点「打开启动器」。</summary>
    public event EventHandler? OpenLauncherRequested;
    /// <summary>点「隐藏悬浮球」（主窗负责把 OrbEnabled 置 false 并保存）。</summary>
    public event EventHandler? HideRequested;

    private readonly DispatcherTimer _saveDebounce;

    // ---- Win32：圆形热区穿透用 ----
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out WinPoint pt);
    [StructLayout(LayoutKind.Sequential)] private struct WinPoint { public int X; public int Y; }
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;

    /// <summary>
    /// 圆形碰撞箱：球外（光晕 padding 区）的点击返回 HTTRANSPARENT 直接穿透给下层窗口，
    /// 不算点到悬浮球；球内才走正常 WPF 命中。坐标经 PointFromScreen 做 物理像素→DIP 换算。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource src)
            src.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST)
        {
            // lParam 低 16 位=X, 高 16 位=Y（有符号，物理像素）
            int sx = (short)(lParam.ToInt64() & 0xFFFF);
            int sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            var pt = PointFromScreen(new System.Windows.Point(sx, sy));   // 窗口本地 DIP
            double cx = Width / 2, cy = Height / 2;
            double r = (Width - GlowPad * 2) / 2 + 3;                     // 球半径 + 3px 余量(含描边)
            double dx = pt.X - cx, dy = pt.Y - cy;
            if (dx * dx + dy * dy > r * r)
            {
                handled = true;
                return new IntPtr(HTTRANSPARENT);
            }
        }
        return IntPtr.Zero;
    }

    public OrbWindow(LauncherSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        // 先建防抖定时器：InitializeComponent 里的初值和下面的 SizeSlider.Value 赋值都可能
        // 触发 ValueChanged（上次保存过非默认大小时必触发），晚了就是 NullReferenceException
        _saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveDebounce.Tick += (_, _) => { _saveDebounce.Stop(); SaveGeometry(); };

        InitializeComponent();

        double size = _settings.OrbSize;
        if (size is < 40 or > 160) size = 64;
        Width = Height = size + GlowPad * 2;   // 窗口 = 球 + 光晕边距
        SizeSlider.Value = size;
        RestorePosition();
    }

    /// <summary>恢复上次位置；没有记录则贴屏幕右下角（工作区，避开任务栏）。</summary>
    private void RestorePosition()
    {
        if (_settings.OrbX >= 0 && _settings.OrbY >= 0)
        {
            Left = _settings.OrbX;
            Top = _settings.OrbY;
            return;
        }
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - Width - 12;
        Top = wa.Bottom - Height - 12;
    }

    private void SaveGeometry()
    {
        try
        {
            _settings.OrbX = Left;
            _settings.OrbY = Top;
            _settings.OrbSize = Width;
            _settings.Save();
        }
        catch { }
    }

    /// <summary>更新球中间的状态文字（颜色随状态）。UI 线程调用。</summary>
    public void SetState(string text, string colorHex)
    {
        StateText.Text = text;
        try { StateText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex)); }
        catch { }
    }

    // ---- 左键拖动（按下后移动即拖动，松开保存位置） ----
    // 关键：坐标一律用 e.GetPosition(null)（屏幕 DIP 坐标，与窗口当前位置无关）。
    // 之前的 PointToScreen 返回的是设备像素，而 Left/Top 是 WPF 逻辑像素(DIP)——
    // 高 DPI（如 150% 缩放）下两者差 1.5 倍，导致球被甩到别处。
    private void Ball_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 双击 = 打开启动器（Ellipse 是 Shape 不是 Control，无 MouseDoubleClick 事件，用 ClickCount 判定）
        if (e.ClickCount == 2)
        {
            OpenLauncherRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        // 拖动 = DragMove() 系统原生移动：DPI/多屏/缩放全部天然正确，
        // 它在鼠标松开时返回，返回后即拖动结束，直接保存位置。
        try { DragMove(); } catch { /* 非按下态等极端情况 */ }
        SaveGeometry();
    }

    private void Ball_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        SaveGeometry();
    }

    // ---- 右键面板 ----
    private void Ball_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        MenuPopup.IsOpen = true;
    }

    private void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double size = SizeSlider.Value;                 // 滑条值 = 球的直径
        Width = Height = size + GlowPad * 2;            // 窗口 = 球 + 光晕边距
        _saveDebounce.Stop();   // 拖动滑条期间防抖保存
        _saveDebounce.Start();
    }

    private void HideBallButton_Click(object sender, RoutedEventArgs e)
    {
        MenuPopup.IsOpen = false;
        HideRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OpenLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        MenuPopup.IsOpen = false;
        OpenLauncherRequested?.Invoke(this, EventArgs.Empty);
    }
}
