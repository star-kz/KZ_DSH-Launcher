using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
// 消歧：项目全局 using 了 WinForms，统一走 WPF 类型
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Orientation = System.Windows.Controls.Orientation;

namespace K_launcher;

/// <summary>
/// 推荐插件/技能多选安装窗（轮盘第 6/7 位按钮打开）。
/// 数据源：程序旁的 bundle-manifest.json（打包清单，构建时部署），
/// 规格与 bundled 明细回退到 &lt;DSH根&gt;\bundled\manifest.json（打包产物）。
/// 语义与安装器一致：已存在跳过、绝不覆盖；用户删掉的东西不会强行装回——
/// 本窗是唯一的"主动装回"入口。
/// </summary>
public sealed class RecommendedPickerWindow : Window
{
    private static readonly FontFamily RoundFont = new("幼圆, Microsoft YaHei UI");

    private sealed record RecItem(string Name, string Source, string Spec, bool Installed)
    {
        public bool Installed { get; set; } = Installed;
    }

    private readonly MainWindow _main;
    private readonly bool _plugins;   // true=推荐插件 / false=推荐技能
    private readonly List<(RecItem Item, CheckBox Box)> _rows = new();
    private readonly StackPanel _list;
    private readonly TextBlock _status;
    private readonly Button _installBtn;

