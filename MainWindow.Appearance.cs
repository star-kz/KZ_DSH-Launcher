using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using TextBox = System.Windows.Controls.TextBox;
using Panel = System.Windows.Controls.Panel;

namespace K_launcher;

public partial class MainWindow
{
    // Coordinates are relative to WorkArea (1168 × 698). Artwork includes its 16-DIP inset.
    // Palette order: surface, text, action, card, stroke, terminal paper, terminal ink.
    private sealed record Edition(string Id, string Name, int Radius, string Day, string Night,
        Rect Console, Rect Catalogue, Rect Navigation, Rect Switch, Rect Settings);
    private static readonly Edition[] Editions = [
        new("pink", "粉色 · 花笺编辑室", 18,
            "#FFF9F5 #482C39 #934364 #F1DDE2 #CEA4AF #FCF2EF #593549",
            "#362633 #FFE8EE #924368 #503442 #886875 #291F29 #F3DCE7",
            new(8,100,596,588), new(620,100,540,588), new(8,12,472,66), new(958,20,86,48), new(1056,24,104,40)),
        new("gold", "黑金 · 金幕剧院", 3,
            "#FCF3DD #392F26 #6B4525 #EDDFC0 #A99064 #29282A #F1DCB5",
            "#292929 #FAECD0 #76502B #3E3830 #917A50 #191B20 #F0D6A6",
            new(480,10,678,582), new(10,10,456,582), new(10,616,456,66), new(958,625,86,48), new(1056,629,102,40)),
        new("green", "青绿 · 林间标本馆", 9,
            "#F8F7EA #263C33 #365C47 #E2E8D7 #9AAC92 #EEF0E3 #2D493A",
            "#263A32 #E9EFDA #3A654E #344C3E #69866E #1B2C26 #CEE0C8",
            new(136,10,550,678), new(700,164,460,524), new(8,116,112,540), new(958,10,86,48), new(1056,14,104,40)),
        new("blue", "天蓝 · 云港航空站", 5,
            "#F7FBFC #1C374B #205A80 #DCEAF0 #91B4C2 #EAF3F6 #244961",
            "#1C3446 #E1F1F8 #265D82 #2D485B #627F94 #122737 #CDE5EE",
            new(8,132,590,556), new(612,10,426,678), new(1052,100,108,548), new(8,10,86,48), new(106,14,104,40))
    ];
    private bool HorizontalSidebar => _edition?.Id is "pink" or "gold";
    private sealed record Placement(int Column, int Span, double Width, double Height,
        HorizontalAlignment Horizontal, VerticalAlignment Vertical, Thickness Margin);
    private readonly Dictionary<FrameworkElement, Placement> _originalPlacements = new();
    private readonly Dictionary<Button, Brush> _originalActions = new();
    private readonly Dictionary<string, BitmapImage> _art = new();
    private Edition? _edition;
    private string[] _inks = [];
    private bool _hasEdition;
    private ImageSource? _originalDayImage;
    private ImageSource? _originalNightImage;
    private Brush? _originalWindowBackground;

