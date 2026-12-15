using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace K_launcher;

/// <summary>
/// 悬浮球的会话状态来源（内容驱动 + 去抖 + 精确到会话标题，性能优先）。
/// 每 2 秒跑一次 session-states.mjs（帧扫描末帧事件）：
///   工作中 = 末帧是回合内活动事件(白名单)；完成 = 末帧是 turn/end(显式)。
///   管理/背景事件(归档/切模型/切强度/压缩/标题/反馈…)不改变状态——不误报。
/// 去抖：连续 2 拍在工作名单才显示"进行中"（挡掉新对话标题生成等瞬时 blip）；
/// 完成只认 turn/end（不存在"消失=完成"的误判）。
/// </summary>
public sealed class SessionMonitorService : IDisposable
{
    public enum OrbState { Idle, Ready, Error, Thinking }

    public sealed record StateChangedArgs(OrbState State, string Text);
    /// <summary>状态变化时触发（线程池线程，订阅方自行封送 UI）。</summary>
    public event EventHandler<StateChangedArgs>? StateChanged;

    /// <summary>进行中工作（精确到会话标题）集合变化时触发。</summary>
    public event EventHandler<IReadOnlyList<string>>? ActiveChanged;

    public enum BubbleKind { ReadyOpen, ReadyDone, Error, Thinking, WorkStart }
    public sealed record BubbleCue(BubbleKind Kind, string Text);
    /// <summary>状态切换产生的气泡。</summary>
    public event EventHandler<BubbleCue>? Bubble;

    private readonly DshPaths _paths;
    private readonly int _idleAfterSeconds;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();

    private OrbState _state = OrbState.Idle;
    private readonly Dictionary<string, string> _titles = new(StringComparer.OrdinalIgnoreCase);       // id → 标题
    private readonly Dictionary<string, int> _entryTicks = new(StringComparer.OrdinalIgnoreCase);      // id → 连续在工作名单的拍数
    private readonly HashSet<string> _confirmedWorking = new(StringComparer.OrdinalIgnoreCase);        // 已确认工作(显示中)
    private readonly Dictionary<string, DateTime> _lastWriteUtc = new(StringComparer.OrdinalIgnoreCase); // id → 最近写入(卡死兜底)
    private DateTime _lastErrorUtc = DateTime.MinValue;
    private DateTime _lastActiveUtc = DateTime.MinValue;
    private DateTime _readySinceUtc = DateTime.MinValue;
    private bool _readyHadOthers;
    private string _lastWorkingName = "当前会话";
    private readonly Random _rng = new();
    private bool _busy;
    private bool _disposed;

    private const int EntryDebounceTicks = 2;              // 连续 2 拍才确认"进行中"
    private static readonly TimeSpan StaleDrop = TimeSpan.FromMinutes(10);  // 卡死会话 10 分钟无写入则丢弃

    private static readonly Dictionary<OrbState, string> Texts = new()
    {
        [OrbState.Idle] = "待机",
        [OrbState.Ready] = "准备好",
        [OrbState.Error] = "错误",
        [OrbState.Thinking] = "思考",
    };

    public SessionMonitorService(DshPaths paths, int idleAfterSeconds = 180)
    {
        _paths = paths;
        _idleAfterSeconds = idleAfterSeconds;
        _timer = new System.Threading.Timer(Tick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start() { if (!_disposed) try { _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(2)); } catch { } }
    public void Stop() { try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { } }
    public OrbState Current { get { lock (_gate) return _state; } }
    public static string TextOf(OrbState s) => Texts[s];

    /// <summary>外部触发「准备好」：从启动器或悬浮球打开 web 端时调用。</summary>
    public void NoteWebOpened()
    {
        lock (_gate)
        {
            _state = OrbState.Ready;
            _lastActiveUtc = DateTime.UtcNow;
            _readySinceUtc = DateTime.UtcNow;
            _readyHadOthers = false;
        }
        Emit(OrbState.Ready);
        Bubble?.Invoke(this, new BubbleCue(BubbleKind.ReadyOpen, "我准备好啦~"));
    }

    /// <summary>喂入一行 web 控制台输出：命中终止性报错模式时记入错误启发。</summary>
    public void NoteWebOutputLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        if (!LooksLikeTerminalRunError(line)) return;
        lock (_gate) _lastErrorUtc = DateTime.UtcNow;
    }

