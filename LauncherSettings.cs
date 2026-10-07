using System.IO;
using System.Text.Json;

namespace K_launcher;

/// <summary>启动器设置持久化（~/.dsh/launcher-settings.json，读写失败静默降级为默认值）。</summary>
public sealed class LauncherSettings
{
    public bool NightMode { get; set; } = true;        // 默认夜间（保持现有首次启动观感）
    public bool AutoOpenBrowser { get; set; } = true;  // web 就绪后自动打开浏览器（默认开，保持"点启动即开一个页面"的习惯）
    public int LastMode { get; set; } = 0;             // 上次使用的侧栏模式序号
    public bool OrbEnabled { get; set; } = false;      // 悬浮球开关（托盘菜单切换；主窗隐藏时显示）
    public double OrbX { get; set; } = -1;             // 悬浮球位置（<0 = 默认右下角）
    public double OrbY { get; set; } = -1;
    public double OrbSize { get; set; } = 64;          // 悬浮球直径（px）

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 设置文件路径：环境变量 DSH_HOME 存在时取其下的 launcher-settings.json，
    /// 否则用 %USERPROFILE%\.dsh\launcher-settings.json。
    /// </summary>
    private static string SettingsPath
    {
        get
        {
            string home = Environment.GetEnvironmentVariable("DSH_HOME") ?? "";
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
            return Path.Combine(home, "launcher-settings.json");
        }
    }

    /// <summary>读取设置；文件缺失/损坏/任何异常一律返回默认值，不抛。</summary>
    public static LauncherSettings Load()
    {
        try
        {
            string path = SettingsPath;
            if (!File.Exists(path))
                return new LauncherSettings();
            string text = File.ReadAllText(path);
            return JsonSerializer.Deserialize<LauncherSettings>(text, JsonOptions) ?? new LauncherSettings();
        }
        catch
        {
            return new LauncherSettings();
        }
    }

    /// <summary>原子写（先写 tmp 再 Move），任何失败静默吞掉。</summary>
    public void Save()
    {
        try
        {
            string path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 设置保存失败不影响主流程
        }
    }
}
