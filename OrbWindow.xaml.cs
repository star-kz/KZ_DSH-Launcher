using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
// 消歧：UseWindowsForms 隐式全局 using 与 WPF 类型撞名
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using Canvas = System.Windows.Controls.Canvas;

namespace K_launcher;

/// <summary>
/// 悬浮球：精灵图角色 + 上下半圆环（角色从环内钻出）+ 粒子 + Q弹。
/// 交互：左键拖动（DragMove 原生，DPI 天然正确）；双击=未启动则启动 DSH、已启动则开 web 端；右键菜单（含打开启动器）。
/// 播放逻辑全部在 OrbSpritePlayer（行动队列 + 状态权重 + 6s/轮 + 前 6 帧调暗）。
/// </summary>
public partial class OrbWindow : Window
{
    /// <summary>球体周围留给光晕/钻出的透明边距。</summary>
    public const double GlowPad = 28;   // 增大可渲染范围：光晕/角色大部位不被窗口边缘裁掉

    /// <summary>双击 → 由主窗决定：未启动走启动流程，已启动打开 web 端。</summary>
    public event EventHandler? OpenWebRequested;
    /// <summary>右键菜单「打开启动器」。</summary>
    public event EventHandler? OpenLauncherRequested;
    /// <summary>右键菜单「隐藏悬浮球」。</summary>
    public event EventHandler? HideRequested;
    /// <summary>右键菜单切换悬浮窗模式（0互斥/1并存/2关闭）。</summary>
    public event EventHandler<int>? ModeChangeRequested;

    private readonly LauncherSettings _settings;
    private readonly OrbSpritePlayer _player = new();
    private bool _dragging;
    private double _ball = 64;   // 当前球径(环外径)：与窗口宽解耦，加宽窗口放徽标时环不变大

    // ---- 气泡系统：思考态有持久"深度发呆中......"底气泡；瞬态插播（新工作/完成/出错/打招呼）打断后恢复 ----
    private readonly Queue<SessionMonitorService.BubbleCue> _bubbleQueue = new();
    private OrbBubble? _dazeBubble;        // 持久"深度发呆中"底气泡
    private OrbBubble? _activeBubble;      // 当前瞬态气泡
    private bool _transientShowing;
    private SessionMonitorService.OrbState _orbState = SessionMonitorService.OrbState.Idle;

    /// <summary>主窗喂瞬态气泡（打招呼/完成/出错/新工作）→ 插队播放，播完恢复发呆底气泡。球隐藏时丢弃——气泡与球同生共灭。</summary>
    public void EnqueueBubble(SessionMonitorService.BubbleCue cue)
    {
        if (!IsVisible) return;   // 球不在，气泡绝不单独出现（如互斥模式下从主窗打开 web 的就绪气泡）
        _bubbleQueue.Enqueue(cue);
        PumpTransient();
    }

    private void PumpTransient()
    {
        if (!IsVisible) { _bubbleQueue.Clear(); return; }
        if (_transientShowing) return;
        if (_bubbleQueue.Count == 0)
        {
            // 瞬态播完 → 若仍在思考则恢复发呆底气泡
            if (_orbState == SessionMonitorService.OrbState.Thinking) ShowDaze();
            return;
        }
        _transientShowing = true;
        var cue = _bubbleQueue.Dequeue();
        HideDaze();   // 打断发呆
        try
        {
            var b = new OrbBubble(cue.Kind, cue.Text, this);
            _activeBubble = b;
            b.ShowAndAutoClose(() =>
            {
                if (_activeBubble == b) _activeBubble = null;
                _transientShowing = false;
                PumpTransient();   // 播下一个；没了则恢复发呆
            });
        }
        catch { _transientShowing = false; PumpTransient(); }   // 异常也不卡死队列
    }