    private static bool LooksLikeTerminalRunError(string line)
    {
        // 终止性失败：含网络超时/中断/运行失败（中英）
        string[] pats = { "turn failed", "run failed", "turn aborted", "run aborted", "fatal",
            "provider error", "llm request failed", "all models failed", "maximum retries", "gave up",
            "timed out", "timeout", "request timeout", "network error", "fetch failed",
            "econnreset", "econnrefused", "socket hang up", "enotfound",
            "本轮运行失败", "运行失败", "请求超时", "网络错误", "连接失败" };
        foreach (string p in pats)
            if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void Tick(object? _)
    {
        if (_disposed || _busy) return;
        _busy = true;
        _ = Task.Run(async () =>
        {
            try { await EvaluateAsync(); } catch { }
            finally { _busy = false; }
        });
    }

    // ---------------------------------------------------------------

    private async Task EvaluateAsync()
    {
        var now = DateTime.UtcNow;

        // 权威通道：dsh-launcher-adapter 插件的事件快照（新鲜时取代文件帧扫描）。
        // 事件驱动 = 零轮询延迟、零 node 开销，且不受"长 LLM 调用 45s 无文件写入"误静默的影响。
        var adapter = TryReadAdapterSnapshot(now);
        if (adapter is not null)
        {
            ApplyVerdicts(now, adapter.Value.Working, adapter.Value.Done, adapter.Value.Errors, adapter.Value.Archived, authoritative: true);
            return;
        }

        // ---- 旧逻辑兜底：未装/未启用适配器插件，或快照过期（DSH 崩溃/退出超过 90s）----
        // 廉价预筛：无近期写入 且 无进行中/候选工作 → 完全静默，不跑 node（零开销待机）
        bool anyRecent = ScanAnyRecent(45);
        bool hadAny;
        lock (_gate) hadAny = _confirmedWorking.Count > 0 || _entryTicks.Count > 0;
        if (!anyRecent && !hadAny)
        {
            lock (_gate)
            {
                var prev = _state;
                if (_state == OrbState.Thinking) _state = OrbState.Ready;
                if ((now - _lastActiveUtc).TotalSeconds >= _idleAfterSeconds) _state = OrbState.Idle;
                if (_state == OrbState.Error && (now - _lastErrorUtc).TotalSeconds > 60) _state = OrbState.Ready;
                if (_state != prev) FireTransition(prev, null);
                Emit(_state);
            }
            return;
        }

        // 内容判定（mustCheck 让候选/已确认的暂停工作也被复核）
        string must;
        lock (_gate) must = string.Join(",", _confirmedWorking.Concat(_entryTicks.Keys));
        var (workingNow, doneNow, errorsNow, archivedNow) = await QueryWorkingAsync(must).ConfigureAwait(false);
        ApplyVerdicts(now, workingNow, doneNow, errorsNow, archivedNow, authoritative: false);
    }

    /// <summary>
    /// 共享裁决：把"工作/完成/错误/归档"名单折算成球体状态。
    /// authoritative=true（适配器快照）时：跳过入场去抖（事件即事实），并不在快照中的已确认工作立即移除。
    /// </summary>
    private void ApplyVerdicts(DateTime now, List<WorkItem> workingNow, List<WorkItem> doneNow, List<WorkItem> errorsNow, List<string> archivedNow, bool authoritative)
    {
        lock (_gate)
        {
            var prev = _state;
            string? tName = null;

            var workIds = new HashSet<string>(workingNow.Select(w => w.Id), StringComparer.OrdinalIgnoreCase);
            var doneIds = new HashSet<string>(doneNow.Select(w => w.Id), StringComparer.OrdinalIgnoreCase);
            var errorIds = new HashSet<string>(errorsNow.Select(w => w.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var w in workingNow.Concat(doneNow).Concat(errorsNow))
            {
                _titles[w.Id] = w.Title;
                if (w.MtimeMs > 0) _lastWriteUtc[w.Id] = DateTimeOffset.FromUnixTimeMilliseconds(w.MtimeMs).UtcDateTime;
            }

            // 入场去抖：连续 EntryDebounceTicks 拍在工作名单才确认"进行中"；新确认 = 新增进行的工作
            // 权威模式（适配器事件）跳过去抖——turn/start 即事实，无需两拍确认。
            bool newWorkAdded = false;
            foreach (var id in workIds)
            {
                int c = authoritative ? EntryDebounceTicks : _entryTicks.GetValueOrDefault(id) + 1;
                _entryTicks[id] = c;
                if (c >= EntryDebounceTicks && _confirmedWorking.Add(id)) newWorkAdded = true;   // 新加入 = 新增工作
            }
            foreach (var id in _entryTicks.Keys.Where(id => !workIds.Contains(id)).ToList()) _entryTicks.Remove(id);

            // 归档丢弃：确认工作中的会话已归档 → 立即丢掉此项（不算完成、不算错误，徽标同步移除）
            var archivedIds = new HashSet<string>(archivedNow, StringComparer.OrdinalIgnoreCase);
            foreach (var id in _confirmedWorking.ToList())
                if (archivedIds.Contains(id))
                {
                    _confirmedWorking.Remove(id);
                    _entryTicks.Remove(id);
                    _lastWriteUtc.Remove(id);
                }

            // 报错中断（内容权威信号）：已确认工作的会话末帧 turn/end 且 reason.kind=error → 错误
            string? failedTitle = null;
            foreach (var id in _confirmedWorking.ToList())
                if (errorIds.Contains(id))
                {
                    failedTitle = _titles.TryGetValue(id, out var tt) ? tt : _lastWorkingName;
                    _confirmedWorking.Remove(id);
                    _entryTicks.Remove(id);
                    _lastWriteUtc.Remove(id);
                }

            // 完成：已确认工作的会话出现在 done（末帧 turn/end 且非 error）→ 真完成
            string? completedTitle = null;
            foreach (var id in _confirmedWorking.ToList())
                if (doneIds.Contains(id))
                {
                    completedTitle = _titles.TryGetValue(id, out var tt) ? tt : _lastWorkingName;
                    _confirmedWorking.Remove(id);
                    _entryTicks.Remove(id);
                    _lastWriteUtc.Remove(id);
                }

            // 卡死兜底：确认工作的会话超过 10 分钟无写入 → 静默丢弃（不算完成）。
            // 仅限旧扫描模式：文件无写入 ≈ 会话真停了。权威模式下快照由 30s 心跳保鲜、
            // "working" 表示 turn/start 后尚无 turn/end——长 LLM 调用/长任务跑一小时也仍是进行中，
            // 若按 10 分钟丢弃，每小时活的工作会被反复"添加→误删"，徽标与思考态永远显示不出来。
            if (!authoritative)
                foreach (var id in _confirmedWorking.ToList())
                    if (_lastWriteUtc.TryGetValue(id, out var lw) && (now - lw) > StaleDrop)
                    {
                        _confirmedWorking.Remove(id);
                        _entryTicks.Remove(id);
                        _lastWriteUtc.Remove(id);
                    }

            // 权威模式：已确认工作不在快照任何名单（归档/插件修剪/异常消失）→ 立即移除，不等 10 分钟
            if (authoritative)
            {
                var seen = new HashSet<string>(workIds.Concat(doneIds).Concat(errorIds), StringComparer.OrdinalIgnoreCase);
                foreach (var id in _confirmedWorking.ToList())
                    if (!seen.Contains(id))
                    {
                        _confirmedWorking.Remove(id);
                        _entryTicks.Remove(id);
                        _lastWriteUtc.Remove(id);
                    }
            }

            bool thinking = _confirmedWorking.Count > 0;
            if (thinking) _lastActiveUtc = now;
            if (completedTitle is not null) _lastActiveUtc = now;
            if (failedTitle is not null) { _lastActiveUtc = now; _lastErrorUtc = now; }   // 错误态保持 60s

            bool errorFresh = (now - _lastErrorUtc).TotalSeconds <= 60;
            if (thinking && _confirmedWorking.Count > 0)
                _lastWorkingName = _titles.TryGetValue(_confirmedWorking.First(), out var ln) ? ln : _lastWorkingName;

            // 优先级：报错中断(内容权威) > 完成(内容权威) > 报错启发(控制台兜底,如崩溃无turn/end) > 有工作 > 静默
            // 注: 失败与成功都写 turn/end,由 reason.kind 区分; 内容信号优先于控制台启发,
            //     避免一次报错后 60s 内的正常完成被误判为错误。
            if (failedTitle is not null)
            {
                _state = OrbState.Error;
                tName = failedTitle;
            }
            else if (completedTitle is not null)
            {
                _state = OrbState.Ready;
                _readySinceUtc = now;
                _readyHadOthers = thinking;
                tName = completedTitle;
                _lastErrorUtc = DateTime.MinValue;   // 内容裁决成功完成 → 旧控制台报错作废(已被重试消化), 不再回头触发错误态
            }
            else if (errorFresh && !thinking)
            {
                _state = OrbState.Error;
                tName = _lastWorkingName;
            }
            else if (thinking)
            {
                if (_state == OrbState.Ready && _readyHadOthers && (now - _readySinceUtc).TotalSeconds < 6)
                {
                    // 6 秒确认窗：完成帧先保持「准备好」，到点再切思考
                }
                else _state = OrbState.Thinking;
            }
            else
            {
                if ((now - _lastActiveUtc).TotalSeconds >= _idleAfterSeconds) _state = OrbState.Idle;
                else if (_state == OrbState.Thinking) _state = OrbState.Ready;
                if (_state == OrbState.Error && !errorFresh) _state = (now - _lastActiveUtc).TotalSeconds >= _idleAfterSeconds ? OrbState.Idle : OrbState.Ready;
            }

            // 徽标：已确认工作的标题名单
            var nowTitles = _confirmedWorking.Select(id => _titles.TryGetValue(id, out var t) ? t : id)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            var prevTitles = _lastBadgeTitles;
            bool namesChanged = prevTitles.Count != nowTitles.Count || prevTitles.Where((t, i) => t != nowTitles[i]).Any();
            if (namesChanged) { _lastBadgeTitles = nowTitles; ActiveChanged?.Invoke(this, nowTitles); }

            if (_state != prev) FireTransition(prev, tName, completedTitle is not null);

            // 新增进行的工作（思考态）→ 立即插播"我开始工作啦~/嘿...嚯..."（50/50）
            if (newWorkAdded && _state == OrbState.Thinking)
                Bubble?.Invoke(this, new BubbleCue(BubbleKind.WorkStart, _rng.Next(2) == 0 ? "我开始工作啦~" : "嘿...嚯..."));

            Emit(_state);
        }
    }

    private List<string> _lastBadgeTitles = new();

    /// <summary>适配器快照失联阈值：插件心跳 30s，超过 90s 未更新视为 DSH 崩溃/未启用 → 回退旧扫描。</summary>
    private static readonly TimeSpan AdapterStale = TimeSpan.FromSeconds(90);

    /// <summary>
    /// 读取 dsh-launcher-adapter 插件的权威状态快照（&lt;DSH_HOME&gt;/launcher-adapter/state.json）。
    /// 文件缺失/损坏/过期 → null（回退旧逻辑）；alive=false（DSH 优雅退出）→ 空快照（立即清空工作中）。
    /// </summary>
    private (List<WorkItem> Working, List<WorkItem> Done, List<WorkItem> Errors, List<string> Archived)? TryReadAdapterSnapshot(DateTime nowUtc)
    {
        try
        {
            string file = Path.Combine(_paths.Home, "launcher-adapter", "state.json");
            if (!File.Exists(file)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            long ts = root.TryGetProperty("ts", out var tsEl) && tsEl.ValueKind == System.Text.Json.JsonValueKind.Number ? (long)tsEl.GetDouble() : 0;
            if (ts <= 0) return null;
            var tsUtc = DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime;
            if ((nowUtc - tsUtc) > AdapterStale || (nowUtc - tsUtc) < -AdapterStale) return null;

            var working = new List<WorkItem>();
            var done = new List<WorkItem>();
            var errors = new List<WorkItem>();
            bool alive = !root.TryGetProperty("alive", out var al) || al.ValueKind != System.Text.Json.JsonValueKind.False;
            if (alive && root.TryGetProperty("sessions", out var ss) && ss.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var prop in ss.EnumerateObject())
                {
                    var s = prop.Value;
                    string state = s.TryGetProperty("state", out var st) ? (st.GetString() ?? "") : "";
                    string title = s.TryGetProperty("title", out var te) ? (te.GetString() ?? "") : "";
                    string msg = s.TryGetProperty("msg", out var mg) ? (mg.GetString() ?? "") : "";
                    long at = s.TryGetProperty("at", out var atEl) && atEl.ValueKind == System.Text.Json.JsonValueKind.Number ? (long)atEl.GetDouble() : ts;
                    if (prop.Name.Length == 0) continue;
                    var item = new WorkItem(prop.Name, title.Length > 0 ? title : prop.Name, at, msg);
                    if (state == "working") working.Add(item);
                    else if (state == "error") errors.Add(item);
                    else done.Add(item);
                }
            return (working, done, errors, new List<string>());
        }
        catch { return null; }
    }

    /// <param name="completedNow">本次进入 Ready 是否为「内容确认的真完成」。归档丢弃/错误消退/静默降级的 Ready 不庆祝。</param>
    private void FireTransition(OrbState prev, string? tName, bool completedNow = false)
    {
        string n = string.IsNullOrWhiteSpace(tName) ? _lastWorkingName : tName!;
        if (_state == OrbState.Ready && completedNow)
            Bubble?.Invoke(this, new BubbleCue(BubbleKind.ReadyDone, "【" + n + "】任务完成~"));
        else if (_state == OrbState.Error)
            Bubble?.Invoke(this, new BubbleCue(BubbleKind.Error, "【" + n + "】出错啦！"));
        // 思考态不再发瞬态气泡——"深度发呆中......"是持久底气泡，由球端 SetState(Thinking) 直接显示
    }

    // ---------------------------------------------------------------

    /// <summary>廉价预筛：有没有会话文件在最近 N 秒内被写过（纯 stat）。</summary>
    private bool ScanAnyRecent(int recentSec)
    {
        try
        {
            string root = Path.Combine(_paths.Home, "sessions");
            if (!Directory.Exists(root)) return false;
            var cutoff = DateTime.UtcNow.AddSeconds(-recentSec);
            foreach (string g in Directory.EnumerateDirectories(root))
                foreach (string sd in Directory.EnumerateDirectories(g))
                    foreach (string f in Directory.EnumerateFiles(sd, "session*.jsonl.zstd"))
                        if (File.GetLastWriteTimeUtc(f) >= cutoff) return true;
        }
        catch { }
        return false;
    }

    private sealed record WorkItem(string Id, string Title, long MtimeMs, string Message = "");

    /// <summary>跑 session-states.mjs：内容判定工作/完成名单（含精确标题）。</summary>
    private async Task<(List<WorkItem> Working, List<WorkItem> Done, List<WorkItem> Errors, List<string> Archived)> QueryWorkingAsync(string mustCheckCsv)
    {
        var working = new List<WorkItem>();
        var done = new List<WorkItem>();
        var errors = new List<WorkItem>();
        var archived = new List<string>();
        try
        {
            string helper = Path.Combine(AppContext.BaseDirectory, "session-states.mjs");
            if (!File.Exists(helper)) return (working, done, errors, archived);
            string sessionsRoot = Path.Combine(_paths.Home, "sessions");
            string projcache = Path.Combine(_paths.Home, "storages", "session_projcache", "sessions");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = _paths.Node,
                Arguments = "\"" + helper + "\" \"" + sessionsRoot + "\" \"" + projcache + "\" \"" + mustCheckCsv + "\"",
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            // node 被杀软注入扫描/异常数据卡住时进程不死——无超时则 _busy 永真、监控从此定格。
            // 30s 兜底：超时杀进程树，本拍放弃，下一拍重来。
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string outp;
            try
            {
                outp = await p.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (working, done, errors, archived);
            }
            using var doc = System.Text.Json.JsonDocument.Parse(outp);
            foreach (var (list, key) in new[] { (working, "working"), (done, "done"), (errors, "errors") })
                if (doc.RootElement.TryGetProperty(key, out var arr))
                    foreach (var w in arr.EnumerateArray())
                    {
                        string id = w.GetProperty("id").GetString() ?? "";
                        string title = w.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "";
                        long mt = w.TryGetProperty("mtime", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Number ? (long)m.GetDouble() : 0;   // 浮点防御
                        string msg = w.TryGetProperty("message", out var mg) ? (mg.GetString() ?? "") : "";
                        if (id.Length > 0) list.Add(new WorkItem(id, title.Length > 0 ? title : id, mt, msg));
                    }
            // 归档名单: 纯 id 数组(助手已把归档会话从工作/完成/错误中剔除)
            if (doc.RootElement.TryGetProperty("archived", out var arch) && arch.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var a in arch.EnumerateArray())
                {
                    string id = a.ValueKind == System.Text.Json.JsonValueKind.String ? (a.GetString() ?? "") : "";
                    if (id.Length > 0) archived.Add(id);
                }
        }
        catch { }
        return (working, done, errors, archived);
    }

    private void Emit(OrbState s) => StateChanged?.Invoke(this, new StateChangedArgs(s, Texts[s]));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _timer.Dispose(); } catch { }
    }
}
