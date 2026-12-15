using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
// 与 WinForms 隐式 using 消歧：统一走 WPF 类型
using Border = System.Windows.Controls.Border;
using FontFamily = System.Windows.Media.FontFamily;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using Ellipse = System.Windows.Shapes.Ellipse;
using Orientation = System.Windows.Controls.Orientation;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Cursors = System.Windows.Input.Cursors;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Forms = System.Windows.Forms;

namespace K_launcher;

/// <summary>
/// 支持启动器外观与昼夜配色的托盘菜单。
/// 菜单定位与入场使用实际窗口尺寸。
/// </summary>
public partial class TrayMenuWindow : Window
{
    private readonly MainWindow? _main;
    private static readonly FontFamily RoundFont = new("幼圆, Microsoft YaHei UI");

    public TrayMenuWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        BuildItems();
        Loaded += OnLoaded;
    }

    private void BuildItems()
    {
        AddItem("❀", "显示启动器", "#F472B6", () => { PlayClose(); _main?.ShowFromTray(); });
        AddItem("🌐", "打开 WebUI", "#60A5FA", () => { PlayClose(); _main?.OpenWebOrStart(); });
        AddSeparator();
        ItemsHost.Children.Add(new TextBlock
        {
            Text = "悬浮窗模式", FontSize = 10, Margin = new Thickness(12, 2, 0, 4),
            Foreground = MenuBrush(_ink?.Muted ?? "#9AA0B4"), FontFamily = MenuFont
        });
        int current = _main?.CurrentOrbMode ?? 0;
        (string Label, int Mode)[] modes = [("仅隐藏启动器时显示", 0), ("与启动器并存", 1), ("关闭悬浮窗", 2)];
        foreach (var (label, mode) in modes)
            AddItem("", label, "#C7A6FF", () => { _main?.SetOrbMode(mode); PlayClose(); }, selected: current == mode);
        AddSeparator();
        AddItem("◼", "停止 DSH Web 进程", "#F87171", () => { PlayClose(); if (_main != null) _ = _main.StopWebProcessAsync(); }, dangerous: true);
        AddItem("✕", "关闭启动器", "#F87171", () => { PlayClose(); _main?.ExitApplication(); }, dangerous: true);
    }

    private static readonly FontFamily EditionFont = new("Microsoft YaHei UI, Segoe UI");
    private FontFamily MenuFont => _design is null ? RoundFont : EditionFont;

    private void AddSeparator()
    {
        if (_design is not null) ItemsHost.Children.Add(ThemedSeparator());
        else ItemsHost.Children.Add(new Border { Height = 1, Margin = new Thickness(8, 4, 8, 4), Background = MenuBrush("#22FFFFFF") });
    }

    private void AddItem(string icon, string text, string iconColor, Action action, bool dangerous = false, bool? selected = null)
    {
        var idle = selected == true && _ink is not null ? MenuColor(_ink.Selected) : Colors.Transparent;
        var hover = MenuColor(_ink is null ? "#228B5CF6" : dangerous ? _ink.DangerHover : _ink.Hover);
        var row = new Border
        {
            CornerRadius = _design?.Row ?? new CornerRadius(10), Padding = new Thickness(10, 6, 12, 6),
            Margin = new Thickness(0, 1, 0, 1), Background = new SolidColorBrush(idle),
            Cursor = Cursors.Hand, Focusable = true, SnapsToDevicePixels = true
        };
        var focusStroke = MenuBrush(_ink is null ? "#B790FF" : dangerous ? _ink.Danger : _ink.Accent);
        if (_design is not null)
        {
            row.BorderThickness = new Thickness(1);
            row.Padding = new Thickness(9, 5, 11, 5);
        }
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (selected is bool active)
        {
            if (_design is not null) content.Children.Add(ModeMark(active));
            else content.Children.Add(new Ellipse
            {
                Width = 8, Height = 8, Margin = new Thickness(2, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = MenuBrush(active ? "#F472B6" : "#33FFFFFF")
            });
        }
        else content.Children.Add(new TextBlock
        {
            Text = icon, FontSize = 13, FontFamily = new FontFamily("Segoe UI Symbol, Microsoft YaHei UI"),
            Foreground = MenuBrush(_ink is null ? iconColor : dangerous ? _ink.Danger : _ink.Accent),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 8, 0)
        });
        content.Children.Add(new TextBlock
        {
            Text = text, FontSize = 13, FontFamily = MenuFont, VerticalAlignment = VerticalAlignment.Center,
            Foreground = MenuBrush(_ink is null ? "#EAEAF2" : dangerous ? _ink.Danger : _ink.Text),
            FontWeight = selected == true && _design is not null ? FontWeights.SemiBold : FontWeights.Normal
        });
        row.Child = content;
        System.Windows.Automation.AutomationProperties.SetName(row, text);
        void RefreshHighlight()
        {
            bool highlighted = row.IsMouseOver || row.IsKeyboardFocused;
            row.BorderBrush = row.IsKeyboardFocused ? focusStroke : null;
            AnimateBg(row, highlighted ? hover : idle);
            AnimateX(row, highlighted ? (_design is null ? 3 : 1) : 0);
        }
        row.MouseEnter += (_, _) => RefreshHighlight();
        row.MouseLeave += (_, _) => RefreshHighlight();
        row.GotKeyboardFocus += (_, _) => RefreshHighlight();
        row.LostKeyboardFocus += (_, _) => RefreshHighlight();
        row.MouseLeftButtonDown += (_, _) => AnimateScale(row, 0.96, 70);
        row.MouseLeftButtonUp += (_, _) => { if (_closing) return; AnimateScale(row, 1.0, 160); action(); };
        row.KeyDown += (_, e) =>
        {
            if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space)
            {
                e.Handled = true;
                if (!_closing && !e.IsRepeat) action();
            }
        };
        ItemsHost.Children.Add(row);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        PlayClose();
    }

    private static void AnimateBg(Border row, Color to)
    {
        if (row.Background is not SolidColorBrush b || b.IsFrozen) { b = new SolidColorBrush(Colors.Transparent); row.Background = b; }
        b.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(120)));
    }
    private static void AnimateX(Border row, double to)
    {
        if (row.RenderTransform is not TranslateTransform t) { t = new TranslateTransform(); row.RenderTransform = t; }
        t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(140))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    private static void AnimateScale(Border row, double to, int ms)
    {
        if (row.RenderTransform is not ScaleTransform s) { s = new ScaleTransform(); row.RenderTransform = s; row.RenderTransformOrigin = new Point(0.5, 0.5); }
        s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));
        s.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));
    }

    // ---- 定位 + 入场 ----

    /// <summary>在光标处弹出菜单。
    /// 设计：Show() 后窗口才有真实 HwndSource/DPI/ActualSize——Show 前的任何 DPI 换算、
    /// Measure/DesiredSize 估算都不可靠（实证：Show 前 HwndSource 为 null、Measure 不产生 DesiredSize）。
    /// 正确做法是利用本窗口已有的淡入动画作掩护：Card 从 Opacity=0 淡入 160ms，
    /// 在 Loaded（布局完成、首帧渲染前）用真实值一次定位到位，全程不可见。</summary>
    public void ShowAtCursor()
    {
        Loaded += PositionAtCursor;
        Show();
    }

    private void PositionAtCursor(object? sender, RoutedEventArgs e)
    {
        Loaded -= PositionAtCursor;
        // 光标物理像素 → 本窗口 DIP 空间：Show 后 CompositionTarget.M11 就是真实设备变换（含 DPI）
        var src = System.Windows.Interop.HwndSource.FromVisual(this);
        double dpi = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        if (dpi <= 0) dpi = 1.0;
        var pos = Forms.Cursor.Position;   // 物理像素
        double left = pos.X / dpi - ActualWidth - 8;
        double top = pos.Y / dpi - ActualHeight - 8;
        var wa = SystemParameters.WorkArea;   // DIP 单位
        if (left < wa.Left + 4) left = wa.Left + 4;
        if (top < wa.Top + 4) top = wa.Top + 4;
        if (left + ActualWidth > wa.Right - 4) left = wa.Right - ActualWidth - 4;   // 防出屏
        if (top + ActualHeight > wa.Bottom - 4) top = wa.Bottom - ActualHeight - 4;
        Left = left; Top = top;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // 入场：淡入 + 上移 + 弹性放大
        var st = new ScaleTransform(0.94, 0.94);
        Card.RenderTransformOrigin = new Point(0.5, 1.0);
        Card.RenderTransform = st;
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        var ease = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(240);
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, dur) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, dur) { EasingFunction = ease });
        Activate();
    }

    private bool _closing;   // Deactivated 与菜单项点击可先后触发 PlayClose——二次 Close 已关闭窗口会抛异常

    private void PlayClose()
    {
        if (_closing) return;
        _closing = true;
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(Card.Opacity, 0, TimeSpan.FromMilliseconds(120)));
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(130) };
        t.Tick += (_, _) => { t.Stop(); Close(); };
        t.Start();
    }

    private void Window_Deactivated(object? sender, EventArgs e) => PlayClose();
}
