using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace K_launcher;

/// <summary>
/// F4「插件体检」服务：对 profile web 下已装插件做六项检查——
/// 1) 目录与 package.json 可读   2) main/exports 入口文件存在   3) cordis.patch.yml 是否禁用
/// 4) npm 最新版 vs 已装版       5) peerDependencies 中 @deepseek-ai/dsh* 范围是否覆盖当前 dsh 版本
/// 6) node_modules 里不在依赖闭包中的残留目录。
/// 全程不抛异常：单项失败只写进 Detail。扫描的文件 IO 走 Task.Run 下线，npm 查询并发限流 4。
/// </summary>
public static class PluginHealthService
{
    /// <summary>一个插件（或残留目录）的体检结果。Status 取值见 Status* 常量。</summary>
    public sealed record PluginHealth(string Name, string Installed, string? Latest, string Status, string Detail)
    {
        /// <summary>残留条目在 node_modules 下的相对目录键（如 ".ignored_xxx" 或 "@scope/pkg"）；非残留条目为 null。清理时按它定位真实目录。</summary>
        public string? TargetDir { get; init; }
    }

    public const string StatusOk = "正常";
    public const string StatusUpdate = "可更新";
    public const string StatusIncompatible = "不兼容";
    /// <summary>peer 范围不满足，但已对该"插件版本×当前dsh版本"授予豁免（重启后按豁免加载，视为已修复）。</summary>
    public const string StatusExempted = "不兼容已豁免";
    public const string StatusDisabled = "已禁用";
    public const string StatusBroken = "损坏";
    public const string StatusOrphan = "残留";

    // 与 DshPluginService 相同的核心 bundle，不算插件但算合法目录
    private static readonly string[] CoreBundles = { "@deepseek-ai/dsh-base", "@deepseek-ai/dsh-web-app" };

    // 依赖闭包沿这些字段扩散（peerDependencies 必须算：dsh 插件的宿主包全靠 peer 声明挂进来）
    private static readonly string[] DepFields = { "dependencies", "optionalDependencies", "peerDependencies" };

