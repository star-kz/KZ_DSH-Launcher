using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
namespace K_launcher;

/// <summary>
/// 当前列表模式：DSH版本（默认）/ DSH插件。
/// </summary>
public enum CurrentModeCollection
{
    DSH版本 = 0,
    DSH插件 = 1,
    /// <summary>在 GitHub 搜索带 dsh-plugin 主题的插件，可分页加载、搜索、下载安装。</summary>
    插件获取 = 2,
    /// <summary>管理 ~/.dsh/skills/ 下已安装的技能。</summary>
    技能 = 3,
    /// <summary>在 GitHub 搜索带 agent-skills 主题的技能，可分页加载、搜索、克隆安装。</summary>
    获取技能 = 4
}


/// <summary>
/// 一个已安装的 DSH 插件（profiles\web\package.json 的 dependencies）。
/// </summary>
public sealed class PluginInfo
{
    public string Name = "";
    public string Spec = "";
    public string InstalledVersion = "";
    public string? LatestVersion;
    public bool IsLocal;
    public bool IsGithub;
    /// <summary>插件是否处于“开启”状态（false=已在 cordis.patch.yml 中被禁用）。</summary>
    public bool IsEnabled = true;
    /// <summary>插件在 Cordis Loader 里的挂载入口 id（取自其 bundle patch 的 insert 条目）。</summary>
    public List<string> EntryIds = new();

    public bool HasUpdate =>
        !string.IsNullOrEmpty(LatestVersion) &&
        !string.IsNullOrEmpty(InstalledVersion) &&
        DshPluginService.SemVerNewer(LatestVersion!, InstalledVersion);

    /// <summary>能否切换开启/禁用（拿不到入口 id 就无从禁用）。</summary>
    public bool CanToggle => EntryIds.Count > 0;

    public string MainText => Name + " " + InstalledVersion;
    public string? UpdateSuffix => HasUpdate ? "（有新版本 " + LatestVersion + "）" : null;
}

/// <summary>
/// 右侧 ListBox 的统一条目：Text=主文字（版本或“插件名+版本”），Suffix=末尾新版本提示（蓝色），
/// State=Default(白)/Enabled(绿)/Disabled(红)，Plugin 仅插件条目有值。
/// </summary>
public sealed class UiItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // 全属性带通知：RenumberRemoteItems 改写 Text、翻页改写 Suffix/State 时 UI 立即刷新（不再靠布局时序碰运气）
    private string _text = "";
    public string Text { get => _text; set { if (_text == value) return; _text = value; Notify(nameof(Text)); } }

    private string? _suffix;
    public string? Suffix { get => _suffix; set { if (_suffix == value) return; _suffix = value; Notify(nameof(Suffix)); } }

    private string _state = "Default";
    public string State { get => _state; set { if (_state == value) return; _state = value; Notify(nameof(State)); } }

    public PluginInfo? Plugin { get; set; }
    public string? GithubUrl { get; set; }

    /// <summary>技能条目：技能目录名（非技能条目为 null）。</summary>
    public string? SkillName { get; set; }
    /// <summary>技能条目：目录内含 SKILL.md 即启用；被改名为 SKILL.md.disabled 即禁用。</summary>
    public bool SkillEnabled { get; set; } = true;

    /// <summary>条目类型图标（卡片模板左侧）：🏷版本 / 🧩已装插件 / 🌐远程 / 🌙技能。</summary>
    public string Icon { get; set; } = "";

    /// <summary>是否可展开查看介绍（插件类条目为 true；版本条目为 false）。</summary>
    public bool CanExpand { get; set; }

    /// <summary>远程插件来自 GitHub 搜索返回的仓库简介（介绍文本兜底）。</summary>
    public string? RemoteDesc { get; set; }

    private string? _desc;
    /// <summary>展开后显示的介绍文本；null = 尚未加载。</summary>
    public string? Desc
    {
        get => _desc;
        set
        {
            if (_desc == value) return;
            _desc = value;
            Notify(nameof(Desc));
        }
    }

    /// <summary>介绍正在异步加载中（防重入）。</summary>
    public bool DescLoading;

    /// <summary>远程列表中的稳定序号；0 表示非远程条目或尚未分配。</summary>
    public int Serial;

    public const string DshGithubRepo = "https://github.com/deepseek-ai/deepseek-harness";

    public static UiItem Version(string v) => new() { Text = v, GithubUrl = DshGithubRepo, Icon = "\uE8EC" };
    public static UiItem PluginItem(PluginInfo p) => new()
    {
        Text = p.MainText,
        Suffix = p.UpdateSuffix,
        State = p.IsEnabled ? "Enabled" : "Disabled",
        Plugin = p,
        GithubUrl = p.IsGithub ? DshPluginService.ToGithubUrl(p.Spec) : null,
        CanExpand = true,
        Icon = "\uEA86"
    };
    public static UiItem Remote(RemotePluginInfo r, int serial = 0) => new()
    {
        Text = r.FullName,
        Suffix = "⭐ " + r.Stars,
        State = "Default",
        GithubUrl = r.HtmlUrl,
        CanExpand = true,
        RemoteDesc = r.Description,
        Serial = serial,
        Icon = "\uE774",
        Plugin = new PluginInfo { Name = r.FullName, Spec = "github:" + r.FullName, IsGithub = true }
    };

    /// <summary>已安装技能条目（~/.dsh/skills/ 下的一个目录）。</summary>
    public static UiItem Skill(string name, bool enabled = true) => new()
    {
        Text = name,
        State = enabled ? "Enabled" : "Disabled",
        Suffix = enabled ? null : "已禁用",
        SkillName = name,
        SkillEnabled = enabled,
        CanExpand = true,
        GithubUrl = "https://github.com/search?q=" + Uri.EscapeDataString(name) + "&type=repositories",
        Icon = "\uE946",
        Plugin = new PluginInfo { Name = name, Spec = "local:" + name, IsLocal = true }
    };

    /// <summary>骨架屏占位条目（加载中显示，State=Skeleton 触发模板的微光占位条）。</summary>
    public static UiItem SkeletonItem() => new() { State = "Skeleton" };
}

