using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace K_launcher;

/// <summary>F20 启动画面：无边框深色面板，入场 Opacity+Scale 400ms，主窗口就绪后 400ms 淡出关闭。</summary>
public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        VerText.Text = AppVersion.Version;
        Loaded += OnLoaded;
    }

    /// <summary>入场：Opacity 0→1 + Scale 0.94→1，400ms，Motion.Entrance 减速进场。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var dur = new Duration(Motion.Slow);
        BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = Motion.Entrance });
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = Motion.Entrance });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = Motion.Entrance });
    }

    private bool _closing;   // 动画 Completed 与兜底 timer 可能先后触发，二次 Close 防重入

    public void FadeOutAndClose()
    {
        if (_closing) return;
        _closing = true;
        var dur = new Duration(Motion.Slow);
        var fade = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = Motion.Fluent };
        fade.Completed += (_, _) => { try { Close(); } catch { } };
        BeginAnimation(OpacityProperty, fade);
        // 同步轻微缩小，配合淡出更柔和
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = Motion.Fluent });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = Motion.Fluent });
        // 动画被外部打断（窗口被拖出屏等）时 Completed 不触发 → 1s 兜底强制关，防 Splash 残留顶层挡窗
        var fallback = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        fallback.Tick += (_, _) => { fallback.Stop(); try { Close(); } catch { } };
        fallback.Start();
    }
}