    private void Appearance_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = "外观设置",
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = BrushOf(_edition is null ? (_settings.NightMode ? "#242437" : "#FFFFFF") : _inks[0])
        };
        var box = new StackPanel { Margin = new Thickness(24), Width = 300 };
        var ink = (Brush)FindResource("ListFgBrush");
        box.Children.Add(new TextBlock { Text = "启动器外观", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = ink, Margin = new Thickness(0, 0, 0, 12) });
        foreach (var (id, label) in new[] { ("original", "原版") }.Concat(Editions.Select(ed => (ed.Id, ed.Name))))
        {
            var radio = new System.Windows.Controls.RadioButton { Content = label, IsChecked = _settings.Appearance == id, Foreground = ink, FontSize = 15, Padding = new Thickness(8, 4, 0, 4), Margin = new Thickness(0, 4, 0, 4) };
            radio.Checked += (_, _) => { _settings.Appearance = id; _settings.Save(); ApplyUiTheme(_timeMode == TimeMode.Daytime); dialog.Background = BrushOf(_edition is null ? (_settings.NightMode ? "#242437" : "#FFFFFF") : _inks[0]); foreach (var child in box.Children) { if (child is System.Windows.Controls.RadioButton rb) rb.Foreground = (Brush)FindResource("ListFgBrush"); if (child is TextBlock t) t.Foreground = (Brush)FindResource("ListFgBrush"); } };
            box.Children.Add(radio);
        }
        var done = new Button { Content = "完成", IsDefault = true, IsCancel = true, Height = 34, Margin = new Thickness(0, 16, 0, 0) }; done.Click += (_, _) => dialog.Close(); box.Children.Add(done); dialog.Content = box; dialog.ShowDialog();
    }

    private void Place(FrameworkElement element, Rect bounds)
    {
        if (!_originalPlacements.ContainsKey(element))
            _originalPlacements[element] = new(Grid.GetColumn(element), Grid.GetColumnSpan(element), element.Width,
                element.Height, element.HorizontalAlignment, element.VerticalAlignment, element.Margin);
        Grid.SetColumn(element, 0);
        Grid.SetColumnSpan(element, 3);
        element.HorizontalAlignment = HorizontalAlignment.Left;
        element.VerticalAlignment = VerticalAlignment.Top;
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        element.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
    }

    private void ArrangeEditionFooter(bool themed)
    {
        var launch = (StackPanel)StartButton.Parent;
        var footer = (Grid)launch.Parent;
        // Installed version uses the flexible column. Both button groups size to their visible actions.
        footer.ColumnDefinitions[2].Width = themed ? GridLength.Auto : new GridLength(79, GridUnitType.Star);
        Grid.SetColumn(launch, themed ? 2 : 1);
        Grid.SetColumnSpan(launch, themed ? 1 : 2);
        launch.Margin = themed ? new Thickness(0) : new Thickness(-410, 0, 10, 0);
        footer.Margin = themed ? new Thickness(26, 0, 26, 14) : new Thickness(16, 0, 16, 14);
    }

    private BitmapImage Plate(string id, string light)
    {
        string key = id + "-" + light;
        if (!_art.TryGetValue(key, out var image)) { image = new BitmapImage(new Uri($"pack://application:,,,/DSH-Launcher;component/artwork/{key}.png")); image.Freeze(); _art.Add(key, image); }
        return image;
    }
    private void ApplyEdition(bool day)
    {
        _edition = Editions.FirstOrDefault(s => s.Id == _settings.Appearance);
        var actions = new[] { StartButton, ExitButton, UpdateButton, UpdatePluginButton, DeletePluginButton, ReinstallButton, TogglePluginButton, DownloadPluginButton };
        if (_originalActions.Count == 0) foreach (var button in actions) _originalActions[button] = button.Background;
        if (_edition is null) { if (_hasEdition) RestoreOriginalAppearance(); return; }
        if (!_hasEdition)
        {
            _originalNightImage = BgNightLayer.Source;
            _originalDayImage = BgDayLayer.Source;
            _originalWindowBackground = Background;
        }
        var skin = _edition; _hasEdition = true; _inks = (day ? skin.Day : skin.Night).Split(' ');
        foreach (var (key, index) in new[] { ("PanelStrokeBrush", 4), ("TitleFgBrush", 1), ("ConsoleBgBrush", 5), ("ConsoleFgBrush", 6), ("ListBgBrush", 0), ("ListFgBrush", 1), ("BaseFgBrush", 1), ("DescBrush", 1), ("CardBgBrush", 3), ("CardHoverBrush", 4), ("AccentBrush", 2), ("AccentSubtleBrush", 3), ("SuffixBrush", 1) }) SetThemeColor(key, ((SolidColorBrush)BrushOf(_inks[index])).Color);
        SetThemeColor("SuccessBrush", ((SolidColorBrush)BrushOf(day ? "#205D40" : "#A6DEC2")).Color);
        SetThemeColor("DangerBrush", ((SolidColorBrush)BrushOf(day ? "#842C48" : "#FFC2CB")).Color);
        Resources["PanelBgBrush"] = new LinearGradientBrush(((SolidColorBrush)BrushOf(_inks[0])).Color, ((SolidColorBrush)BrushOf(_inks[0])).Color, 90);
        BgDayLayer.Source = Plate(skin.Id, "day"); BgNightLayer.Source = Plate(skin.Id, "night"); Background = BrushOf(_inks[0]);
        // Match the Viewbox's letterboxing so the illustration and control coordinates stay registered.
        BgDayLayer.Stretch = BgNightLayer.Stretch = Stretch.Uniform;
        Place(TerminalBorder, skin.Console);
        Place(DisplayBorder, skin.Catalogue);
        Place(SideBar, skin.Navigation);
        Place(OriginalSwitch, skin.Switch);
        Place(AppearanceButton, skin.Settings);
        OriginalSwitch.Visibility = Visibility.Visible;
        TerminalBorder.CornerRadius = DisplayBorder.CornerRadius = SideBar.CornerRadius = new CornerRadius(skin.Radius);
        TerminalBorder.BorderThickness = DisplayBorder.BorderThickness = skin.Id switch
        {
            "gold" => new Thickness(1, 3, 1, 1),
            "green" => new Thickness(3, 1, 1, 1),
            _ => new Thickness(1)
        };
        TerminalBorder.Padding = DisplayBorder.Padding = new Thickness(skin.Id == "pink" ? 8 : 5);
        TerminalTitle.FontSize = RightPanelTitle.FontSize = 16;
        ConsoleBox.Padding = new Thickness(9, 8, 9, 8);
        ConsoleBox.BorderThickness = new Thickness(0);
        PluginSearchBox.SetResourceReference(TextBox.BackgroundProperty, "ConsoleBgBrush");
        PluginSearchBox.SetResourceReference(TextBox.ForegroundProperty, "ConsoleFgBrush");
        PluginSearchBox.SetResourceReference(TextBox.BorderBrushProperty, "PanelStrokeBrush");
        PluginSearchButton.SetResourceReference(Button.BackgroundProperty, "AccentBrush");
        ArrangeEditionFooter(true);
        UpdateSidebarSelection();
        LayoutSidebar();
        foreach (var b in actions) { b.Background = BrushOf(b == StartButton ? _inks[2] : _inks[3]); b.Foreground = BrushOf(b == StartButton ? "#FFFFFF" : _inks[1]); }
        InstalledVerText.Foreground = BrushOf(_inks[1]);
    }

    private void RestoreOriginalAppearance()
    {
        _hasEdition = false;
        foreach (var (element, placement) in _originalPlacements)
        {
            Grid.SetColumn(element, placement.Column);
            Grid.SetColumnSpan(element, placement.Span);
            element.Width = placement.Width;
            element.Height = placement.Height;
            element.HorizontalAlignment = placement.Horizontal;
            element.VerticalAlignment = placement.Vertical;
            element.Margin = placement.Margin;
        }
        _originalPlacements.Clear();
        foreach (var border in new[] { TerminalBorder, DisplayBorder, SideBar })
        {
            border.CornerRadius = new CornerRadius(12);
            border.BorderThickness = new Thickness(1);
            border.Padding = new Thickness(0);
        }
        TerminalTitle.FontSize = RightPanelTitle.FontSize = 14;
        ConsoleBox.ClearValue(TextBox.PaddingProperty);
        ConsoleBox.ClearValue(TextBox.BorderThicknessProperty);
        PluginSearchBox.Background = BrushOf("#BF0A0A16");
        PluginSearchBox.Foreground = BrushOf("#FFFFFFFF");
        PluginSearchBox.BorderBrush = BrushOf("#4A444466");
        PluginSearchButton.Background = BrushOf("#60A5FA");
        BgDayLayer.Stretch = BgNightLayer.Stretch = Stretch.UniformToFill;
        ArrangeEditionFooter(false);
        UpdateSidebarSelection();
        LayoutSidebar();
        foreach (var (button, brush) in _originalActions) { button.Background = brush; button.Foreground = System.Windows.Media.Brushes.White; }
        InstalledVerText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        Background = _originalWindowBackground;
        BgNightLayer.Source = _originalNightImage;
        BgDayLayer.Source = _originalDayImage;
    }
}
