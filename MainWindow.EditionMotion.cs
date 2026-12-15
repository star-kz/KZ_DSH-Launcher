using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Button = System.Windows.Controls.Button;
using Point = System.Windows.Point;
using Path = System.Windows.Shapes.Path;

namespace K_launcher;

public partial class MainWindow
{
    // Animate the contents rather than the panel: its layout, border and hit area remain stable.
    private void AnimateEditionPane(Border pane)
    {
        if (_edition is null || !SystemParameters.ClientAreaAnimation || pane.Child is not UIElement contents) return;
        var translate = new TranslateTransform();
        contents.RenderTransform = translate;
        var axis = _edition.Id is "pink" or "blue" ? TranslateTransform.XProperty : TranslateTransform.YProperty;
        var from = _edition.Id == "green" ? 6 : -7;
        translate.BeginAnimation(axis, new DoubleAnimation(from, 0, Motion.Normal)
            { EasingFunction = Motion.Entrance, FillBehavior = FillBehavior.Stop });
        contents.BeginAnimation(OpacityProperty, new DoubleAnimation(0.78, 1, Motion.Normal)
            { FillBehavior = FillBehavior.Stop });
    }

    // Routed Click also covers keyboard activation and dynamically added controls.
    private void OnEditionClick(object sender, RoutedEventArgs e)
    {
        if (_edition is null || !SystemParameters.ClientAreaAnimation || e.OriginalSource is not Button button ||
            !RootGrid.IsAncestorOf(button)) return;
        Point center = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), FxLayer);
        string outline = _edition.Id switch
        {
            "pink" => "M 0,0 C -15,-8 -9,-20 0,-10 C 9,-20 15,-8 0,0 Z",
            "gold" => "M -14,0 L 0,-8 14,0 0,8 Z",
            "green" => "M -9,7 Q -10,-8 10,-11 Q 10,4 -9,7 Z M -9,7 L 5,-6",
            _ => "M -16,4 L 0,-5 16,4 M -12,10 L 0,3 12,10"
        };
        var scale = new ScaleTransform(0.6, 0.6);
        var mark = new Path { Data = Geometry.Parse(outline), Stroke = button == NightOrDaytimeSwitch ? BrushOf(_inks[1]) : button.Foreground, StrokeThickness = 2,
            IsHitTestVisible = false, RenderTransform = scale };
        Canvas.SetLeft(mark, center.X);
        Canvas.SetTop(mark, center.Y);
        FxLayer.Children.Add(mark);
        var expand = new DoubleAnimation(0.6, 1.65, Motion.Normal) { EasingFunction = Motion.Entrance };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, expand);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, expand);
        var fade = new DoubleAnimation(1, 0, Motion.Slow);
        fade.Completed += (_, _) => FxLayer.Children.Remove(mark);
        mark.BeginAnimation(OpacityProperty, fade);
    }
}