    // 共享 HttpClient（逐次 new 会累积 TIME_WAIT）；超时 15s，失败一律吞掉返回 null
    private static readonly HttpClient SharedHttp = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DSH-Launcher/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    /// <summary>
    /// 执行完整体检。文件扫描在 Task.Run 中完成；npm 最新版查询并发限流 4。
    /// 不抛异常（ct 取消时按惯例抛 OperationCanceledException，由调用方捕获）。
    /// </summary>
    public static async Task<List<PluginHealth>> CheckAsync(DshPaths paths, IProgress<string>? log = null, CancellationToken ct = default)
    {
        // 第一阶段：本地文件扫描（目录/入口/启停/peer/残留），IO 下线
        log?.Report("正在扫描本地插件目录…");
        LocalScan scan = await Task.Run(() => ScanLocal(paths, log), ct).ConfigureAwait(false);

        // 第二阶段：npm 最新版（本地/GitHub 来源的插件没有可对比的 registry 版本，跳过）
        var needQuery = scan.Plugins.Where(p => !p.IsLocal && !p.IsGithub).ToList();
        if (needQuery.Count > 0)
        {
            log?.Report("正在查询 npm 最新版本（" + needQuery.Count + " 个）…");
            using var sem = new SemaphoreSlim(4);
            var tasks = needQuery.Select(pr => Task.Run(async () =>
            {
                try
                {
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    try { pr.Latest = await NpmLatestAsync(pr.Name, ct).ConfigureAwait(false); }
                    finally { sem.Release(); }
                }
                catch (OperationCanceledException) { throw; }
                catch { pr.Latest = null; }
            }, ct)).ToList();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var results = new List<PluginHealth>();
        foreach (PluginProbe pr in scan.Plugins)
            results.Add(pr.ToHealth(scan.DshVersion, scan.Exemptions));
        results.AddRange(scan.Orphans);
        log?.Report("体检完成，共 " + results.Count + " 项。");
        return results;
    }

    // ---------------------------------------------------------------
    // 第一阶段：本地扫描
    // ---------------------------------------------------------------

    private sealed class LocalScan
    {
        public string? DshVersion;
        public List<PluginProbe> Plugins = new();
        public List<PluginHealth> Orphans = new();
        /// <summary>compatibility.json：键 "name@version" → 已豁免的 dsh 运行时版本集合。</summary>
        public Dictionary<string, HashSet<string>> Exemptions = new();
    }

    private sealed class PluginProbe
    {
        public string Name = "";
        public string Installed = "未知";
        public string? Latest;
        public bool IsLocal;
        public bool IsGithub;
        public bool IsEnabled = true;
        public string? Broken;                               // null=完好；否则为损坏原因
        public List<(string Peer, string Range)> Peers = new();
        public List<string> Notes = new();                   // 单项异常/提示（不决定状态，只进 Detail）

        public PluginHealth ToHealth(string? dshVersion, Dictionary<string, HashSet<string>> exemptions)
        {
            var notes = new List<string>(Notes);

            // 检查 5：兼容性（损坏的包不再判断——读没读全 package.json 都不可信）
            var incompat = new List<string>();
            bool anyUnknown = false;
            if (Broken is null && Peers.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(dshVersion))
                {
                    notes.Add("未检测到 dsh 版本，跳过兼容性检查");
                }
                else
                {
                    foreach ((string peer, string range) in Peers)
                    {
                        bool? sat;
                        try { sat = SemVerSatisfies(dshVersion, range); }
                        catch { sat = null; }
                        if (sat == false)
                            incompat.Add("需要 " + peer + " " + range + " 而当前 " + dshVersion);
                        else if (sat is null)
                            anyUnknown = true;
                    }
                }
            }

            // 检查 4：可更新
            bool update = false;
            if (Latest is not null && Installed != "未知")
            {
                try { update = DshPluginService.SemVerNewer(Latest, Installed); }
                catch { update = false; }
            }

            // 状态优先级：损坏 > 不兼容 > 可更新 > 已禁用 > 正常（"残留"是独立条目，不在此列）
            string status, detail;
            if (Broken is not null) { status = StatusBroken; detail = Broken; }
            else if (incompat.Count > 0)
            {
                // 已授予"插件版本×当前dsh版本"豁免的，单独标为"不兼容已豁免"（与未处理的不兼容区分开）
                bool exempted = dshVersion is not null
                    && exemptions.TryGetValue(Name + "@" + Installed, out var rts)
                    && rts.Contains(dshVersion);
                status = exempted ? StatusExempted : StatusIncompatible;
                // 有的插件逐组件声明了十几条 peer，全列出会刷屏：最多列 3 条
                detail = incompat.Count <= 3
                    ? string.Join("；", incompat)
                    : string.Join("；", incompat.GetRange(0, 3)) + " 等 " + incompat.Count + " 条范围不满足";
                if (update) notes.Add("新版本 " + Latest + " 可能已修复兼容性");
                if (exempted) notes.Add("已授予版本豁免，web 重启后按豁免加载");
            }
            else if (update) { status = StatusUpdate; detail = "可更新至 " + Latest; }
            else if (!IsEnabled) { status = StatusDisabled; detail = "已在 cordis.patch.yml 中禁用"; }
            else { status = StatusOk; detail = "检查通过"; }

            if (anyUnknown) notes.Add("部分 peer 范围无法解析，兼容性未知");
            if (notes.Count > 0) detail += "（" + string.Join("；", notes) + "）";
            return new PluginHealth(Name, Installed, Latest, status, detail);
        }
    }

    private static LocalScan ScanLocal(DshPaths paths, IProgress<string>? log)
    {
        var scan = new LocalScan();
        try { scan.DshVersion = paths.GetInstalledVersion(); }
        catch { scan.DshVersion = null; }
        scan.Exemptions = LoadExemptions(paths);

        List<PluginInfo> infos;
        try { infos = DshPluginService.ScanPlugins(paths); }
        catch (Exception ex)
        {
            log?.Report("扫描插件列表失败: " + ex.Message);
            infos = new List<PluginInfo>();
        }

        foreach (PluginInfo info in infos)
        {
            var pr = new PluginProbe
            {
                Name = info.Name,
                Installed = string.IsNullOrWhiteSpace(info.InstalledVersion) ? "未知" : info.InstalledVersion,
                IsLocal = info.IsLocal,
                IsGithub = info.IsGithub,
                // 启停规则直接复用 ScanPlugins 的结果（其内部即 ReadDisabledIds/EntryIds 判定）
                IsEnabled = info.IsEnabled
            };
            try { ProbePackage(paths, pr); }
            catch (Exception ex) { pr.Notes.Add("本地检查异常: " + ex.Message); }
            scan.Plugins.Add(pr);
        }

        try { scan.Orphans = FindOrphans(paths, infos); }
        catch (Exception ex) { log?.Report("残留目录检查失败: " + ex.Message); }

        return scan;
    }