    /// <summary>思考态持久"深度发呆中"底气泡（不限时——直到切出思考/切换模式才消失）。球隐藏时不出。</summary>
    private void ShowDaze()
    {
        if (!IsVisible || _dazeBubble is not null) return;
        var b = new OrbBubble(SessionMonitorService.BubbleKind.Thinking, "深度发呆中......", this, persistent: true);
        _dazeBubble = b;
        b.ShowAndAutoClose(() => { if (_dazeBubble == b) _dazeBubble = null; });
    }
    private void HideDaze()
    {
        _dazeBubble?.CloseBubble();
        _dazeBubble = null;
    }

    /// <summary>悬浮球隐藏时关掉所有气泡与工作面板（气泡与球同生共灭）。</summary>
    private void CloseAllBubbles()
    {
        HideDaze();
        _activeBubble?.CloseBubble();
        _activeBubble = null;
        _transientShowing = false;
        _bubbleQueue.Clear();
        try { _workPanel?.CloseIt(); } catch { }
    }
    private readonly DispatcherTimer _saveDebounce;
    private readonly DispatcherTimer _watchdog;
    private readonly System.Diagnostics.Stopwatch _frameWatch = new();
    private long _lastTickMs;
    private bool _rendering;

    // 粒子
    private readonly List<Particle> _particles = new();
    private readonly Random _rng = new();
    private const int MaxParticles = 40;
    private static readonly string[] ParticlePalette = { "#8B5CF6", "#F472B6", "#FFFFFF", "#60A5FA" };

    public OrbWindow(LauncherSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        // 先建防抖定时器：InitializeComponent 里的初值和下面 SizeSlider.Value 赋值都会触发 ValueChanged
        _saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveDebounce.Tick += (_, _) => { _saveDebounce.Stop(); SaveGeometry(); };

        InitializeComponent();

        double size = _settings.OrbSize;
        if (size is < 40 or > 160) size = 64;
        _ball = size;
        SizeForBall(size, out double w0, out double h0);
        Width = w0; Height = h0;   // 高比宽多出顶部"钻出头"空间 + 底部徽标条
        SizeSlider.Value = size;
        RestorePosition();
        UpdateVisualGeometry();

        IsVisibleChanged += (_, e) =>
        {
            bool vis = e.NewValue is true;
            if (vis) { StartRendering(); if (_orbState == SessionMonitorService.OrbState.Thinking) ShowDaze(); }
            else { StopRendering(); CloseAllBubbles(); }
        };
        // 显示拓扑变化（休眠唤醒/副屏热插拔/远程桌面改分辨率）→ 立即校正位置，不等看门狗
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) =>
        {
            try { if (IsVisible && IsOffWorkArea()) { ResetToDefaultCorner(); SaveGeometry(); } } catch { }
        };
        _watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _watchdog.Tick += Watchdog_Tick;
        _watchdog.Start();
        SizeChanged += (_, _) => UpdateVisualGeometry();
        // 拖动球 → 气泡 + 工作面板实时跟随（相对坐标）
        LocationChanged += (_, _) =>
        {
            _activeBubble?.FollowOrb();   // 瞬态气泡跟随
            _dazeBubble?.FollowOrb();     // 持久"深度发呆中"气泡也跟随
            _workPanel?.FollowOrb(Left, Top + Height - 2);
        };

