using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using K_launcher;

class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Environment.SetEnvironmentVariable("DSH_HOME",Directory.CreateTempSubdirectory().FullName);
        var app = new Application();
        var window = new MainWindow();
        if (args.Contains("--tray-sizing"))
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            foreach (string edition in new[]{"original","gold","pink","green","blue"})
            foreach (bool day in new[]{false,true})
            {
                var menu = new TrayMenuWindow(window);
                try
                {
                    menu.ApplyAppearance(edition,day);
                    menu.ShowAtCursor();
                    menu.UpdateLayout();
                    var host = (StackPanel)menu.FindName("ItemsHost");
                    double widestItem = host.Children.OfType<Border>().Where(row => row.Child is not null)
                        .Max(row => { row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); return row.DesiredSize.Width; });
                    Console.WriteLine($"{edition} {(day ? "day" : "night")}: popup {menu.ActualWidth:F1} x {menu.ActualHeight:F1} DIP; widest row {widestItem:F1} DIP");
                    if (menu.ActualWidth < widestItem || menu.ActualWidth > widestItem + 48)
                        throw new Exception("Popup width should follow its longest menu item");
                }
                finally { menu.Close(); }
            }
            app.Shutdown();
            return;
        }
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var settings = (LauncherSettings)typeof(MainWindow).GetField("_settings",flags)!.GetValue(window)!;
        var theme = typeof(MainWindow).GetMethod("ApplyUiTheme",flags)!;
        typeof(MainWindow).GetMethod("EnsureWebActions",flags)!.Invoke(window,null);
        typeof(MainWindow).GetMethod("WireSidebar",flags)!.Invoke(window,null);
        var wheel = (Canvas)window.FindName("SideBarCanvas");
        var wheelButtons = wheel.Children.OfType<Button>().ToArray();
        var root = (Grid)window.FindName("RootGrid");
        var list = (ListBox)window.FindName("VersionList");
        list.ItemsSource = new[]{"0.3.0-rc.2","0.3.0-rc.1","0.3.0-alpha.1","0.2.2-rc.5","0.2.2-rc.2","0.2.1-rc.4"}.Select((v,i)=>new UiItem{Text=v,Suffix=i==0?"已安装":null,Icon="\uE8EC"}).ToArray();
        ((TextBlock)window.FindName("InstalledVerText")).Text="0.3.0-rc.2";
        ((TextBox)window.FindName("ConsoleBox")).Text="DSH Launcher  v3.0.0\n\n正在检查运行环境 …\n\n  Node.js       v24.22.3\n  DSH           0.3.0-rc.2\n  Profile       web\n\n完整性检查通过。\n已读取本地版本列表。\n\n等待启动 Web UI。";
        if (LauncherSettings.Load().Appearance != "original") throw new Exception("Fresh settings must select the original layout");
        var terminal = (Border)window.FindName("TerminalBorder");
        var catalogue = (Border)window.FindName("DisplayBorder");
        var originalTerminalMargin = terminal.Margin;
        var originalCatalogueMargin = catalogue.Margin;
        var nightLayer = (Image)window.FindName("BgNightLayer");
        var originalImage = new DrawingImage();
        nightLayer.Source = originalImage;
        var switchHost = (Grid)window.FindName("OriginalSwitch");
        var switchButton = (Button)window.FindName("NightOrDaytimeSwitch");
        var settingButton = (Button)window.FindName("AppearanceButton");
        var thumb = (Border)window.FindName("NightSwitchKnob");
        var phase = typeof(MainWindow).GetField("_timeMode", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var pair in new[] { ("_iconNight", "CurrentNight.png"), ("_iconDay", "CurrentDaytime.png") })
            typeof(MainWindow).GetField(pair.Item1,flags)!.SetValue(window,new BitmapImage(new Uri(Path.GetFullPath(Path.Combine("texture",pair.Item2)))));
        typeof(MainWindow).GetMethod("WireButtonEffects",flags)!.Invoke(window,null);
        var effects = (Canvas)window.FindName("FxLayer");
        Rect Bounds(FrameworkElement control) => new(control.TranslatePoint(new Point(),root), control.RenderSize);
        var orientations = new HashSet<bool>();
        var icons = new HashSet<ImageSource>();
        var trayRenders = new HashSet<string>();
        Directory.CreateDirectory(args[0]);
        foreach(var id in new[]{"pink","gold","green","blue","original"}) foreach(var day in new[]{true,false})
        {
            phase.SetValue(null,Enum.Parse(phase.FieldType,day ? "Daytime" : "Night"));
            settings.Appearance=id;theme.Invoke(window,[day]);
            if (id == "original")
            {
                if (thumb.Background is not ImageBrush { ImageSource: BitmapImage originalThumb } ||
                    originalThumb.UriSource.LocalPath != Path.GetFullPath(Path.Combine("texture", day ? "CurrentDaytime.png" : "CurrentNight.png")))
                    throw new Exception("Original slider artwork was not restored");
                if (((Canvas)window.FindName("EditionLayer")).Visibility != Visibility.Collapsed ||
                    terminal.Margin != originalTerminalMargin || catalogue.Margin != originalCatalogueMargin ||
                    !ReferenceEquals(nightLayer.Source, originalImage) || Grid.GetColumnSpan(catalogue) != 2)
                    throw new Exception("Original layout or artwork was not restored");
                continue;
            }
            settings.Save();
            var saved = LauncherSettings.Load();
            if (saved.Appearance != id || saved.NightMode == day) throw new Exception("Appearance settings were not persisted");
            ((Image)window.FindName("BgNightLayer")).Opacity=day?0:1;((Image)window.FindName("BgDayLayer")).Opacity=day?1:0;
            root.Measure(new Size(1200,786));root.Arrange(new Rect(0,0,1200,786));root.UpdateLayout();
            var sidebar = (Border)window.FindName("SideBar");
            var overlay = (Canvas)window.FindName("EditionLayer");
            if (overlay.Children.OfType<TextBlock>().Any(t => new[]{"花笺编辑室","金幕剧院","林间标本馆","云港航空站"}.Contains(t.Text)))
                throw new Exception("Theme name displayed on the launcher");
            if (switchHost.Visibility != Visibility.Visible || switchButton.RenderSize.Width < 44 ||
                !Bounds(switchHost).Contains(Bounds(switchButton)) || Bounds(switchButton).IntersectsWith(Bounds(settingButton)))
                throw new Exception("The original sliding switch must be reachable and unobstructed");
            if (thumb.Background is not ImageBrush { ImageSource: DrawingImage artwork } || !icons.Add(artwork))
                throw new Exception("Each themed thumb needs its own day or night vector artwork");
            var trayFactory = typeof(MainWindow).GetMethod("CreateTrayMenu",flags)
                ?? throw new Exception("Tray entry must construct a menu using current appearance");
            var menu = (TrayMenuWindow)trayFactory.Invoke(window,null)!;
            var card = (Border)menu.FindName("Card");
            card.Opacity = 1;
            card.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            card.Arrange(new Rect(card.DesiredSize)); card.UpdateLayout();
            var trayImage = new RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth*1.5),
                (int)Math.Ceiling(card.ActualHeight*1.5),144,144,PixelFormats.Pbgra32);
            trayImage.Render(card);
            var pixels = new byte[trayImage.PixelWidth*trayImage.PixelHeight*4];
            trayImage.CopyPixels(pixels,trayImage.PixelWidth*4,0);
            if (!trayRenders.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels))))
                throw new Exception("Tray menu did not adopt a distinct theme and mode");
            var trayPng = new PngBitmapEncoder(); trayPng.Frames.Add(BitmapFrame.Create(trayImage));
            using (var output = File.Create(Path.Combine(args[0],$"{id}-{(day ? "day" : "night")}-tray.png"))) trayPng.Save(output);
            menu.Close();
            var thumbMotion = (TranslateTransform)thumb.RenderTransform;
            double EndPoint() => (double)thumbMotion.GetAnimationBaseValue(TranslateTransform.XProperty);
            switchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (day && args.Length > 1)
            {
                var directory = Directory.CreateDirectory(Path.Combine(args[1], id));
                for (int n = 0; n < 16; n++)
                {
                    var tick = new System.Windows.Threading.DispatcherFrame();
                    var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
                    delay.Tick += (_,_) => { delay.Stop(); tick.Continue = false; };
                    delay.Start(); System.Windows.Threading.Dispatcher.PushFrame(tick);
                    var shot = new RenderTargetBitmap(900,590,72,72,PixelFormats.Pbgra32);
                    shot.Render(root);
                    var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(shot));
                    using var frameFile = File.Create(Path.Combine(directory.FullName,$"{n:D2}.png")); png.Save(frameFile);
                }
            }
            if (EndPoint() != (day ? 0 : -40) || LauncherSettings.Load().NightMode != day)
                throw new Exception("Switch click did not update the thumb and persisted preference");
            switchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (EndPoint() != (day ? -40 : 0) || LauncherSettings.Load().NightMode == day || thumb.Background is not ImageBrush)
                throw new Exception("Rapid reversal did not restore the expected thumb and artwork");
            if (SystemParameters.ClientAreaAnimation && effects.Children.Count < 1)
                throw new Exception("Routed clicks should start two independent visual cues");
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(760) };
            timer.Tick += (_,_) => { timer.Stop(); frame.Continue=false; };
            timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
            if (effects.Children.Count != 0 || thumbMotion.X != EndPoint()) throw new Exception("Motion did not settle");
            var wheelBounds = Bounds(sidebar);
            if (sidebar.Visibility != Visibility.Visible || wheel.ActualWidth <= 0 || wheelButtons.Length != 7 ||
                new FrameworkElement[]{terminal,catalogue,switchButton,settingButton}.Any(p => Bounds(p).IntersectsWith(wheelBounds)))
                throw new Exception("The wheel needs a dedicated lane");
            if (new[]{Bounds(terminal),Bounds(catalogue),wheelBounds}.Min(r=>r.Top)>111)
                throw new Exception("Content or navigation must occupy the upper workspace");
            bool horizontal = wheel.ActualWidth > wheel.ActualHeight;
            orientations.Add(horizontal);
            var scroll = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,-120)
                { RoutedEvent = System.Windows.Input.Mouse.MouseWheelEvent };
            var button = wheelButtons[0];
            double Position() => horizontal ? Canvas.GetLeft(button) : Canvas.GetTop(button);
            double initialPosition = Position();
            button.RaiseEvent(scroll);
            System.Threading.Thread.Sleep(20);
            typeof(MainWindow).GetMethod("SideRenderTick",flags)!.Invoke(window,[null,EventArgs.Empty]);
            if (!scroll.Handled || Position() == initialPosition) throw new Exception("Wheel input did not rotate the buttons");
            typeof(MainWindow).GetMethod("StopSideRenderLoop",flags)!.Invoke(window,null);
            typeof(MainWindow).GetMethod("SetSideAngle",flags)!.Invoke(window,[Math.PI]);
            foreach (var b in wheelButtons) b.BeginAnimation(UIElement.OpacityProperty,null);
            root.UpdateLayout();
            var image=new RenderTargetBitmap(1200,786,96,96,PixelFormats.Pbgra32);image.Render(root);
            var slider = Bounds(switchHost);
            var sliderCrop = new CroppedBitmap(image,new Int32Rect((int)slider.X,(int)slider.Y,(int)slider.Width,(int)slider.Height));
            var sliderPng = new PngBitmapEncoder(); sliderPng.Frames.Add(BitmapFrame.Create(sliderCrop));
            using (var output = File.Create(Path.Combine(args[0],$"{id}-{(day ? "day" : "night")}-slider.png"))) sliderPng.Save(output);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream=File.Create(Path.Combine(args[0],id+(day?"-day":"-night")+".png"));encoder.Save(stream);
            Console.WriteLine($"Rendered {id} {day}");
        }
        if (orientations.Count != 2) throw new Exception("Expected both wheel orientations across the designs");
        Console.WriteLine("Original restored");app.Shutdown();
    }
}