    /// <summary>检查 1/2/5：目录、package.json、入口文件、@deepseek-ai/dsh* peer 范围。</summary>
    private static void ProbePackage(DshPaths paths, PluginProbe pr)
    {
        string rel = pr.Name.Replace('/', Path.DirectorySeparatorChar);
        string dir = Path.Combine(paths.ProfileWeb, "node_modules", rel);
        if (!Directory.Exists(dir))
        {
            pr.Broken = "安装目录不存在: node_modules/" + pr.Name;
            return;
        }

        string pkgPath = Path.Combine(dir, "package.json");
        JsonDocument? doc = null;
        try
        {
            if (!File.Exists(pkgPath))
            {
                pr.Broken = "package.json 缺失";
                return;
            }
            doc = JsonDocument.Parse(File.ReadAllText(pkgPath));
        }
        catch (Exception ex)
        {
            pr.Broken = "package.json 不可读/解析失败: " + ex.Message;
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;

            // 已装版本以插件目录里的 package.json 为准（兜底 ScanPlugins 的读法）
            if (root.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String)
            {
                string? ver = v.GetString();
                if (!string.IsNullOrWhiteSpace(ver)) pr.Installed = ver;
            }
            if (pr.Installed == "未知") pr.Notes.Add("已装版本未知");

            // 检查 2：入口文件。main/exports 指向的文件必须真实存在；两者都没声明则不查（无法判定，不算损坏）
            string? entry = ResolveEntry(root);
            if (entry is not null)
            {
                bool ok = false;
                try
                {
                    string full = Path.GetFullPath(Path.Combine(dir, entry));
                    ok = File.Exists(full) || Directory.Exists(full);
                }
                catch { ok = false; }
                if (!ok) pr.Broken = "缺入口: " + entry;
            }

            // 检查 5 数据源：peerDependencies 中跟随 dsh 版本线的包。
            // 只取 "@deepseek-ai/dsh" 与 "@deepseek-ai/dsh-*"——cordis(^4.x)/schemastery(^3.x)
            // 等是独立版本线，拿来比 dsh 版本会全员误报不兼容。
            if (root.TryGetProperty("peerDependencies", out JsonElement peers) && peers.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty peer in peers.EnumerateObject())
                {
                    if (!IsDshPeer(peer.Name)) continue;
                    string range = peer.Value.ValueKind == JsonValueKind.String ? (peer.Value.GetString() ?? "") : "";
                    if (range.Length > 0) pr.Peers.Add((peer.Name, range));
                }
            }
        }
    }

    private static bool IsDshPeer(string name) =>
        name.Equals("@deepseek-ai/dsh", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("@deepseek-ai/dsh-", StringComparison.OrdinalIgnoreCase);

    /// <summary>从 package.json 解析入口：优先 exports["."]（递归条件 import/node/require/default），其次 main。</summary>
    private static string? ResolveEntry(JsonElement root)
    {
        if (root.TryGetProperty("exports", out JsonElement exp))
        {
            string? s = ResolveExports(exp);
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        if (root.TryGetProperty("main", out JsonElement m) && m.ValueKind == JsonValueKind.String)
        {
            string? s = m.GetString();
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return null;
    }

    private static readonly string[] ExportConditions = { "import", "node", "require", "default" };

    private static string? ResolveExports(JsonElement exp)
    {
        if (exp.ValueKind == JsonValueKind.String) return exp.GetString();
        if (exp.ValueKind != JsonValueKind.Object) return null;

        if (exp.TryGetProperty(".", out JsonElement dot))
        {
            string? s = ResolveExports(dot);
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        foreach (string key in ExportConditions)
        {
            if (exp.TryGetProperty(key, out JsonElement c))
            {
                string? s = ResolveExports(c);
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        // 顶层既无 "." 也无条件时，取第一个子路径（如 { "./client": ... } 的极端情况）
        foreach (JsonProperty prop in exp.EnumerateObject())
        {
            string? s = ResolveExports(prop.Value);
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return null;
    }

    // ---------------------------------------------------------------
    // 检查 6：残留目录
    // ---------------------------------------------------------------

    /// <summary>
    /// node_modules 顶层（含 @scope 一层）里不在"已知集合"中的目录视为残留。
    /// 已知集合 = profile dependencies ∪ 核心 bundle ∪ 依赖闭包（BFS）∪ pnpm .package-map.json 根记录，
    /// 这样 pnpm hoist 上来的传递依赖（argparse/jszip/…）不会被误报。
    /// .ignored_* 目录是 pnpm 安装中断的遗留，直接算残留。
    /// </summary>
    private static List<PluginHealth> FindOrphans(DshPaths paths, List<PluginInfo> infos)
    {
        var result = new List<PluginHealth>();
        string nm = Path.Combine(paths.ProfileWeb, "node_modules");
        if (!Directory.Exists(nm)) return result;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PluginInfo p in infos) known.Add(p.Name);
        foreach (string c in CoreBundles) known.Add(c);

        // pnpm 的 hoist 记录：根 dependencies 键集合即全部合法顶层目录
        try
        {
            string pmPath = Path.Combine(nm, ".package-map.json");
            if (File.Exists(pmPath))
            {
                using JsonDocument pm = JsonDocument.Parse(File.ReadAllText(pmPath));
                if (pm.RootElement.TryGetProperty("packages", out JsonElement pkgs) &&
                    pkgs.ValueKind == JsonValueKind.Object &&
                    pkgs.TryGetProperty(".", out JsonElement rootPkg) &&
                    rootPkg.TryGetProperty("dependencies", out JsonElement deps) &&
                    deps.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty d in deps.EnumerateObject()) known.Add(d.Name);
                }
            }
        }
        catch { /* 没有或读不动就靠 BFS 兜底 */ }

        // BFS 依赖闭包（只沿顶层 node_modules 解析；pnpm 默认 hoist，npm 也是平铺，够用）
        var queue = new Queue<string>(known);
        while (queue.Count > 0)
        {
            string name = queue.Dequeue();
            JsonDocument? doc = ReadPackageJson(nm, name);
            if (doc is null) continue;
            using (doc)
            {
                foreach (string field in DepFields)
                {
                    if (!doc.RootElement.TryGetProperty(field, out JsonElement deps) || deps.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (JsonProperty d in deps.EnumerateObject())
                        if (known.Add(d.Name))
                            queue.Enqueue(d.Name);
                }
            }
        }

        foreach (string dirPath in SafeEnumerateDirs(nm))
        {
            string name = Path.GetFileName(dirPath);
            if (name.Length == 0) continue;

            if (name[0] == '.')
            {
                if (name.StartsWith(".ignored_", StringComparison.Ordinal))
                {
                    string display = name.Substring(".ignored_".Length);
                    result.Add(MakeOrphan(nm, name, display, "pnpm 安装中断遗留目录 " + name));
                }
                continue;   // .bin / .pnpm / .modules.yaml 等内部结构跳过
            }

            if (name[0] == '@')
            {
                foreach (string sub in SafeEnumerateDirs(dirPath))
                {
                    string subName = Path.GetFileName(sub);
                    if (subName.Length == 0 || subName[0] == '.') continue;
                    string full = name + "/" + subName;
                    if (!known.Contains(full))
                        result.Add(MakeOrphan(nm, full, full, "不在 profile dependencies 及其依赖闭包中"));
                }
            }
            else if (!known.Contains(name))
            {
                result.Add(MakeOrphan(nm, name, name, "不在 profile dependencies 及其依赖闭包中"));
            }
        }

        return result.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static PluginHealth MakeOrphan(string nm, string dirKey, string display, string why)
    {
        string ver = "?";
        try
        {
            string pkg = Path.Combine(nm, dirKey.Replace('/', Path.DirectorySeparatorChar), "package.json");
            ver = DshPaths.ReadVersion(pkg) ?? "?";
        }
        catch { }
        return new PluginHealth(display, ver, null, StatusOrphan, "残留(可清理): " + why) { TargetDir = dirKey };
    }

    private static JsonDocument? ReadPackageJson(string nm, string name)
    {
        try
        {
            string pkg = Path.Combine(nm, name.Replace('/', Path.DirectorySeparatorChar), "package.json");
            if (!File.Exists(pkg)) return null;
            return JsonDocument.Parse(File.ReadAllText(pkg));
        }
        catch { return null; }
    }

    private static IEnumerable<string> SafeEnumerateDirs(string path)
    {
        try { return Directory.EnumerateDirectories(path).ToList(); }
        catch { return Enumerable.Empty<string>(); }
    }

    // ---------------------------------------------------------------
    // 检查 4 数据源：npm 最新版（DshPluginService.NpmLatestAsync 是 private 且走 node 子进程，
    // 这里按任务要求用 registry.npmmirror.com 的 HTTP 等价实现）
    // ---------------------------------------------------------------

    private static async Task<string?> NpmLatestAsync(string name, CancellationToken ct)
    {
        if (!DshPluginService.IsSafeToken(name)) return null;   // 注入防护：非法包名直接放弃
        try
        {
            // scoped 包逐段转义，保留 '/'：@scope/pkg → %40scope/pkg
            string encoded = string.Join("/", name.Split('/').Select(Uri.EscapeDataString));
            using HttpResponseMessage resp = await SharedHttp.GetAsync(
                "https://registry.npmmirror.com/" + encoded + "/latest", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    // ---------------------------------------------------------------
    // 检查 5：轻量 semver 范围判断
    // ---------------------------------------------------------------

    /// <summary>
    /// 判断 version 是否满足 range。支持 "a.b.c"、">=a"、"&lt;b"、">=a &lt;b" 连写、
    /// "^x.y.z"、"~x.y.z"、"x"/"*"、以及 "||" 多组；通配段允许 "1.x"/"1" 形式。
    /// 预发布规则（对齐 npm 并加 dsh 约定的宽松项）：版本带预发布段时，要求某一比较子
    /// 也带预发布且 (major,minor,patch) 相同；或该比较子预发布恰为 "-0"（如 &lt;0.1.6-0）
    /// 且 (major,minor) 相同——同主次的预发布即算满足。解析失败返回 null（调用方按"未知"处理，不算不兼容）。
    /// </summary>
    public static bool? SemVerSatisfies(string version, string range)
    {
        SemVer? v = ParseSemVer(version);
        if (v is null || string.IsNullOrWhiteSpace(range)) return null;

        bool anyParseFail = false;
        foreach (string group in range.Split(new[] { "||" }, StringSplitOptions.None))
        {
            List<Cmp>? comps = ComparatorsOf(group.Trim());
            if (comps is null) { anyParseFail = true; continue; }

            bool ok = true;
            foreach (Cmp c in comps)
            {
                if (c.V is null) continue;   // 通配比较子恒真
                int r = CompareSemVer(v, c.V);
                bool pass = c.Op switch
                {
                    ">=" => r >= 0,
                    "<=" => r <= 0,
                    ">" => r > 0,
                    "<" => r < 0,
                    _ => r == 0,
                };
                if (!pass) { ok = false; break; }
            }
            if (ok) ok = PassesPrereleaseGate(v, comps);
            if (ok) return true;
        }
        return anyParseFail ? null : false;
    }

    private sealed class SemVer
    {
        public long[] Nums = { 0, 0, 0 };
        public string[] Pre = Array.Empty<string>();
    }

    private sealed class Cmp
    {
        public static readonly Cmp Any = new Cmp("=", null);
        public string Op;
        public SemVer? V;          // null = 通配（恒真）
        public Cmp(string op, SemVer? v) { Op = op; V = v; }
    }

    private sealed class PartialVer
    {
        public List<long> Nums = new();
        public int WildAt = -1;    // 第一个通配段下标；-1 = 无显式通配
        public string[] Pre = Array.Empty<string>();
    }

    private static SemVer? ParseSemVer(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.Length > 1 && (s[0] == 'v' || s[0] == 'V')) s = s.Substring(1);
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s.Substring(0, plus);

        string main = s;
        string[] pre = Array.Empty<string>();
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            main = s.Substring(0, dash);
            pre = s.Substring(dash + 1).Split('.');
        }

        string[] parts = main.Split('.');
        if (parts.Length < 1 || parts.Length > 3) return null;
        var v = new SemVer { Pre = pre };
        for (int i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], out long n)) return null;
            v.Nums[i] = n;
        }
        return v;
    }

    private static PartialVer? ParsePartial(string t)
    {
        string main = t;
        string[] pre = Array.Empty<string>();
        int dash = t.IndexOf('-');
        if (dash >= 0)
        {
            main = t.Substring(0, dash);
            pre = t.Substring(dash + 1).Split('.');
        }

        string[] parts = main.Split('.');
        if (parts.Length > 3) return null;
        var p = new PartialVer { Pre = pre };
        foreach (string part in parts)
        {
            if (part is "*" or "x" or "X") { p.WildAt = p.Nums.Count; break; }
            if (!long.TryParse(part, out long n)) return null;
            p.Nums.Add(n);
        }
        if (p.WildAt >= 0 && pre.Length > 0) return null;   // 通配+预发布：不支持，按未知
        if (p.Nums.Count == 0 && p.WildAt < 0) return null; // 空 token
        return p;
    }

    private static readonly char[] SplitChars = { ' ', '\t', '\r', '\n' };
    private static readonly string[] OpPrefixes = { ">=", "<=", ">", "<", "=", "^", "~" };

    private static List<Cmp>? ComparatorsOf(string group)
    {
        string[] tokens = group.Split(SplitChars, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;
        var list = new List<Cmp>();

        foreach (string raw in tokens)
        {
            string tok = raw;
            if (tok == "-") return null;                       // 连字符范围 "a - b" 不支持 → 未知
            if (tok is "*" or "x" or "X") { list.Add(Cmp.Any); continue; }

            string op = "";
            foreach (string cand in OpPrefixes)
            {
                if (tok.StartsWith(cand, StringComparison.Ordinal)) { op = cand; tok = tok.Substring(cand.Length); break; }
            }
            if (tok.Length > 1 && (tok[0] == 'v' || tok[0] == 'V')) tok = tok.Substring(1);
            if (tok.Length == 0) return null;

            PartialVer? p = ParsePartial(tok);
            if (p is null) return null;
            if (p.WildAt == 0 || p.Nums.Count == 0) { list.Add(Cmp.Any); continue; }   // x / ^x / ~x 都视为通配

            long[] lowNums = { 0, 0, 0 };
            for (int i = 0; i < p.Nums.Count; i++) lowNums[i] = p.Nums[i];
            var low = new SemVer { Nums = lowNums, Pre = p.Pre };
            bool isWild = p.WildAt >= 0 || p.Nums.Count < 3;

            if (op == "^")
            {
                // ^1.2.3 → >=1.2.3 <2.0.0；^0.2.3 → <0.3.0；^0.0.3 → <0.0.4；^0.0 → <0.1.0
                var hi = new long[3];
                if (lowNums[0] > 0) hi[0] = lowNums[0] + 1;
                else if (lowNums[1] > 0) hi[1] = lowNums[1] + 1;
                else if (p.Nums.Count >= 3) hi[2] = lowNums[2] + 1;
                else hi[1] = 1;
                list.Add(new Cmp(">=", low));
                list.Add(new Cmp("<", new SemVer { Nums = hi }));
            }
            else if (op == "~")
            {
                // ~1 → <2.0.0；~1.2 / ~1.2.3 → <1.3.0
                long[] hi = p.Nums.Count <= 1
                    ? new[] { lowNums[0] + 1, 0L, 0L }
                    : new[] { lowNums[0], lowNums[1] + 1, 0L };
                list.Add(new Cmp(">=", low));
                list.Add(new Cmp("<", new SemVer { Nums = hi }));
            }
            else if (isWild)
            {
                int k = p.WildAt >= 0 ? p.WildAt : p.Nums.Count;   // 第一个通配段（一定 ≥1）
                if (op is "" or "=" or ">=")
                    list.Add(new Cmp(">=", new SemVer { Nums = (long[])lowNums.Clone() }));
                if (op is "" or "=" or "<=")
                {
                    var hi = new long[3];
                    for (int i = 0; i < k; i++) hi[i] = lowNums[i];
                    hi[k - 1]++;
                    list.Add(new Cmp("<", new SemVer { Nums = hi }));
                }
                if (op is ">" or "<") return null;                 // 通配配开区间比较：不支持 → 未知
            }
            else
            {
                list.Add(new Cmp(op == "" ? "=" : op, low));
            }
        }
        return list;
    }

    private static bool PassesPrereleaseGate(SemVer v, List<Cmp> comps)
    {
        if (v.Pre.Length == 0) return true;
        foreach (Cmp c in comps)
        {
            if (c.V is null) return true;                                    // 通配比较子放行（"*" 应接受预发布）
            if (c.V.Pre.Length == 0) continue;
            if (c.V.Nums[0] == v.Nums[0] && c.V.Nums[1] == v.Nums[1] && c.V.Nums[2] == v.Nums[2])
                return true;                                                 // npm 规则：同 tuple 带预发布
            if (c.V.Pre.Length == 1 && c.V.Pre[0] == "0" &&
                c.V.Nums[0] == v.Nums[0] && c.V.Nums[1] == v.Nums[1])
                return true;                                                 // dsh 约定：-0 结尾的上界，同主次预发布即满足
        }
        return false;
    }

    // ---------------------------------------------------------------
    // 清理 / 修复（体检窗底部操作区）
    // ---------------------------------------------------------------

    /// <summary>读 profiles\web\compatibility.json：键 "name@version" → 已豁免的 dsh 运行时版本集合。读不到返回空表。</summary>
    private static Dictionary<string, HashSet<string>> LoadExemptions(DshPaths paths)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        try
        {
            string f = Path.Combine(paths.ProfileWeb, "compatibility.json");
            if (!File.Exists(f)) return map;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(f));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                if (prop.Value.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement v in prop.Value.EnumerateArray())
                        if (v.ValueKind == JsonValueKind.String)
                        {
                            string? s = v.GetString();
                            if (s is not null) set.Add(s);
                        }
                map[prop.Name] = set;
            }
        }
        catch { }
        return map;
    }

    /// <summary>该条目是否可勾选处理：残留可清理；不兼容/损坏可尝试修复。</summary>
    public static bool IsActionable(PluginHealth h) =>
        h.Status is StatusOrphan or StatusIncompatible or StatusBroken;

    /// <summary>
    /// 清理残留目录：移入系统回收站（可还原）。返回 null=成功，否则为错误消息。
    /// 防误删：目录键禁止越界，只允许 node_modules 下最多两层（含 @scope 一层）。
    /// </summary>
    public static string? CleanOrphan(DshPaths paths, string targetDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetDir) || targetDir.Contains(".."))
                return "非法目录键";
            if (targetDir.Split('/', '\\').Length > 2)
                return "拒绝删除：目录层级过深";
            string nm = Path.Combine(paths.ProfileWeb, "node_modules");
            string full = Path.Combine(nm, targetDir.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(full)) return null;   // 已不在，视为成功
            string nmFull = Path.GetFullPath(nm) + Path.DirectorySeparatorChar;
            string targetFull = Path.GetFullPath(full) + Path.DirectorySeparatorChar;
            if (!targetFull.StartsWith(nmFull, StringComparison.OrdinalIgnoreCase))
                return "拒绝删除：路径越界";
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(full,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>
    /// 修复单个条目：不兼容 → 授予精确版本豁免（重启 web 生效）；损坏 → 重装（先豁免防闸门拦截）。
    /// 返回逐步日志文本；不抛异常。不支持的状态返回提示。
    /// </summary>
    public static async System.Threading.Tasks.Task<string> RepairAsync(DshPaths paths, PluginHealth item, CancellationToken ct = default)
    {
        var sb = new System.Text.StringBuilder();
        string? dshVer = null;
        try { dshVer = paths.GetInstalledVersion(); } catch { }

        if (item.Status == StatusIncompatible)
        {
            if (string.IsNullOrWhiteSpace(dshVer) || item.Installed is "未知" or "?")
            {
                sb.AppendLine("无法修复：未检测到 dsh 版本或插件版本未知。可尝试重装。");
                return sb.ToString();
            }
            string pkgVer = item.Name + "@" + item.Installed;
            if (!DshPluginService.IsSafeToken(pkgVer) || !DshPluginService.IsSafeToken(dshVer!))
            {
                sb.AppendLine("无法修复：包标识含非法字符。");
                return sb.ToString();
            }
            sb.AppendLine("授予版本豁免 " + pkgVer + "（dsh " + dshVer + "）...");
            var r = await RunDshCliAsync(paths,
                "plugin --profile web allow-version \"" + pkgVer + "\" --dsh-version \"" + dshVer + "\" --accept-risk", ct).ConfigureAwait(false);
            sb.AppendLine(r.Code == 0 ? "已豁免 ✓（重启 web 后生效）" : "豁免失败（exit " + r.Code + "）: " + Tail(r.Output));
            return sb.ToString();
        }

        if (item.Status == StatusBroken)
        {
            if (!DshPluginService.IsSafeToken(item.Name))
            {
                sb.AppendLine("无法修复：包名含非法字符。");
                return sb.ToString();
            }
            // 先豁免当前版本（若可判定），防止版本闸门拦下重装
            if (!string.IsNullOrWhiteSpace(dshVer) && item.Installed is not ("未知" or "?"))
            {
                string pkgVer0 = item.Name + "@" + item.Installed;
                await RunDshCliAsync(paths,
                    "plugin --profile web allow-version \"" + pkgVer0 + "\" --dsh-version \"" + dshVer + "\" --accept-risk", ct).ConfigureAwait(false);
            }
            sb.AppendLine("重装 " + item.Name + " ...");
            var r2 = await RunDshCliAsync(paths, "plugin --profile web add \"" + item.Name + "\"", ct).ConfigureAwait(false);
            sb.AppendLine(r2.Code == 0 ? "重装完成 ✓" : "重装失败（exit " + r2.Code + "）: " + Tail(r2.Output));
            return sb.ToString();
        }

        sb.AppendLine("该状态（" + item.Status + "）无需修复。");
        return sb.ToString();
    }

    /// <summary>跑一条 dsh CLI 子命令并捕获输出（体检修复专用；不经过主窗进度条）。</summary>
    private static async System.Threading.Tasks.Task<(int Code, string Output)> RunDshCliAsync(DshPaths paths, string args, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = paths.Node,
            Arguments = "\"" + paths.DshBin + "\" " + args,
            WorkingDirectory = paths.ProfileWeb,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync(ct);
        var se = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); } catch { } throw; }
        int code; try { code = p.ExitCode; } catch { code = -1; }
        return (code, (await so.ConfigureAwait(false)) + (await se.ConfigureAwait(false)));
    }

    private static string Tail(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Trim();
        return s.Length <= 200 ? s : "…" + s.Substring(s.Length - 200);
    }

    private static int CompareSemVer(SemVer a, SemVer b)
    {
        for (int i = 0; i < 3; i++)
            if (a.Nums[i] != b.Nums[i]) return a.Nums[i] < b.Nums[i] ? -1 : 1;

        string[] pa = a.Pre, pb = b.Pre;
        if (pa.Length == 0 && pb.Length == 0) return 0;
        if (pa.Length == 0) return 1;      // 正式版 > 预发布
        if (pb.Length == 0) return -1;

        int n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            if (i >= pa.Length) return -1; // 标识符更少者更小
            if (i >= pb.Length) return 1;
            string x = pa[i], y = pb[i];
            if (x == y) continue;
            bool xn = long.TryParse(x, out long xv);
            bool yn = long.TryParse(y, out long yv);
            if (xn && yn) return xv < yv ? -1 : 1;
            if (xn) return -1;             // 数字 < 字母
            if (yn) return 1;
            int c = string.CompareOrdinal(x, y);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        return 0;
    }
}
