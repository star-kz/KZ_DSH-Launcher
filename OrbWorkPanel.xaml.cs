using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
// 消歧：UseWindowsForms 隐式全局 using 与 WPF 类型撞名
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;

namespace K_launcher;

/// <summary>
/// 悬停悬浮球时向下展开的工作列表面板：列出每个正在进行的工作会话（只读，不可点击）。
/// 入场：向下弹簧滑入 + 淡入；画风与悬浮球/启动器一致（深色半透明卡片 + 粉描边 + 圆角）。
/// </summary>
public partial class OrbWorkPanel : Window
{
    private readonly IReadOnlyList<string> _names;
    /// <summary>悬停管理（悬浮球据此判断鼠标是否在面板上）。</summary>
    public event EventHandler? HoverEnter;
    public event EventHandler? HoverLeave;

    public OrbWorkPanel(IReadOnlyList<string> names)
    {
        _names = names;
        InitializeComponent();
        BuildRows();
        Loaded += OnLoaded;
    }

    private void BuildRows()
    {
        var font = new FontFamily("幼圆, Microsoft YaHei UI");
        var title = new System.Windows.Controls.TextBlock
        {
            Text = "进行中的工作", FontSize = 11, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0x72, 0xB6)),
            Margin = new Thickness(2, 0, 0, 8), FontFamily = font
        };
        ListHost.Children.Add(title);

        foreach (string name in _names)
        {
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(2, 3, 2, 3) };
            // 小转点（工作指示）
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };
            dot.Fill = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
            row.Children.Add(dot);
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = name, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xF0)),
                FontFamily = font, VerticalAlignment = System.Windows.VerticalAlignment.Center
            });
            ListHost.Children.Add(row);
        }
    }

    /// <summary>在球的下方显示（left/top 为球窗口左上）。</summary>
    public void ShowAt(double orbLeft, double orbBottom)
    {
        var (l, t) = ClampToWorkArea(orbLeft, orbBottom);
        Left = l;
        Top = t;
        Show();
    }

    /// <summary>跟随悬浮球：拖动时实时重新定位到球下方。</summary>
    public void FollowOrb(double orbLeft, double orbBottom)
    {
        var (l, t) = ClampToWorkArea(orbLeft, orbBottom);
        Left = l;
        Top = t;
    }

    /// <summary>工作区钳制：球拖到屏幕右/下边缘时，面板整体出屏不可读——收回到可见范围内。</summary>
    private (double L, double T) ClampToWorkArea(double left, double top)
    {
        var wa = SystemParameters.WorkArea;
        double w = double.IsNaN(Width) ? (MinWidth > 0 ? MinWidth : 260) : Width;
        double h = double.IsNaN(Height) ? 200 : Height;
        if (left + w > wa.Right - 4) left = wa.Right - w - 4;
        if (left < wa.Left + 4) left = wa.Left + 4;
        if (top + h > wa.Bottom - 4) top = wa.Bottom - h - 4;
        if (top < wa.Top + 4) top = wa.Top + 4;
        return (left, top);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // 水平居中于球（若调用方给了球心更合适，此处用 Left 已定）
        // 入场：向下弹簧滑入 + 淡入
        var tt = new TranslateTransform(0, -10);
        Card.RenderTransform = tt;
        Card.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        tt.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-10, 0, new Duration(TimeSpan.FromMilliseconds(320)))
            { EasingFunction = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut } });
    }

    private void Window_MouseEnter(object? sender, System.Windows.Input.MouseEventArgs e) => HoverEnter?.Invoke(this, EventArgs.Empty);
    private void Window_MouseLeave(object? sender, System.Windows.Input.MouseEventArgs e) => HoverLeave?.Invoke(this, EventArgs.Empty);

    /// <summary>快速淡出关闭。</summary>
    public void CloseIt()
    {
        try
        {
            Card.BeginAnimation(OpacityProperty,
                new DoubleAnimation(Card.Opacity, 0, new Duration(TimeSpan.FromMilliseconds(140))));
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            t.Tick += (_, _) => { t.Stop(); Close(); };
            t.Start();
        }
        catch { Close(); }
    }
}
