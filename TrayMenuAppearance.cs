using System.Windows;
using System.Windows.Media;
using Border = System.Windows.Controls.Border;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Grid = System.Windows.Controls.Grid;
using Path = System.Windows.Shapes.Path;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace K_launcher;

public partial class TrayMenuWindow
{
    private sealed record MenuInk(string Paper, string Text, string Muted, string Accent, string Edge,
        string Selected, string Hover, string Danger, string DangerHover);

    private sealed record MenuDesign(CornerRadius Frame, Thickness Stroke, CornerRadius Row,
        string Marker, double[]? RuleDashes, HorizontalAlignment Ornament, MenuInk Day, MenuInk Night);

    private static readonly Dictionary<string, MenuDesign> MenuDesigns = new(StringComparer.OrdinalIgnoreCase)
    {
        // 花瓣形选标，分组线由左侧花瓣起笔。
        ["pink"] = new(new(16), new(1), new(12), "M6,3 C0,-2 -2,5 3,6 C-2,11 4,15 6,10 C8,15 14,11 10,7 C15,4 11,-2 6,3 Z", null, HorizontalAlignment.Left,
            new("#FFF8F6", "#482C39", "#765663", "#934364", "#CEA4AF", "#F4E1E6", "#EFD6DE", "#9A303F", "#F8DADC"),
            new("#362633", "#FFE8EE", "#D1AFBE", "#F5A6C5", "#886875", "#523744", "#624151", "#FFADB1", "#60353E")),
        // 金幕边框强调上下沿，分组线中央嵌菱形。
        ["gold"] = new(new(3), new(1, 2, 1, 2), new(2), "M6,0 L12,6 6,12 0,6 Z", null, HorizontalAlignment.Center,
            new("#FCF3DD", "#392F26", "#705B41", "#795522", "#A99064", "#F0DFB7", "#E9D6AC", "#8D342D", "#F0D5BD"),
            new("#292929", "#FAECD0", "#CFBEA0", "#E1BE78", "#917A50", "#453C2D", "#534632", "#FFAF99", "#553B36")),
        // 标本签的书脊和点线，末端以叶片收束。
        ["green"] = new(new(4, 12, 12, 4), new(3, 1, 1, 1), new(3, 9, 9, 3), "M1,11 C0,3 5,1 12,0 C12,7 8,12 1,11 Z", [1, 3], HorizontalAlignment.Right,
            new("#F8F7EA", "#263C33", "#506650", "#365C47", "#9AAC92", "#E2E8D7", "#D6E2CD", "#943B35", "#F0DDD4"),
            new("#263A32", "#E9EFDA", "#B7C9B4", "#A9D3A6", "#69866E", "#344C3E", "#405B49", "#FFB3A2", "#573D37")),
        // 航标和断续航线，底边与选标呼应。
        ["blue"] = new(new(6, 6, 2, 2), new(1, 1, 1, 3), new(4), "M0,1 L12,6 0,11 3,6 Z", [6, 3], HorizontalAlignment.Left,
            new("#F7FBFC", "#1C374B", "#45657A", "#205A80", "#91B4C2", "#DCEAF0", "#CDE3ED", "#9E343B", "#F5DDE0"),
            new("#1C3446", "#E1F1F8", "#ADC8D8", "#9CD8F1", "#627F94", "#2D485B", "#39596D", "#FFADB2", "#523C49"))
    };

    private MenuDesign? _design;
    private MenuInk? _ink;
    private static Color MenuColor(string value) => (Color)ColorConverter.ConvertFromString(value);
    private static SolidColorBrush MenuBrush(string value) => new(MenuColor(value));

    public void ApplyAppearance(string appearance, bool daytime)
    {
        int focusIndex = System.Windows.Input.Keyboard.FocusedElement is Border row ? ItemsHost.Children.IndexOf(row) : -1;
        MenuDesigns.TryGetValue(appearance ?? "", out _design);
        _ink = daytime ? _design?.Day : _design?.Night;
        if (_design is null || _ink is null)
        {
            Card.ClearValue(Border.CornerRadiusProperty);
            Card.ClearValue(Border.BorderThicknessProperty);
            Card.ClearValue(Border.BackgroundProperty);
            Card.ClearValue(Border.BorderBrushProperty);
            Card.ClearValue(EffectProperty);
        }
        else
        {
            Card.CornerRadius = _design.Frame;
            Card.BorderThickness = _design.Stroke;
            Card.BorderBrush = MenuBrush(_ink.Edge);
            Card.Background = MenuBrush(_ink.Paper);
            Card.Effect = null;
        }
        ItemsHost.Children.Clear();
        BuildItems();
        if (focusIndex >= 0 && focusIndex < ItemsHost.Children.Count) ItemsHost.Children[focusIndex].Focus();
    }

    private Path ModeMark(bool selected)
    {
        var accent = MenuBrush(_ink!.Accent);
        return new Path
        {
            Data = Geometry.Parse(_design!.Marker), Width = 10, Height = 10, Stretch = Stretch.Uniform,
            Margin = new Thickness(1, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Fill = selected ? accent : null, Stroke = selected ? accent : MenuBrush(_ink.Muted), StrokeThickness = 1
        };
    }

    private Grid ThemedSeparator()
    {
        var rule = new Grid { Height = 5, Margin = new Thickness(8, 2, 8, 2), IsHitTestVisible = false };
        var line = new Path
        {
            Data = Geometry.Parse("M0,0 L1,0"), Stretch = Stretch.Fill, Height = 1,
            VerticalAlignment = VerticalAlignment.Center, Stroke = MenuBrush(_ink!.Edge), StrokeThickness = 1
        };
        if (_design!.RuleDashes is { } dashes) line.StrokeDashArray = new DoubleCollection(dashes);
        // Canvas arranges the rule across the final row width without contributing the
        // stretched Path's monitor-wide measurement to the SizeToContent window.
        var track = new System.Windows.Controls.Canvas { Height = 1, VerticalAlignment = VerticalAlignment.Center };
        line.SetBinding(WidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth)) { Source = track });
        track.Children.Add(line);
        rule.Children.Add(track);
        rule.Children.Add(new Path
        {
            Data = Geometry.Parse(_design.Marker), Stretch = Stretch.Uniform, Width = 6, Height = 5,
            HorizontalAlignment = _design.Ornament, Fill = MenuBrush(_ink.Accent)
        });
        return rule;
    }
}