/// <summary>GitHub 搜索返回的一个 dsh-plugin 主题仓库。</summary>
public sealed class RemotePluginInfo
{
    public string FullName = "";
    public string HtmlUrl = "";
    public string Description = "";
    public int Stars;

    public string Owner => FullName.Contains('/') ? FullName[..FullName.IndexOf('/')] : FullName;
    public string Repo => FullName.Contains('/') ? FullName[(FullName.IndexOf('/') + 1)..] : FullName;
}


public static class DshPluginService
{
    private static readonly string[] CoreBundles =
    {
        "@deepseek-ai/dsh-base",
        "@deepseek-ai/dsh-web-app"
    };

    /// <summary>
    /// 扫描 profile web 的 package.json dependencies，得到已安装插件列表。
    /// </summary>
    public static List<PluginInfo> ScanPlugins(DshPaths paths)
    {
        var list = new List<PluginInfo>();
        string pkgPath = Path.Combine(paths.ProfileWeb, "package.json");
        if (!File.Exists(pkgPath)) return list;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(pkgPath));
        }
        catch
        {
            return list;
        }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("dependencies", out JsonElement deps) ||
                deps.ValueKind != JsonValueKind.Object)
                return list;

        // cordis.patch.yml 只读一次（perf P2-3）：循环内逐插件重读会把 N 个插件放大成 N+1 次文件 IO
        HashSet<string> disabledIds = ReadDisabledIds(paths);

        foreach (JsonProperty prop in deps.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(prop.Name) || CoreBundles.Contains(prop.Name))
                continue;

            var info = new PluginInfo { Name = prop.Name, Spec = prop.Value.ToString() };
            info.InstalledVersion = ReadInstalledVersion(paths, info.Name) ?? "未知";

            string s = info.Spec.Trim().ToLowerInvariant();
            info.IsLocal = s.StartsWith("file:") || s.StartsWith("link:") || s.StartsWith("workspace:");
            info.IsGithub = s.StartsWith("github:") || s.StartsWith("gh:") || s.Contains("github.com");

            info.EntryIds = GetPluginEntryIds(paths, info.Name);
            info.IsEnabled = IsPluginEnabled(info, disabledIds);

            list.Add(info);
        }

            return list;
        }
    }

    /// <summary>
    /// 扫描 ~/.dsh/skills/ 下的已安装技能（每个子目录即一个技能）。
    /// </summary>
    public static List<string> ScanSkills(DshPaths paths)
    {
        var list = new List<string>();
        try
        {
            if (string.IsNullOrWhiteSpace(paths.SkillsDir) || !Directory.Exists(paths.SkillsDir))
                return list;
            foreach (string dir in Directory.EnumerateDirectories(paths.SkillsDir))
            {
                string name = Path.GetFileName(dir);
                if (!string.IsNullOrWhiteSpace(name) && !name.StartsWith("."))
                    list.Add(name);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // 忽略目录读取错误
        }
        return list;
    }

    /// <summary>扫描技能并带启用状态：含 SKILL.md=启用；SKILL.md 被改名为 .disabled=禁用；都没有按启用显示。</summary>
    public static List<(string Name, bool Enabled)> ScanSkillsWithState(DshPaths paths)
    {
        var list = new List<(string Name, bool Enabled)>();
        try
        {
            if (string.IsNullOrWhiteSpace(paths.SkillsDir) || !Directory.Exists(paths.SkillsDir))
                return list;
            foreach (string dir in Directory.EnumerateDirectories(paths.SkillsDir))
            {
                string name = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith(".")) continue;
                bool enabled = File.Exists(Path.Combine(dir, "SKILL.md"))
                    || !File.Exists(Path.Combine(dir, "SKILL.md.disabled"));
                list.Add((name, enabled));
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch { }
        return list;
    }

    /// <summary>启用/禁用技能：DSH 只发现含 SKILL.md 的目录，禁用即改名为 SKILL.md.disabled（可逆，不动内容）。</summary>
    public static void SetSkillEnabled(DshPaths paths, string name, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("技能名不合法: " + name);
        string dir = Path.Combine(paths.SkillsDir, name);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("技能目录不存在: " + name);
        string md = Path.Combine(dir, "SKILL.md");
        string mdOff = Path.Combine(dir, "SKILL.md.disabled");
        if (enabled)
        {
            if (File.Exists(mdOff) && !File.Exists(md)) File.Move(mdOff, md);
        }
        else
        {
            if (File.Exists(md)) File.Move(md, mdOff);
        }
    }

    /// <summary>删除技能：整个目录移入系统回收站（可还原，比直接删安全）。</summary>
    public static void DeleteSkill(DshPaths paths, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("技能名不合法: " + name);
        string dir = Path.Combine(paths.SkillsDir, name);
        if (!Directory.Exists(dir)) return;
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
            dir,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    // 共享 HttpClient（逐次 new 会累积 TIME_WAIT 连接）；超时统一 30s，Accept 头分纯文本/JSON 两档
    private static readonly HttpClient SharedHttp = CreateGitHubClient(false);
    private static readonly HttpClient SharedHttpJson = CreateGitHubClient(true);

    private static HttpClient CreateGitHubClient(bool acceptJson)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DSH-Launcher/1.0");
        if (acceptJson)
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>取共享 GitHub 客户端（调用方切勿 dispose）；timeoutSeconds 形参仅为兼容旧签名保留。</summary>
    private static HttpClient NewGitHubClient(double timeoutSeconds, bool acceptJson = false)
        => acceptJson ? SharedHttpJson : SharedHttp;

    /// <summary>
    /// 逐插件检查最新版本：本地插件跳过；GitHub 链接查 GitHub releases/tags；其余查 npm registry。
    /// </summary>
    public static async Task ResolveLatestVersionsAsync(DshPaths paths, List<PluginInfo> plugins, Action<string>? log)
    {
        var http = NewGitHubClient(20);
        // 并发限流 4（照抄 PluginHealthService.CheckAsync 模式）：N 个插件从串行 N 轮进程/HTTP 往返降为并行；
        // log 回调为 MainWindow.Append（lock + Dispatcher.BeginInvoke），并发调用安全
        using var sem = new SemaphoreSlim(4);
        var tasks = plugins.Where(p => !p.IsLocal).Select(p => Task.Run(async () =>
        {
            try
            {
                await sem.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (p.IsGithub)
                    {
                        (string owner, string repo)? repo = ParseGithub(p.Spec);
                        p.LatestVersion = repo is null ? null : await GithubLatestAsync(http, repo.Value.owner, repo.Value.repo).ConfigureAwait(false);
                    }
                    else
                    {
                        p.LatestVersion = await NpmLatestAsync(paths, p.Name).ConfigureAwait(false);
                    }
                }
                finally { sem.Release(); }
            }
            catch (Exception ex)
            {
                log?.Invoke("  !! 检查 " + p.Name + " 最新版本失败: " + ex.Message + "\n");
            }
        })).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static string? ReadInstalledVersion(DshPaths paths, string name)
    {
        string rel = name.Replace('/', Path.DirectorySeparatorChar);
        string pkg = Path.Combine(paths.ProfileWeb, "node_modules", rel, "package.json");
        return DshPaths.ReadVersion(pkg);
    }

    /// <summary>
    /// 插件开关机制（来自 DSH 本地文件）：
    ///   profiles\web\cordis.patch.yml 是一个顶层 YAML 数组的“patch 层”，
    ///   注释里明确写着它支持 “id-targeted ... disables”。也就是往这个文件里写
    ///   “&lt;code&gt;- id: 插件入口id&lt;/code&gt; + &lt;code&gt;disabled: true&lt;/code&gt;” 即禁用该插件，
    ///   移除该条目即开启。插件的“入口 id”来自插件自己的 bundle patch（package.json 的
    ///   dsh.bundle.patch → cordis.patch.yml）里的 insert 条目（如 modlens → "modlens"、
    ///   billion-context-dsh → "compaction-acp"、dsh-free-search → "web-search-free"）。
    /// 这与 profile-boot 中 resolveTelemetryPatch 返回 { id, disabled: true } 的写法一致。
    /// </summary>

    /// <summary>定位插件安装目录下自己声明的 cordis.patch.yml（bundle patch）。</summary>
    private static string? ResolveBundlePatchFile(DshPaths paths, string name)
    {
        string rel = name.Replace('/', Path.DirectorySeparatorChar);
        string dir = Path.Combine(paths.ProfileWeb, "node_modules", rel);
        string pkg = Path.Combine(dir, "package.json");
        if (!File.Exists(pkg)) return null;

        string patchRel = "./cordis.patch.yml";
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(pkg));
            if (d.RootElement.TryGetProperty("dsh", out JsonElement dsh) && dsh.ValueKind == JsonValueKind.Object &&
                dsh.TryGetProperty("bundle", out JsonElement bundle) && bundle.ValueKind == JsonValueKind.Object &&
                bundle.TryGetProperty("patch", out JsonElement pp) && pp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(pp.GetString()))
            {
                patchRel = pp.GetString()!;
            }
        }
        catch { }

        string full = Path.GetFullPath(Path.Combine(dir, patchRel));
        return File.Exists(full) ? full : null;
    }

    /// <summary>提取插件 bundle patch 中所有 insert 条目的 id（即该插件在 Loader 里的挂载入口 id）。</summary>
    public static List<string> GetPluginEntryIds(DshPaths paths, string name)
    {
        var ids = new List<string>();
        string? patchFile = ResolveBundlePatchFile(paths, name);
        if (patchFile is null) return ids;

        string[] lines;
        try { lines = File.ReadAllLines(patchFile); }
        catch { return ids; }

        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("- insert:", StringComparison.Ordinal)) continue;
            for (i++; i < lines.Length; i++)
            {
                string s = lines[i];
                // 回到顶层（下一个顶层条目/键）就退出该 insert 块
                if (s.Length > 0 && s[0] != ' ' && s[0] != '\t') break;

                var m = Regex.Match(s, @"^\s*-\s*id:\s*(.*)$");
                if (!m.Success) continue;
                string id = m.Groups[1].Value.Trim().Trim('\'', '"', ' ');
                if (id.Length > 0 && !id.StartsWith("#")) ids.Add(id);
            }
        }

        return ids.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>从一行里解析出 “- id: xxx” 的 id（无则返回 null）。</summary>
    private static string? MatchRowId(string line)
    {
        var m = Regex.Match(line, @"^\s*-\s*id:\s*(.*)$");
        if (!m.Success) return null;
        string id = m.Groups[1].Value.Trim().Trim('\'', '"', ' ');
        return id.Length == 0 || id.StartsWith("#") ? null : id;
    }

    private static bool IsContinuation(string line) =>
        line.Length > 0 && (line[0] == ' ' || line[0] == '\t');

    /// <summary>判断 lines[i] 这个 “- id:” 行是否属于一条 disabled:true 记录。</summary>
    private static bool RowIsDisabled(IReadOnlyList<string> lines, int i)
    {
        for (int j = i + 1; j < lines.Count; j++)
        {
            string s = lines[j];
            if (s.TrimStart().StartsWith("- ", StringComparison.Ordinal)) return false;
            if (Regex.IsMatch(s, @"^\s*disabled:\s*true\s*$", RegexOptions.IgnoreCase)) return true;
            if (s.Length > 0 && s[0] != ' ' && s[0] != '\t') return false;
        }
        return false;
    }

    private static HashSet<string> ReadDisabledIdsFrom(IReadOnlyList<string> lines)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Count; i++)
        {
            string? id = MatchRowId(lines[i]);
            if (id is null) continue;
            if (RowIsDisabled(lines, i)) set.Add(id);
        }
        return set;
    }

    /// <summary>读 profiles\web\cordis.patch.yml 中当前被禁用（disabled:true）的入口 id 集合。</summary>
    public static HashSet<string> ReadDisabledIds(DshPaths paths)
    {
        string f = Path.Combine(paths.ProfileWeb, "cordis.patch.yml");
        var lines = new List<string>();
        if (File.Exists(f))
        {
            try { lines.AddRange(File.ReadAllLines(f, Encoding.UTF8)); }
            catch { }
        }
        return ReadDisabledIdsFrom(lines);
    }

    /// <summary>插件当前是否为开启状态（其任一入口 id 未被禁用即算开启）。</summary>
    public static bool IsPluginEnabled(DshPaths paths, PluginInfo p) =>
        IsPluginEnabled(p, ReadDisabledIds(paths));

    /// <summary>同上，但禁用集合由调用方预读（批量扫描时避免逐插件重读 cordis.patch.yml）。</summary>
    public static bool IsPluginEnabled(PluginInfo p, HashSet<string> disabledIds)
    {
        if (p.EntryIds.Count == 0) return true; // 拿不到入口 id 的按启用显示，但不可切换
        return p.EntryIds.Any(id => !disabledIds.Contains(id));
    }

    /// <summary>cordis.patch.yml 的进程内互斥：主题切换/插件启停/崩溃自愈三条写路径共用（跨进程靠原子写兜底）。</summary>
    private static readonly object s_patchFileLock = new();

    /// <summary>原子写 cordis.patch.yml：tmp + Move 替换，杜绝半截文件（web 起不来的 YAML 截断事故）。</summary>
    private static void WritePatchFileAtomic(string f, List<string> lines)
    {
        string tmp = f + "." + Environment.ProcessId + ".tmp";
        File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
        File.Move(tmp, f, overwrite: true);
    }

    /// <summary>在 cordis.patch.yml 里写入/移除 “- id + disabled:true” 来实现插件的禁用/开启。</summary>
    public static void SetPluginEnabled(DshPaths paths, PluginInfo p, bool enabled)
    {
        lock (s_patchFileLock)
        {
        string f = Path.Combine(paths.ProfileWeb, "cordis.patch.yml");
        var lines = new List<string>();
        if (File.Exists(f))
        {
            // 读失败（文件被占用/损坏）必须抛给调用方——按"空文件"继续写回会把其它插件的
            // 禁用条目、ui-theme 条目、dsh 的 insert 补丁全部抹掉（崩溃自愈路径最容易撞上占用）。
            try { lines.AddRange(File.ReadAllLines(f, Encoding.UTF8)); }
            catch (Exception ex) { throw new IOException("读取 cordis.patch.yml 失败（未做任何修改）: " + ex.Message, ex); }
        }
        if (lines.Count == 0) lines.Add("# dsh profile patch layer (managed by DSH-Launcher)");

        // 空数组标记 [] 与块式条目不能并存，先去掉；最终无条目时会再补回
        lines.RemoveAll(l => l.Trim() == "[]");

        // 移除本插件入口 id 已存在的 disabled:true 记录（开启时清掉；禁用时会按需再补）
        int i = 0;
        while (i < lines.Count)
        {
            string? id = MatchRowId(lines[i]);
            if (id is null || !p.EntryIds.Contains(id, StringComparer.Ordinal) || !RowIsDisabled(lines, i))
            {
                i++;
                continue;
            }
            lines.RemoveAt(i);                              // “- id: xxx” 行
            while (i < lines.Count && IsContinuation(lines[i]))
                lines.RemoveAt(i);                          // 其缩进续行（disabled: true 等）
        }

        if (!enabled)
        {
            var disabled = ReadDisabledIdsFrom(lines);
            foreach (string id in p.EntryIds)
            {
                if (disabled.Contains(id)) continue;
                lines.Add("- id: " + id);
                lines.Add("  disabled: true");
            }
        }

        // 仍为合法 YAML：没有任何条目时恢复为空数组 []
        if (!lines.Any(l => l.TrimStart().StartsWith("- ", StringComparison.Ordinal)))
            lines.Add("[]");

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        WritePatchFileAtomic(f, lines);
        }
    }

    /// <summary>
    /// 写入 WebUI 昼夜主题偏好：profiles\web\cordis.patch.yml 中 ui-theme 条目的 config.preference。
    /// dsh 0.1.7 起设置已从 ~/.dsh/settings.yaml 迁移进 profile 配置文档（cordis.patch.yml）；
    /// 旧的 settings.yaml 只在启动时被一次性导入后改名 .imported，继续写它不再生效。
    /// 返回 false 表示未能写入（调用方可回退旧路径）。
    /// </summary>
    public static bool SetWebUiThemePreference(DshPaths paths, bool daytime)
    {
        string pref = daytime ? "light" : "dark";
        string f = Path.Combine(paths.ProfileWeb, "cordis.patch.yml");
        lock (s_patchFileLock)
        {
        List<string> lines;
        try
        {
            if (!File.Exists(f)) return false;
            lines = new List<string>(File.ReadAllLines(f, Encoding.UTF8));
        }
        catch { return false; }
        if (lines.Count == 0) return false;

        // 空数组标记 [] 与块式条目不能并存，先去掉（与 SetPluginEnabled 同规则）
        lines.RemoveAll(l => l.Trim() == "[]");

        int start = -1;
        for (int i = 0; i < lines.Count; i++)
            if (MatchRowId(lines[i]) == "ui-theme") { start = i; break; }

        if (start < 0)
        {
            lines.Add("- id: ui-theme");
            lines.Add("  name: \"@deepseek-ai/dsh-client-ui-theme\"");
            lines.Add("  config:");
            lines.Add("    preference: " + pref);
        }
        else
        {
            int end = start + 1;
            while (end < lines.Count && IsContinuation(lines[end])) end++;
            int configLine = -1, prefLine = -1;
            for (int i = start + 1; i < end; i++)
            {
                string t = lines[i].TrimStart();
                if (configLine < 0 && t.StartsWith("config:", StringComparison.Ordinal)) { configLine = i; continue; }
                if (configLine >= 0 && t.StartsWith("preference:", StringComparison.Ordinal)) { prefLine = i; break; }
            }
            if (prefLine >= 0)
            {
                string indent = lines[prefLine][..(lines[prefLine].Length - lines[prefLine].TrimStart().Length)];
                lines[prefLine] = indent + "preference: " + pref;
            }
            else if (configLine >= 0)
            {
                lines.Insert(configLine + 1, "    preference: " + pref);
            }
            else
            {
                lines.Insert(end, "  config:");
                lines.Insert(end + 1, "    preference: " + pref);
            }
        }

        try { WritePatchFileAtomic(f, lines); return true; }
        catch { return false; }
        }
    }

    /// <summary>从 dsh web 启动失败输出中解析导致插件树加载失败的插件包名。</summary>
    public static string? ParseBootFailurePackage(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var m = Regex.Match(output, @"failed to apply loader entry\s+\S+\s+\(([^)]+)\)");
        while (m.Success)
        {
            string pkg = m.Groups[1].Value.Trim();
            // 跳过 cordis:include 这类内部包装名，只取真正的 npm 包名条目
            if (!pkg.Contains("cordis:", StringComparison.Ordinal) &&
                (pkg.Contains("/", StringComparison.Ordinal) || pkg.StartsWith("@", StringComparison.Ordinal)))
            {
                return pkg;
            }
            m = m.NextMatch();
        }
        return null;
    }

    /// <summary>按包名禁用插件（自动读取其入口 id 并写入 cordis.patch.yml）。</summary>
    public static bool DisablePluginByName(DshPaths paths, string packageName, out string? error)
    {
        error = null;
        var ids = GetPluginEntryIds(paths, packageName);
        if (ids.Count == 0)
        {
            error = "未找到插件 " + packageName + " 的入口 id，无法写入禁用记录";
            return false;
        }
        var p = new PluginInfo { Name = packageName, EntryIds = ids };
        SetPluginEnabled(paths, p, false);
        return true;
    }

    /// <summary>命令行安全白名单：包名/版本/spec 只允许这些字符，杜绝命令行拼接注入。</summary>
    private static readonly Regex SafeTokenRe = new(@"^[A-Za-z0-9@/_.:+~#-]+$", RegexOptions.Compiled);
    public static bool IsSafeToken(string? s) => !string.IsNullOrEmpty(s) && SafeTokenRe.IsMatch(s);

    private static async Task<string?> NpmLatestAsync(DshPaths paths, string name)
    {
        if (!IsSafeToken(name)) return null;   // 注入防护：非法包名直接放弃查询
        var r = await RunCaptureAsync(
            paths.Node,
            "\"" + paths.NpmCli + "\" view \"" + name + "\" version",
            paths.Root,
            90_000).ConfigureAwait(false);

        if (r.Code != 0 || string.IsNullOrWhiteSpace(r.Output)) return null;

        string? first = r.Output.Split('\r', '\n')
            .Select(x => x.Trim())
            .FirstOrDefault(x => x.Length > 0);
        return NormalizeVersion(first);
    }

    private static (string owner, string repo)? ParseGithub(string spec)
    {
        var m = Regex.Match(spec,
            @"(?:github:|gh:|https?://github\.com/|git\+https?://github\.com/|git://github\.com/)(?<o>[A-Za-z0-9_.-]+)/(?<r>[A-Za-z0-9_.-]+?)(?:\.git)?(?:[#/?]|$)");
        if (!m.Success) return null;
        return (m.Groups["o"].Value, m.Groups["r"].Value);
    }

    public static string? ToGithubUrl(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var r = ParseGithub(spec);
        return r is null ? null : "https://github.com/" + r.Value.owner + "/" + r.Value.repo;
    }

    /// <summary>从 github 链接或 spec 解析 owner/repo（失败返回 null）。</summary>
    public static (string owner, string repo)? TryGetOwnerRepo(string? specOrUrl)
        => ParseGithub(specOrUrl ?? "");

    /// <summary>读取 GitHub 仓库的 package.json，返回 npm 包名与版本（用于优先从 registry 安装，避免 git 构建产物缺失）。</summary>
    public static async Task<(string? Name, string? Version)> FetchRepoPackageJsonAsync(string specOrUrl)
    {
        (string owner, string repo)? r = ParseGithub(specOrUrl);
        if (r is null) return (null, null);
        try
        {
            var http = NewGitHubClient(15);
            string json = await http.GetStringAsync(
                "https://raw.githubusercontent.com/" + r.Value.owner + "/" + r.Value.repo + "/HEAD/package.json").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            string? name = null, ver = null;
            if (doc.RootElement.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String)
                name = n.GetString();
            if (doc.RootElement.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String)
                ver = v.GetString();
            return (name, ver);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// 装前兼容性预检（仅提示，不再拦截安装）：拉取目标包 package.json，检查
    /// 1) peerDependencies 里非 optional 的 @deepseek-ai/* 版本范围是否覆盖当前 dsh；
    /// 2) dsh.client.inject 声明的客户端包在当前安装里是否存在。
    /// 返回 null = 无问题；否则返回一段中文兼容性提示（调用方打印后**继续安装**）。
    /// 用户明确要求：不适配也照装，只在终端给出提示。
    /// 网络/解析失败一律返回 null，绝不因预检故障干扰安装。
    /// </summary>
    public static async Task<string?> PreflightInstallCheckAsync(DshPaths paths, string spec)
    {
        try
        {
            string? json = await FetchPackageJsonAsync(spec).ConfigureAwait(false);
            if (json is null) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string dshVersion = paths.GetInstalledVersion() ?? "";
            var problems = new List<string>();

            // 1) peerDeps 闸门（只看非 optional 的 @deepseek-ai/*；optional 缺失不算不兼容）
            if (dshVersion.Length > 0
                && root.TryGetProperty("peerDependencies", out var peers) && peers.ValueKind == JsonValueKind.Object)
            {
                var optional = new HashSet<string>(StringComparer.Ordinal);
                if (root.TryGetProperty("peerDependenciesMeta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                    foreach (var m in meta.EnumerateObject())
                        if (m.Value.ValueKind == JsonValueKind.Object
                            && m.Value.TryGetProperty("optional", out var o) && o.ValueKind == JsonValueKind.True)
                            optional.Add(m.Name);

                foreach (var peer in peers.EnumerateObject())
                {
                    if (!peer.Name.StartsWith("@deepseek-ai/", StringComparison.Ordinal)) continue;
                    if (optional.Contains(peer.Name)) continue;
                    string? range = peer.Value.GetString();
                    if (string.IsNullOrWhiteSpace(range)) continue;
                    if (PluginHealthService.SemVerSatisfies(dshVersion, range) == false)
                        problems.Add(peer.Name + " 要求 " + range + "，当前 dsh 是 " + dshVersion);
                }
            }

            // 2) dsh.client.inject 声明的客户端包必须在当前安装里存在
            if (root.TryGetProperty("dsh", out var dsh) && dsh.ValueKind == JsonValueKind.Object
                && dsh.TryGetProperty("client", out var client) && client.ValueKind == JsonValueKind.Object
                && client.TryGetProperty("inject", out var inject) && inject.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in inject.EnumerateArray())
                {
                    string? pkg = entry.GetString();
                    if (string.IsNullOrWhiteSpace(pkg) || !IsSafeToken(pkg)) continue;
                    if (!Directory.Exists(Path.Combine(paths.Root, "node_modules", pkg.Replace('/', Path.DirectorySeparatorChar))))
                        problems.Add("缺少客户端依赖包 " + pkg + "（当前 dsh 安装里没有）");
                }
            }

            if (problems.Count == 0) return null;
            return "!! [兼容性提示] " + spec + " 未适配当前 dsh " + dshVersion + "：\n"
                 + string.Join("\n", problems.Select(p => "   - " + p))
                 + "\n   按你的设置仍继续安装；该插件启动时可能报错或功能异常，请注意观察。\n";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按安装规格取 package.json 文本：本地目录直接读；github → raw；name[@version] → registry 版本文档。失败返回 null。</summary>
    private static async Task<string?> FetchPackageJsonAsync(string spec)
    {
        try
        {
            if (Directory.Exists(spec))
            {
                string p = Path.Combine(spec, "package.json");
                return File.Exists(p) ? await File.ReadAllTextAsync(p).ConfigureAwait(false) : null;
            }
            if (TryGetOwnerRepo(spec) is (string owner, string repo))
            {
                var http = NewGitHubClient(15);
                return await http.GetStringAsync(
                    "https://raw.githubusercontent.com/" + owner + "/" + repo + "/HEAD/package.json").ConfigureAwait(false);
            }
            string name = spec, ver = "latest";
            int at = spec.LastIndexOf('@');
            if (at > 0) { name = spec[..at]; ver = spec[(at + 1)..]; }
            if (!IsSafeToken(name) || !IsSafeToken(ver)) return null;
            var http2 = NewGitHubClient(15, acceptJson: true);
            return await http2.GetStringAsync(
                "https://registry.npmmirror.com/" + name + "/" + ver).ConfigureAwait(false);
        }
        catch { return null; }
    }

    /// <summary>
    /// GitHub 搜索带指定主题的仓库（可按关键字搜索），每页 10 条。插件用 topic=dsh-plugin，技能用 topic=agent-skills。
    /// </summary>
    public static async Task<List<RemotePluginInfo>> SearchDshPluginReposAsync(string? query, int page, string topic = "dsh-plugin")
    {
        var list = new List<RemotePluginInfo>();
        string q = "topic:" + topic;
        if (!string.IsNullOrWhiteSpace(query)) q += " " + query.Trim();
        string url = "https://api.github.com/search/repositories?q=" + Uri.EscapeDataString(q)
                   + "&sort=stars&order=desc&per_page=10&page=" + Math.Max(1, page);

        var http = NewGitHubClient(30, acceptJson: true);

        try
        {
            string json = await http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
                return list;

            foreach (JsonElement it in items.EnumerateArray())
            {
                var info = new RemotePluginInfo();
                if (it.TryGetProperty("full_name", out JsonElement fn) && fn.ValueKind == JsonValueKind.String)
                    info.FullName = fn.GetString() ?? "";
                if (it.TryGetProperty("html_url", out JsonElement hu) && hu.ValueKind == JsonValueKind.String)
                    info.HtmlUrl = hu.GetString() ?? "";
                if (it.TryGetProperty("description", out JsonElement de) && de.ValueKind == JsonValueKind.String)
                    info.Description = de.GetString() ?? "";
                if (it.TryGetProperty("stargazers_count", out JsonElement st) && st.ValueKind == JsonValueKind.Number)
                    info.Stars = st.GetInt32();
                if (info.FullName.Length > 0 && info.HtmlUrl.Length > 0) list.Add(info);
            }
        }
        catch
        {
            // 网络/限流等异常必须上抛：吞掉返回空表会让调用方误判为"没有更多了"（一次抖动截断分页）
            throw;
        }

        return list;
    }

    /// <summary>拉取 GitHub 仓库的 README 介绍（经 api.github.com/repos/.../readme 拿下载地址再取正文）。</summary>
    public static async Task<string?> FetchGithubReadmeAsync(string owner, string repo)
    {
        var http = NewGitHubClient(20, acceptJson: true);
        try
        {
            string meta = await http.GetStringAsync(
                "https://api.github.com/repos/" + owner + "/" + repo + "/readme").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(meta);
            if (!doc.RootElement.TryGetProperty("download_url", out JsonElement du) || du.ValueKind != JsonValueKind.String)
                return null;
            string? durl = du.GetString();
            if (string.IsNullOrWhiteSpace(durl)) return null;
            string text = await http.GetStringAsync(durl).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取插件本地介绍文本：优先链接/安装目录下的 README，其次 package.json 的 description。</summary>
    public static string? FindLocalPluginIntro(DshPaths paths, PluginInfo p)
    {
        var dirs = new List<string>();
        try
        {
            int ci = p.Spec.IndexOf(':');
            if (ci > 0)
            {
                string cand = p.Spec[(ci + 1)..].Trim();
                if (!string.IsNullOrEmpty(cand))
                {
                    try
                    {
                        string full = Path.GetFullPath(cand);
                        if (Directory.Exists(full)) dirs.Add(full);
                    }
                    catch { }
                }
            }
        }
        catch { }

        string rel = p.Name.Replace('/', Path.DirectorySeparatorChar);
        dirs.Add(Path.Combine(paths.ProfileWeb, "node_modules", rel));

        string[] readme = { "README.md", "Readme.md", "readme.md", "README.MD", "README", "README.txt" };
        foreach (string dir in dirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string f in readme)
                {
                    string fp = Path.Combine(dir, f);
                    if (File.Exists(fp)) return File.ReadAllText(fp, Encoding.UTF8);
                }
                string? any = Directory.GetFiles(dir, "*.md", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (any != null) return File.ReadAllText(any, Encoding.UTF8);
                string pkg = Path.Combine(dir, "package.json");
                if (File.Exists(pkg))
                {
                    using var d = JsonDocument.Parse(File.ReadAllText(pkg));
                    if (d.RootElement.TryGetProperty("description", out JsonElement desc) && desc.ValueKind == JsonValueKind.String)
                    {
                        string? s = desc.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) return s;
                    }
                }
            }
            catch { }
        }
        return null;
    }


    private static async Task<string?> GithubLatestAsync(HttpClient http, string owner, string repo)
    {
        if (http.DefaultRequestHeaders.UserAgent.Count == 0)
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DSH-Launcher/1.0");

        try
        {
            string json = await http.GetStringAsync(
                "https://api.github.com/repos/" + owner + "/" + repo + "/releases/latest").ConfigureAwait(false);
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind == JsonValueKind.Object &&
                d.RootElement.TryGetProperty("tag_name", out JsonElement t))
            {
                string? v = NormalizeVersion(t.GetString());
                if (!string.IsNullOrEmpty(v)) return v;
            }
        }
        catch
        {
            // 没有 release 时回退到 tags
        }

        try
        {
            string json = await http.GetStringAsync(
                "https://api.github.com/repos/" + owner + "/" + repo + "/tags?per_page=5").ConfigureAwait(false);
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind == JsonValueKind.Array && d.RootElement.GetArrayLength() > 0)
            {
                // tags 按提交日期倒序而非版本序——多分支维护的仓库（旧线 backport tag 新打）
                // 会让 [0] 是旧版本号。取前 5 个按 semver 选最大。
                string? best = null;
                foreach (JsonElement el in d.RootElement.EnumerateArray())
                {
                    string? v = NormalizeVersion(el.GetProperty("name").GetString());
                    if (string.IsNullOrEmpty(v)) continue;
                    if (best is null || CompareSemver(v, best) > 0) best = v;
                }
                if (best is not null) return best;
            }
        }
        catch
        {
            // 忽略
        }

        return null;
    }

    private static string? NormalizeVersion(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        string s = v.Trim();
        if (s.Length > 1 && (s[0] == 'v' || s[0] == 'V')) s = s.Substring(1);
        return s.Length == 0 ? null : s;
    }

    public static bool SemVerNewer(string a, string b) => CompareSemver(a, b) > 0;

    /// <summary>按 semver 由新到旧原地排序（与 CompareSemver 同一套预发布规则），替代过去 spawn node 跑 semver 的做法。</summary>
    public static void SortVersionsDesc(List<string> versions) =>
        versions.Sort((x, y) => CompareSemver(y, x));

    /// <summary>
    /// 简化版 semver 比较：主版本数值比较，相等再比较预发布段（1.2.3-beta &lt; 1.2.3）。
    /// </summary>
    public static int CompareSemver(string a, string b)
    {
        var pa = Parse(a);
        var pb = Parse(b);

        int n = Math.Max(pa.nums.Count, pb.nums.Count);
        for (int i = 0; i < n; i++)
        {
            long x = i < pa.nums.Count ? pa.nums[i] : 0;
            long y = i < pb.nums.Count ? pb.nums[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }

        return ComparePre(pa.pre, pb.pre);
    }

    private static (List<long> nums, string[] pre) Parse(string v)
    {
        string s = NormalizeVersion(v) ?? "0";
        var nums = new List<long>();
        string pre = "";

        int dash = s.IndexOf('-');
        string main = dash >= 0 ? s.Substring(0, dash) : s;
        if (dash >= 0) pre = s.Substring(dash + 1);

        foreach (string part in main.Split('.'))
        {
            string digits = new(part.TakeWhile(char.IsDigit).ToArray());
            nums.Add(long.TryParse(digits, out long val) ? val : 0);
        }

        return (nums, pre.Length == 0 ? Array.Empty<string>() : pre.Split('.'));
    }

    private static int ComparePre(string[] a, string[] b)
    {
        if (a.Length == 0 && b.Length == 0) return 0;
        if (a.Length == 0) return 1;   // 正式版 > 预发布版
        if (b.Length == 0) return -1;

        int n = Math.Max(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            if (i >= a.Length) return -1;   // 前缀相同则字段集更大者更新（1.0.0-alpha < 1.0.0-alpha.1）
            if (i >= b.Length) return 1;
            string x = a[i], y = b[i];
            if (x == y) continue;

            bool xNum = long.TryParse(x, out long xv);
            bool yNum = long.TryParse(y, out long yv);
            if (xNum && yNum) return xv < yv ? -1 : 1;
            if (xNum) return -1;               // 数字 < 字母
            if (yNum) return 1;
            int c = string.CompareOrdinal(x, y);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        return 0;
    }

    private static async Task<(int Code, string Output, string Error)> RunCaptureAsync(
        string file, string args, string cwd, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var p = new Process { StartInfo = psi };
        try
        {
            p.Start();
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }

        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();

        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            try { p.Kill(entireProcessTree: true); } catch { }
        }

        string output = await outTask;
        string error = await errTask;

        int code;
        try { code = p.ExitCode; } catch { code = -1; }
        return (code, output, error);
    }
}