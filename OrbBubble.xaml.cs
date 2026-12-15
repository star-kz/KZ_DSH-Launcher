using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
// 消歧：UseWindowsForms 隐式全局 using 与 WPF 类型撞名
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;

namespace K_launcher;

/// <summary>
/// 悬浮球对话气泡：灵动可爱、圆润字体、风格随情绪微调。
/// 播放时长 = 一次行动时长(5.4s)，播完即删，不自动填补。
/// 动效：错误=上下抖动；思考=省略号按正弦波上下起伏。
/// </summary>
public partial class OrbBubble : Window
{
    private readonly SessionMonitorService.BubbleKind _kind;
    private readonly string _text;
    private readonly OrbWindow _orb;
    private readonly bool _persistent;
    private Action? _onClosed;
    private DispatcherTimer? _lifeTimer;

    public OrbBubble(SessionMonitorService.BubbleKind kind, string text, OrbWindow orb, bool persistent = false)
    {
        _kind = kind; _text = text; _orb = orb; _persistent = persistent;
        InitializeComponent();
        BuildContent();
        Loaded += OnLoaded;
    }

    public void ShowAndAutoClose(Action onClosed)
    {
        _onClosed = onClosed;
        Show();
    }

    private void BuildContent()
    {
        var font = new FontFamily("幼圆, Microsoft YaHei UI");
        // 情绪配色：准备好=粉 / 错误=红 / 思考=紫
        var (bg, accent) = _kind switch
        {
            SessionMonitorService.BubbleKind.Error => (Color.FromRgb(0x2A, 0x14, 0x14), Color.FromRgb(0xF8, 0x71, 0x71)),
            SessionMonitorService.BubbleKind.Thinking => (Color.FromRgb(0x1A, 0x14, 0x2A), Color.FromRgb(0xA7, 0x8B, 0xFA)),
            _ => (Color.FromRgb(0x2A, 0x14, 0x20), Color.FromRgb(0xF4, 0x72, 0xB6)),
        };
        Card.Background = new SolidColorBrush(Color.FromArgb(0xF2, bg.R, bg.G, bg.B));
        Card.BorderBrush = new SolidColorBrush(accent);
        // 小尾巴与卡片同底色同描边，视觉上连成一体
        Tail.Background = new SolidColorBrush(Color.FromArgb(0xF2, bg.R, bg.G, bg.B));
        Tail.BorderBrush = new SolidColorBrush(accent);
        Tail.BorderThickness = new Thickness(0, 0, 1.5, 1.5);

        // 逐字排开（思考态的省略号要逐个做正弦波）
        for (int i = 0; i < _text.Length; i++)
        {
            string ch = _text[i].ToString();
            var tb = new System.Windows.Controls.TextBlock
            {
                Text = ch,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                FontFamily = font,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF8)),
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };
            // 思考态：省略号(./。)逐字正弦波上下起伏
            if (_kind == SessionMonitorService.BubbleKind.Thinking && (ch == "." || ch == "。" || ch == "…"))
            {
                var tt = new TranslateTransform();
                tb.RenderTransform = tt;
                var anim = new DoubleAnimation(0, -4, TimeSpan.FromMilliseconds(600))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                    BeginTime = TimeSpan.FromMilliseconds(i * 120)   // 相位错开 → 波浪
                };
                tt.BeginAnimation(TranslateTransform.YProperty, anim);
            }
            MsgHost.Children.Add(tb);
        }

        // 错误态：整个气泡上下抖动
        if (_kind == SessionMonitorService.BubbleKind.Error)
        {
            var tt = new TranslateTransform();
            Card.RenderTransform = tt;
            var shake = new DoubleAnimation(0, -4, TimeSpan.FromMilliseconds(180))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            tt.BeginAnimation(TranslateTransform.YProperty, shake);
        }
    }

    /// <summary>跟随悬浮球：气泡定位到球的右上角（尾巴指向球）。拖动球时实时调用。</summary>
    public void FollowOrb()
    {
        // 气泡左下角（尾巴）对着球的右上部
        double left = _orb.Left + _orb.Width * 0.60;
        double top = _orb.Top - ActualHeight * 0.55;
        // 别出屏幕：右边/上边越界就收回来
        var wa = SystemParameters.WorkArea;
        if (left + ActualWidth > wa.Right - 6) left = wa.Right - ActualWidth - 6;
        if (top < 4) top = 4;
        Left = Math.Max(4, left);
        Top = top;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        FollowOrb();

        // 入场：弹性 pop-in + 淡入
        var st = new ScaleTransform(0.6, 0.6);
        Card.RenderTransformOrigin = new Point(0.0, 1.0);   // 从左下（尾巴指向球的方向）弹出
        Card.RenderTransform = st;
        Card.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        var pop = new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(400))
        { EasingFunction = new ElasticEase { Oscillations = 2, Springiness = 8, EasingMode = EasingMode.EaseOut } };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, pop);

        // 瞬态气泡 5.4s（同一次行动时长）后淡出；持久气泡（深度发呆中）不设时限——
        // 一直显示到状态切换/被打断（CloseBubble），由调用方决定生命周期
        if (_persistent) return;
        _lifeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5400) };
        _lifeTimer.Tick += (_, _) =>
        {
            _lifeTimer!.Stop();
            FadeOut();
        };
        _lifeTimer.Start();
    }

    /// <summary>主动关闭（状态切换 / 被打断时调用）。</summary>
    public void CloseBubble()
    {
        try { _lifeTimer?.Stop(); } catch { }
        FadeOut();
    }

    private bool _closing;   // FadeOut 可重入（看门狗/SetState/生命周期并发触发）——对已 Closed 窗口二次 Close 会抛异常

    private void FadeOut()
    {
        if (_closing) return;
        _closing = true;
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(Card.Opacity, 0, TimeSpan.FromMilliseconds(300)));
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(310) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            Close();
            _onClosed?.Invoke();
        };
        t.Start();
    }
}