        // 行动切换：直接连贯切换，不做粒子/渐变过渡（过亮帧调暗是亮度校正，不在此列）
    }

    /// <summary>主窗喂会话状态 → 映射到播放权重表。</summary>
    public void SetState(SessionMonitorService.OrbState s)
    {
        _player.SetState((OrbSpritePlayer.State)(int)s);
        _orbState = s;
        if (s == SessionMonitorService.OrbState.Thinking)
        {
            if (IsVisible && !_transientShowing) ShowDaze();   // 球可见且没瞬态才显示发呆；瞬态播完会自动恢复
        }
        else
        {
            HideDaze();
            // 离开思考：丢弃队列里仍属思考的瞬态（发呆类），保留完成/出错/打招呼
            var keep = _bubbleQueue.Where(c => c.Kind != SessionMonitorService.BubbleKind.Thinking && c.Kind != SessionMonitorService.BubbleKind.WorkStart).ToList();
            _bubbleQueue.Clear();
            foreach (var c in keep) _bubbleQueue.Enqueue(c);
        }
    }

    private IReadOnlyList<string>? _activeSessions;

    /// <summary>主窗喂"进行中工作"名单：N>0 显示旋转徽标，N=0 收起。</summary>
    public void SetActiveSessions(IReadOnlyList<string> names)
    {
        _activeSessions = names;
        int n = names.Count;
        if (n > 0)
        {
            WorkCountText.Text = n + "项工作进行中";
            if (WorkBadge.Visibility != Visibility.Visible)
            {
                WorkBadge.Visibility = Visibility.Visible;
                // 旋转圈启动（虚线圆环持续转）
                SpinnerRot.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
            }
        }
        else
        {
            WorkBadge.Visibility = Visibility.Collapsed;
            SpinnerRot.BeginAnimation(RotateTransform.AngleProperty, null);
            HideWorkPanel();
        }
        // 名单变化且面板开着 → 重建面板内容
        if (n > 0 && _workPanel is not null)
        {
            _workPanel.CloseIt();
            _workPanel = null;
            if (IsMouseOver) ShowWorkPanel();
        }
    }

    // ---------------------------------------------------------------
    // 渲染循环（与粒子共用一拍，CompositionTarget.Rendering ≈ 显示器刷新率）
    // ---------------------------------------------------------------
    private void StartRendering()
    {
        if (_rendering) return;
        _rendering = true;
        _frameWatch.Restart();
        _lastTickMs = 0;
        CompositionTarget.Rendering += OnRendering;
        _player.Start();
    }

    private void StopRendering()
    {
        _rendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        long now = _frameWatch.ElapsedMilliseconds;
        double dt = Math.Max(0, now - _lastTickMs);
        _lastTickMs = now;

        _player.Tick(dt);
        if (_player.CurrentFrame is not null && !ReferenceEquals(CharacterImage.Source, _player.CurrentFrame))
            CharacterImage.Source = _player.CurrentFrame;
        CharacterImage.Opacity = _player.CurrentOpacity;

        TickParticles(dt / 1000.0);
    }

    // ---------------------------------------------------------------
    // 布局：上下半环 + 角色（裁剪 = 圆内 ∪ 环顶水平线以上全宽，无竖直切边）
    // ---------------------------------------------------------------
    /// <summary>由球径(环外径)算窗口尺寸：高比宽多出顶部 0.5r 的"钻出头"空间。</summary>
    public static void SizeForBall(double ball, out double w, out double h)
    {
        // 宽度：球径 + 两侧边距，且能容下"工作徽标"（约 110px）
        double r = ball / 2 - 2;
        w = Math.Max(ball + GlowPad * 2, 116);
        h = GlowPad * 2 + 2.5 * r + 24;   // 多 24px 底条给工作徽标
    }

    /// <summary>几何唯一真源：环心/半径。环心比窗口几何中心低，顶部留出钻出空间。</summary>
    private void GetRingGeometry(out double cx, out double cy, out double r)
    {
        cx = Width / 2;
        r = _ball / 2 - 2;                   // 环半径跟球径走（与窗口宽解耦）
        cy = GlowPad + r * 1.5;              // 顶部 0.5r 头空间 + r = 环心 y
    }

    private void UpdateVisualGeometry()
    {
        GetRingGeometry(out double cx, out double cy, out double r);

        // 屏幕坐标 y 向下：从 9 点钟 Clockwise 经 12 点到 3 点 = 上半环
        UpperArc.Data = ArcPath(cx, cy, r, upper: true);
        LowerArc.Data = ArcPath(cx, cy, r, upper: false);

        // 角色：直径 ×1.25，水平居中于环心，底部对齐环底 → 头部自然钻出环顶(恰好到 GlowPad 上边距)
        double charSize = r * 2 * 1.1;
        CharacterImage.Width = charSize;
        CharacterImage.Height = charSize;
        CharacterImage.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        CharacterImage.VerticalAlignment = System.Windows.VerticalAlignment.Top;
        CharacterImage.Margin = new Thickness(cx - charSize / 2, cy + r - charSize, 0, 0);

        // 裁剪挂在宿主(ClipHost)上——宿主导满窗口，坐标系与圆环弧线一致，
        // 不再因角色 Margin 偏移而错位（此前 Clip 挂在 Image 上，用的是图片局部坐标系 → 坐标偏差且随缩放放大）。
        // 形状：上半(中心线以上)完全自由 + 下半受圆约束——只遮挡下半部分，头部/两侧上半自由钻出。
        var circle = new EllipseGeometry(new Point(cx, cy), r, r);
        var topHalf = new RectangleGeometry(new Rect(-Width, -Height, Width * 3, cy + Height));
        ClipHost.Clip = new CombinedGeometry(GeometryCombineMode.Union, circle, topHalf);

        // 工作状态徽标：环的左下角（约 7~8 点钟方向，骑在环沿上）
        WorkBadge.Margin = new Thickness(Math.Max(2, cx - r - 14), cy + r * 0.62, 0, 0);
    }

    private static PathGeometry ArcPath(double cx, double cy, double r, bool upper)
    {
        // upper=true: 左点→Clockwise 经顶→右点; upper=false: 右点→Clockwise 经底→左点
        var start = new Point(upper ? cx - r : cx + r, cy);
        var end = new Point(upper ? cx + r : cx - r, cy);
        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    // ---------------------------------------------------------------
    // 粒子（不挡菜单、不影响点击：粒子层 IsHitTestVisible=False）
    // ---------------------------------------------------------------
    private sealed class Particle
    {
        public System.Windows.Shapes.Ellipse El = null!;
        public double X, Y, Vx, Vy, Life;
    }

    private void SpawnBurst(double cx, double cy, int count)
    {
        int room = MaxParticles - _particles.Count;
        if (room <= 0) return;
        count = Math.Min(count, room);
        for (int i = 0; i < count; i++)
        {
            double angle = _rng.NextDouble() * Math.PI * 2;
            double speed = 40 + _rng.NextDouble() * 80;
            double size = 2.5 + _rng.NextDouble() * 3;
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ParticlePalette[_rng.Next(ParticlePalette.Length)]));
            brush.Freeze();
            var el = new System.Windows.Shapes.Ellipse
            {
                Width = size, Height = size, Fill = brush, Opacity = 0.9, IsHitTestVisible = false
            };
            Canvas.SetLeft(el, cx);
            Canvas.SetTop(el, cy);
            ParticleCanvas.Children.Add(el);
            _particles.Add(new Particle
            {
                El = el, X = cx, Y = cy,
                Vx = Math.Cos(angle) * speed,
                Vy = Math.Sin(angle) * speed - 25,
                Life = 1
            });
        }
    }

    private void TickParticles(double dt)
    {
        if (_particles.Count == 0) return;
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Life -= dt * 1.5;
            if (p.Life <= 0)
            {
                ParticleCanvas.Children.Remove(p.El);
                _particles.RemoveAt(i);
                continue;
            }
            p.Vx *= 0.97;
            p.Vy = p.Vy * 0.97 + 30 * dt;   // 微重力下坠，弧线更自然
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            Canvas.SetLeft(p.El, p.X);
            Canvas.SetTop(p.El, p.Y);
            p.El.Opacity = p.Life * 0.9;
        }
    }

    // ---------------------------------------------------------------
    // Q 弹（spring / 回弹曲线）
    // ---------------------------------------------------------------
    private void SpringTo(double target, bool elastic, int ms)
    {
        try
        {
            System.Windows.Media.Animation.IEasingFunction ease = elastic
                ? new ElasticEase { Oscillations = 2, Springiness = 7, EasingMode = EasingMode.EaseOut }
                : new BackEase { Amplitude = 0.55, EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(ms));
            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(RootScale.ScaleX, target, dur) { EasingFunction = ease });
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(RootScale.ScaleY, target, dur) { EasingFunction = ease });
        }
        catch { }
    }

    // ---------------------------------------------------------------
    // 交互
    // ---------------------------------------------------------------
    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // 双击 → 交给主窗 OrbDoubleClick（未启动=走启动流程，已启动=打开 web 端）
            SpawnBurst(Width / 2, Height / 2, 10);
            SpringTo(0.9, elastic: false, 90);
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            t.Tick += (_, _) => { t.Stop(); SpringTo(1.0, elastic: true, 420); };
            t.Start();
            OpenWebRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        SpawnBurst(Width / 2, Height / 2, 5);
        _dragging = true;
        SpringTo(1.08, elastic: false, 160);   // 按住/拖动期间保持悬停放大态
        try { DragMove(); } catch { /* 非按下态等极端情况 */ }
        _dragging = false;
        SaveGeometry();
        SpringTo(IsMouseOver ? 1.08 : 1.0, elastic: true, 380);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        SpringTo(IsMouseOver ? 1.08 : 1.0, elastic: true, 380);
        SaveGeometry();
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        SpawnBurst(Width / 2, Height / 2, 6);
        MenuPopup.IsOpen = true;
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        SpringTo(1.08, elastic: false, 200);
        ShowWorkPanel();   // 悬停展开工作列表
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_dragging) SpringTo(1.0, elastic: true, 350);
        SchedulePanelClose();
    }

    // ---- 悬停展开的工作列表面板 ----
    private OrbWorkPanel? _workPanel;
    private DispatcherTimer? _panelCloseTimer;

    private void ShowWorkPanel()
    {
        if (_activeSessions is null || _activeSessions.Count == 0) return;
        if (_workPanel is not null) return;   // 已在显示
        _panelCloseTimer?.Stop();
        _workPanel = new OrbWorkPanel(_activeSessions);
        _workPanel.HoverEnter += (_, _) => _panelCloseTimer?.Stop();   // 鼠标移到面板上不收起
        _workPanel.HoverLeave += (_, _) => SchedulePanelClose();
        _workPanel.ShowAt(Left, Top + Height - 2);   // 球正下方
    }

    private void HideWorkPanel()
    {
        _panelCloseTimer?.Stop();
        _panelCloseTimer = null;
        var p = _workPanel;
        _workPanel = null;
        p?.CloseIt();
    }

    private void SchedulePanelClose()
    {
        _panelCloseTimer?.Stop();
        _panelCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _panelCloseTimer.Tick += (_, _) =>
        {
            _panelCloseTimer!.Stop();
            bool overPanel = _workPanel is not null && _workPanel.IsMouseOver;
            if (!IsMouseOver && !overPanel) HideWorkPanel();
        };
        _panelCloseTimer.Start();
    }

    /// <summary>菜单入场动效：淡入 + 左滑入（退场由 StaysOpen=False 自然关闭）。</summary>
    private void MenuPopup_Opened(object? sender, EventArgs e)
    {
        MenuCard.BeginAnimation(OpacityProperty, null);
        var tt = new TranslateTransform(-10, 0);
        MenuCard.RenderTransform = tt;
        MenuCard.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(160)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        tt.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-10, 0, new Duration(TimeSpan.FromMilliseconds(190)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void OpenLauncher_Click(object sender, RoutedEventArgs e)
    {
        MenuPopup.IsOpen = false;
        OpenLauncherRequested?.Invoke(this, EventArgs.Empty);
    }

    private void HideBall_Click(object sender, RoutedEventArgs e)
    {
        MenuPopup.IsOpen = false;
        HideRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ModeMutex_Click(object sender, RoutedEventArgs e) { MenuPopup.IsOpen = false; ModeChangeRequested?.Invoke(this, 0); }
    private void ModeBoth_Click(object sender, RoutedEventArgs e) { MenuPopup.IsOpen = false; ModeChangeRequested?.Invoke(this, 1); }
    private void ModeOff_Click(object sender, RoutedEventArgs e) { MenuPopup.IsOpen = false; ModeChangeRequested?.Invoke(this, 2); }

    private void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double size = SizeSlider.Value;
        _ball = size;
        SizeForBall(size, out double w, out double h);
        Width = w; Height = h;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    // ---------------------------------------------------------------
    // 位置持久化
    // ---------------------------------------------------------------
    /// <summary>显示并渐显（初次启动/每次出现）。</summary>
    public void ShowWithFade()
    {
        _fadeGen++;   // 作废任何在途的渐隐延迟 Hide
        Opacity = 0;
        Show();
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350)));
    }

    /// <summary>渐隐后隐藏（点「隐藏悬浮球」）。代次令牌防重入：渐隐期间重新 ShowWithFade 时，旧延迟 Hide 不得把刚显示的球藏起来。</summary>
    private int _fadeGen;
    public async Task FadeOutHideAsync()
    {
        int gen = ++_fadeGen;
        try
        {
            var tcs = new TaskCompletionSource();
            var anim = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(250));
            anim.Completed += (_, _) => tcs.TrySetResult();
            BeginAnimation(OpacityProperty, anim);
            await tcs.Task;
        }
        catch { }
        if (gen != _fadeGen) return;   // 期间又被请求显示/隐藏——以最新一次为准
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;   // 复位，下次渐显从 0 开始
        Hide();
    }

    private void RestorePosition()
    {
        if (_settings.OrbX >= 0 && _settings.OrbY >= 0)
        {
            Left = _settings.OrbX;
            Top = _settings.OrbY;
            // 保存的位置可能已失效（显示器休眠/副屏断开/远程桌面改过分辨率）——不在工作区内就回默认角
            if (IsOffWorkArea()) ResetToDefaultCorner();
            return;
        }
        ResetToDefaultCorner();
    }

    private void ResetToDefaultCorner()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - Width - 12;
        Top = wa.Bottom - Height - 12;
    }

    /// <summary>球体是否基本落在工作区之外（留 20px 边缘容差）。</summary>
    private bool IsOffWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        return Left > wa.Right - 20 || Left + Width < wa.Left + 20 ||
               Top > wa.Bottom - 20 || Top + Height < wa.Top + 20;
    }

    /// <summary>
    /// 存活看门狗（5s）：悬浮球意外"消失"的自愈合——
    /// 1) 显示拓扑变化把球丢出屏幕 → 拉回默认角；2) 动画中断留下 0 透明"隐身球" → 复位；
    /// 3) 思考态持久气泡（深度发呆中）脱岗 → 补岗。
    /// </summary>
    private void Watchdog_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        if (IsOffWorkArea())
        {
            ResetToDefaultCorner();
            SaveGeometry();
        }
        if (Opacity < 0.01) { BeginAnimation(OpacityProperty, null); Opacity = 1; }
        if (_orbState == SessionMonitorService.OrbState.Thinking && !_transientShowing && _dazeBubble is null)
            ShowDaze();
    }

    private void SaveGeometry()
    {
        try
        {
            _settings.OrbX = Left;
            _settings.OrbY = Top;
            _settings.OrbSize = _ball;   // 存字段真源——从 Width 反推会被最小宽度放大（用户调 40 存回 60 的漂移）
            _settings.Save();
        }
        catch { }
    }

    // ---------------------------------------------------------------
    // Win32：圆形+顶部通道 热区穿透（球外点击直接穿透给下层窗口）
    // ---------------------------------------------------------------
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;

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
            int sx = (short)(lParam.ToInt64() & 0xFFFF);
            int sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            var pt = PointFromScreen(new Point(sx, sy));
            GetRingGeometry(out double cx, out double cy, out double r);
            double dx = pt.X - cx, dy = pt.Y - cy;
            bool inCircle = dx * dx + dy * dy <= (r + 3) * (r + 3);
            // 环顶以上、角色横宽范围内（钻出的头部）也可点
            double charHalf = r * 1.25;
            bool inTopZone = pt.Y <= cy - r + 2 && pt.X >= cx - charHalf && pt.X <= cx + charHalf;
            if (!inCircle && !inTopZone)
            {
                handled = true;
                return new IntPtr(HTTRANSPARENT);
            }
        }
        return IntPtr.Zero;
    }
}