    public RecommendedPickerWindow(MainWindow main, bool plugins)
    {
        _main = main;
        _plugins = plugins;

        Title = plugins ? "推荐插件" : "推荐技能";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = main;
        Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x26));
        ResizeMode = ResizeMode.NoResize;

        var root = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 14, 18, 14),
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x8B, 0x5C, 0xF6)),
            BorderThickness = new Thickness(1),
        };
        var stack = new StackPanel();
        root.Child = stack;

        stack.Children.Add(new TextBlock
        {
            Text = plugins ? "推荐插件（多选安装）" : "推荐技能（多选安装）",
            FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = RoundFont,
            Foreground = new SolidColorBrush(Color.FromRgb(0xEA, 0xEA, 0xF2)),
        });
        stack.Children.Add(new TextBlock
        {
            Text = plugins
                ? "来自安装包推荐清单。已安装的显示为灰；只装你勾选的，绝不强塞。"
                : "来自安装包推荐清单（本地副本，离线可装）。已安装的显示为灰；只装你勾选的。",
            FontSize = 11, FontFamily = RoundFont, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB4)),
            Margin = new Thickness(0, 4, 0, 10),
        });

        var scroller = new ScrollViewer { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _list = new StackPanel();
        scroller.Content = _list;
        stack.Children.Add(scroller);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var selAll = MakeBtn("全选未安装");
        selAll.Click += (_, _) => { foreach (var r in _rows) if (!r.Item.Installed) r.Box.IsChecked = true; };
        var selNone = MakeBtn("全不选");
        selNone.Click += (_, _) => { foreach (var r in _rows) r.Box.IsChecked = false; };
        _installBtn = MakeBtn("安装选中", accent: true);
        _installBtn.Click += async (_, _) => await InstallSelectedAsync();
        btnRow.Children.Add(selAll);
        btnRow.Children.Add(selNone);
        btnRow.Children.Add(_installBtn);
        stack.Children.Add(btnRow);

        _status = new TextBlock
        {
            FontSize = 11, FontFamily = RoundFont, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB4)),
            Margin = new Thickness(0, 8, 0, 0),
        };
        stack.Children.Add(_status);

        Content = root;
        Loaded += (_, _) => Populate();
    }

    private static Button MakeBtn(string text, bool accent = false)
    {
        return new Button
        {
            Content = text,
            FontSize = 12,
            FontFamily = RoundFont,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 8, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Foreground = new SolidColorBrush(accent ? Colors.White : Color.FromRgb(0xEA, 0xEA, 0xF2)),
            Background = new SolidColorBrush(accent ? Color.FromRgb(0x8B, 0x5C, 0xF6) : Color.FromArgb(0x22, 0x8B, 0x5C, 0xF6)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x8B, 0x5C, 0xF6)),
            BorderThickness = new Thickness(1),
        };
    }

    // ---------------------------------------------------------------
    // 数据装载
    // ---------------------------------------------------------------
    private void Populate()
    {
        _rows.Clear();
        _list.Children.Clear();
        var paths = _main.Paths;
        if (paths is null)
        {
            _status.Text = "DSH 路径未就绪。";
            return;
        }
        try
        {
            foreach (var item in LoadItems(paths))
            {
                var cb = new CheckBox
                {
                    FontFamily = RoundFont,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(item.Installed ? Color.FromRgb(0x66, 0x6A, 0x74) : Color.FromRgb(0xEA, 0xEA, 0xF2)),
                    Margin = new Thickness(0, 3, 0, 3),
                    IsEnabled = !item.Installed,
                    IsChecked = false,
                };
                var tag = item.Source switch
                {
                    "copy" => "本地",
                    "remote" => "联网",
                    _ => item.Source,
                };
                cb.Content = item.Name + (item.Installed ? "（已安装）" : "（" + tag + "）");
                _rows.Add((item, cb));
                _list.Children.Add(cb);
            }
            if (_rows.Count == 0) _status.Text = "推荐清单为空（bundle-manifest.json 缺失或无对应条目）。";
            else _status.Text = "共 " + _rows.Count + " 项，其中未安装 " + _rows.Count(r => !r.Item.Installed) + " 项。";
        }
        catch (Exception ex)
        {
            _status.Text = "读取推荐清单失败: " + ex.Message;
        }
    }

    private List<RecItem> LoadItems(DshPaths paths)
    {
        if (_plugins) return LoadPluginItems(paths);
        // 技能：bundle-manifest 的 skillGroups 分组打平
        var (srcManifest, _) = LoadSourceManifest(paths);
        var result = new List<RecItem>();
        if (srcManifest?.skillGroups is { } groups)
            foreach (var g in groups)
                foreach (var name in g.Value)
                    result.Add(new RecItem(name, "copy", "", Directory.Exists(Path.Combine(paths.SkillsDir, name))));
        return result;
    }

    private List<RecItem> LoadPluginItems(DshPaths paths)
    {
        var result = new List<RecItem>();
        var (srcManifest, bundledManifest) = LoadSourceManifest(paths);
        var bundledByName = new Dictionary<string, (string Source, string Spec, string Version)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in bundledManifest.plugins)
            bundledByName[p.Name] = (p.Source, p.Spec, p.Version);

        string SpecOf(string name)
        {
            if (bundledByName.TryGetValue(name, out var b) && !string.IsNullOrWhiteSpace(b.Spec)) return b.Spec;
            // 回退：本机 profile 的 dependencies
            try
            {
                var pj = Path.Combine(paths.ProfileWeb, "package.json");
                if (File.Exists(pj))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(pj));
                    if (doc.RootElement.TryGetProperty("dependencies", out var deps) &&
                        deps.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString() ?? "";
                }
            }
            catch { }
            return "";
        }

        foreach (var name in srcManifest.plugins.Concat(bundledManifest.plugins.Select(p => p.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string spec = SpecOf(name);
            bool installed = File.Exists(Path.Combine(paths.ProfileWeb, "node_modules", name.Replace('/', '\\'), "package.json"));
            bool hasBundled = Directory.Exists(Path.Combine(paths.Root, "bundled", "plugins", "node_modules", name.Replace('/', '\\')));
            string source;
            if (spec.StartsWith("link:", StringComparison.OrdinalIgnoreCase) || spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                source = "copy";
            else if (bundledByName.TryGetValue(name, out var b) && b.Source.Length > 0)
                source = b.Source;
            else
                source = hasBundled ? "copy" : (spec.Length > 0 ? "remote" : "copy");
            if (source == "copy" && !hasBundled && !installed) source = "remote";   // 本地副本缺失就退化联网
            result.Add(new RecItem(name, source, spec, installed));
        }
        return result;
    }

    /// <summary>读两份清单：源码清单（程序旁 bundle-manifest.json）与打包产物（&lt;根&gt;\bundled\manifest.json），各自可缺席。</summary>
    private static (SourceManifest Src, BundledManifest Bundled) LoadSourceManifest(DshPaths paths)
    {
        var src = new SourceManifest();
        var bundled = new BundledManifest();
        string srcFile = Path.Combine(AppContext.BaseDirectory, "bundle-manifest.json");
        if (!File.Exists(srcFile)) srcFile = Path.Combine(paths.Root, "bundle-manifest.json");   // 兼容旧布局
        try
        {
            if (File.Exists(srcFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(srcFile));
                var rootEl = doc.RootElement;
                if (rootEl.TryGetProperty("plugins", out var ps) && ps.ValueKind == JsonValueKind.Array)
                    foreach (var p in ps.EnumerateArray())
                        if (p.ValueKind == JsonValueKind.String) src.plugins.Add(p.GetString()!);
                if (rootEl.TryGetProperty("skillGroups", out var sg) && sg.ValueKind == JsonValueKind.Object)
                    foreach (var g in sg.EnumerateObject())
                        if (g.Value.ValueKind == JsonValueKind.Array)
                            src.skillGroups[g.Name] = g.Value.EnumerateArray()
                                .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
            }
        }
        catch { }
        try
        {
            string bf = Path.Combine(paths.Root, "bundled", "manifest.json");
            if (File.Exists(bf))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(bf));
                if (doc.RootElement.TryGetProperty("plugins", out var ps) && ps.ValueKind == JsonValueKind.Array)
                    foreach (var p in ps.EnumerateArray())
                    {
                        string n = p.TryGetProperty("name", out var ne) ? ne.GetString() ?? "" : "";
                        if (n.Length == 0) continue;
                        bundled.plugins.Add((n,
                            p.TryGetProperty("source", out var se) ? se.GetString() ?? "" : "",
                            p.TryGetProperty("spec", out var sp) ? sp.GetString() ?? "" : "",
                            p.TryGetProperty("version", out var ve) ? ve.GetString() ?? "" : ""));
                    }
            }
        }
        catch { }
        return (src, bundled);
    }

    private sealed class SourceManifest
    {
        public List<string> plugins = new();
        public Dictionary<string, List<string>> skillGroups = new();
    }

    private sealed class BundledManifest
    {
        public List<(string Name, string Source, string Spec, string Version)> plugins = new();
    }

    // ---------------------------------------------------------------
    // 安装执行（接入主窗口 Op 系统：进度条 + 取消按钮 + 禁用其他按钮，与下载插件/技能一致）
    // ---------------------------------------------------------------
    private async Task InstallSelectedAsync()
    {
        var picked = _rows.Where(r => !r.Item.Installed && r.Box.IsChecked == true).ToList();
        if (picked.Count == 0)
        {
            _status.Text = "没有勾选任何未安装项。";
            return;
        }
        // 本窗按钮全部禁用（取消走主窗口的取消按钮）
        foreach (var (_, box) in _rows) box.IsEnabled = false;
        _installBtn.IsEnabled = false;
        var ctOrNull = _main.BeginSharedOp("安装推荐" + (_plugins ? "插件" : "技能"));
        if (ctOrNull is null)
        {
            // 主窗口正在更新/安装——不开第二个共享任务（并发 pnpm 会双败）
            _status.Text = "主窗口正忙，请稍后再试。";
            foreach (var (row, box) in _rows) box.IsEnabled = !row.Installed;
            _installBtn.IsEnabled = true;
            return;
        }
        var ct = ctOrNull.Value;
        int ok = 0, fail = 0;
        bool cancelled = false;
        try
        {
            foreach (var (item, _) in picked)
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                _status.Text = "正在安装 " + item.Name + " ...";
                try
                {
                    bool success = _plugins ? await InstallPluginAsync(item) : InstallSkill(item);
                    if (success) { ok++; item.Installed = true; }
                    else fail++;
                }
                catch (Exception ex)
                {
                    fail++;
                    _main.Append("!! [推荐安装] " + item.Name + " 失败: " + ex.Message + "\n");
                }
            }
        }
        finally
        {
            _main.EndSharedOp(ct.IsCancellationRequested);
        }
        _main.Append("[推荐安装] 完成：成功 " + ok + "，失败 " + fail + (cancelled ? "，已取消剩余 " + (picked.Count - ok - fail) + " 项" : "") + "。\n");
        foreach (var (row, box) in _rows) box.IsEnabled = !row.Installed;
        _installBtn.IsEnabled = true;
        Populate();   // 刷新安装状态显示
        _status.Text = (cancelled ? "已取消。" : "完成。") + "成功 " + ok + " 项" + (fail > 0 ? "，失败 " + fail + " 项（详见主窗口日志）" : "") + (ok > 0 ? "。新装插件在 DSH 下次启动时生效。" : "");
    }

    /// <summary>技能：bundled 副本拷贝（已存在跳过）。</summary>
    private bool InstallSkill(RecItem item)
    {
        var paths = _main.Paths!;
        string src = Path.Combine(paths.Root, "bundled", "skills", item.Name);
        string dst = Path.Combine(paths.SkillsDir, item.Name);
        if (Directory.Exists(dst)) return true;
        if (!Directory.Exists(src))
        {
            _main.Append("!! [推荐安装] 技能 " + item.Name + " 的本地副本缺失（bundled\\skills），无法离线安装。\n");
            return false;
        }
        CopyTree(src, dst);
        _main.Append("[推荐安装] 技能 " + item.Name + " 已安装。\n");
        return true;
    }

    /// <summary>插件：copy=bundled 拷贝+登记；remote=联网（复用主窗口完整安装管线）。</summary>
    private async Task<bool> InstallPluginAsync(RecItem item)
    {
        var paths = _main.Paths!;
        switch (item.Source)
        {
            case "copy":
            {
                string src = Path.Combine(paths.Root, "bundled", "plugins", "node_modules", item.Name.Replace('/', '\\'));
                string dst = Path.Combine(paths.ProfileWeb, "node_modules", item.Name.Replace('/', '\\'));
                if (!Directory.Exists(src))
                {
                    _main.Append("!! [推荐安装] " + item.Name + " 的 bundled 副本缺失，无法离线安装。\n");
                    return false;
                }
                CopyTree(src, dst);
                // copy 类插件登记为 link: 绝对路径（正斜杠，指向安装目录里的 bundled 副本），禁止裸版本号——
                // @k-launcher/* 等本地包不在 npm registry，裸版本号会让后续任何 pnpm add 的全树解析 404。
                string linkSpec = "link:" + Path.GetFullPath(src).Replace('\\', '/');
                _main.EnsureDependencyRegistered(item.Name, linkSpec);
                _main.EnsureBundleRegistered(item.Name);
                _main.Append("[推荐安装] 插件 " + item.Name + " 已从本地副本安装并登记。\n");
                return true;
            }
            default:   // remote：联网安装，走主窗口完整管线（含兼容豁免/构建放行）
            {
                string spec = item.Spec;
                if (spec.Length == 0) { _main.Append("!! [推荐安装] " + item.Name + " 无可用来源规格。\n"); return false; }
                // 仅严格 semver 拼 name@ver；github:/dist-tag（beta 等）/其它形态原样透传——
                // name@beta 语义偏移、name@git+... 直接非法
                string installSpec = System.Text.RegularExpressions.Regex.IsMatch(spec, @"^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.\-]+)?$")
                    ? item.Name + "@" + spec
                    : spec;
                int code = await _main.InstallPluginFromPickerAsync(installSpec);
                _main.Append("[推荐安装] 插件 " + item.Name + "（联网）" + (code == 0 ? "安装完成。\n" : "安装失败 exit " + code + "。\n"));
                return code == 0;
            }
        }
    }

    /// <summary>逐文件复制（不删除目标已有内容；与安装器"已存在跳过"不同，这里目标目录此时一定不存在——存在已在 Installed 处拦下）。</summary>
    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.GetDirectories(src))
            CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
