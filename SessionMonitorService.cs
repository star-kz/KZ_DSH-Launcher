using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace K_launcher;

/// <summary>
/// 悬浮球的会话状态来源（性能优先、版本无关）：
/// 不碰 DSH 的 WebSocket 协议，也不解析 zstd 会话内容（需要 DSH 自家解码管线，太重），
/// 每 2 秒扫一遍 ~/.dsh/sessions 下各 session*.jsonl.zstd 的写入时间（纯 stat，极廉价），
/// 按文件追踪活跃度；web 控制台输出里的终止性报错行做错误启发。
///
/// 状态机（严格按需求）：
///   思考   = 有会话正在进行（文件在最近 4 秒内被写入）
///   准备好 = 某任务刚完成（某文件由活跃转静默）；此时若其它会话仍在进行，则 6 秒后切回思考
///   待机   = 超过 3 分钟没有任何会话写入
///   错误   = web 控制台出现终止性报错行且活跃已停止；新活动或 60 秒后自动清除
/// </summary>
public sealed class SessionMonitorService : IDisposable
{
    public enum OrbState { Idle, Ready, Error, Thinking }

    public sealed record StateChangedArgs(OrbState State, string Text);

    /// <summary>状态变化时触发（可能在线程池线程，订阅方自行封送到 UI）。</summary>
    public event EventHandler<StateChangedArgs>? StateChanged;

    private readonly DshPaths _paths;
    private readonly int _idleAfterSeconds;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();

    private HashSet<string> _activePrev = new(StringComparer.OrdinalIgnoreCase);   // 上一拍活跃的会话
    private OrbState _state = OrbState.Idle;
    private DateTime _newestUtc = DateTime.MinValue;    // 全局最近一次写入
    private DateTime _readySinceUtc = DateTime.MinValue;// 进入「准备好」的时刻
    private bool _readyHadOthers;                       // 进入「准备好」时其它会话是否仍在进行
    private DateTime _lastErrorUtc = DateTime.MinValue;
    private bool _disposed;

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
        // 构造即创建但不启动：悬浮球显示时才 Start，隐藏时 Stop，零后台开销
        _timer = new System.Threading.Timer(Tick, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>开始监控（2 秒一拍，首拍立即）。</summary>
    public void Start()
    {
        if (_disposed) return;
        try { _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(2)); } catch { }
    }

    /// <summary>停止监控（悬浮球隐藏/退出时）。</summary>
    public void Stop()
    {
        try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
    }

    public OrbState Current { get { lock (_gate) return _state; } }

    /// <summary>状态对应的显示文案。</summary>
    public static string TextOf(OrbState s) => Texts[s];

    /// <summary>喂入一行 web 控制台输出：命中终止性报错模式时记入错误启发（工具报错但会话继续的不算）。</summary>
    public void NoteWebOutputLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        if (!LooksLikeTerminalRunError(line)) return;
        lock (_gate) _lastErrorUtc = DateTime.UtcNow;
    }

    /// <summary>终止性报错模式（保守小集合：会话/运行级失败；工具级失败会话继续走，不在此列）。</summary>
    private static bool LooksLikeTerminalRunError(string line)
    {
        string[] pats =
        {
            "turn failed", "run failed", "turn aborted", "run aborted",
            "fatal", "provider error", "llm request failed", "all models failed",
            "maximum retries", "gave up",
        };
        foreach (string p in pats)
            if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void Tick(object? _)
    {
        if (_disposed) return;
        try { Evaluate(); } catch { /* 监控永不抛出 */ }
    }

    private void Evaluate()
    {
        var now = DateTime.UtcNow;
        Dictionary<string, DateTime> writes = ScanWrites();
        var activeNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime newest = DateTime.MinValue;
        foreach (var kv in writes)
        {
            if (kv.Value > newest) newest = kv.Value;
            if ((now - kv.Value).TotalSeconds <= 4) activeNow.Add(kv.Key);
        }

        lock (_gate)
        {
            if (newest > _newestUtc) _newestUtc = newest;

            // 完成检测：上一拍活跃、这一拍静默的文件 = 刚完成的任务
            bool anyCompleted = false;
            foreach (string f in _activePrev)
                if (!activeNow.Contains(f)) { anyCompleted = true; break; }

            bool errorFresh = (now - _lastErrorUtc).TotalSeconds <= 60;

            // 顺序关键：报错终止优先于"正常完成"——带着新鲜报错停下的 run 是错误, 不是准备好
            if (errorFresh && activeNow.Count == 0)
            {
                _state = OrbState.Error;
            }
            else if (anyCompleted)
            {
                // 某任务完成 → 准备好；记下此刻是否还有别的会话在跑（决定 6 秒规则）
                _state = OrbState.Ready;
                _readySinceUtc = now;
                _readyHadOthers = activeNow.Count > 0;
            }
            else if (activeNow.Count > 0)
            {
                if (_state == OrbState.Ready && _readyHadOthers
                    && (now - _readySinceUtc).TotalSeconds < 6)
                {
                    // 6 秒确认窗：完成帧先保持「准备好」，到点再切思考
                }
                else
                {
                    _state = OrbState.Thinking;
                }
            }
            else
            {
                // 静默期：准备好保持到超时，再落入待机
                if ((now - _newestUtc).TotalSeconds >= _idleAfterSeconds)
                    _state = OrbState.Idle;
                else if (_state == OrbState.Thinking)
                    _state = OrbState.Ready;   // 兜底：活跃直停（未经过完成检测的边界）也先给准备好
                // Ready/Error 保持各自语义，Error 超 60s 后由 errorFresh 失效自然回退
                if (_state == OrbState.Error && !errorFresh)
                    _state = (now - _newestUtc).TotalSeconds >= _idleAfterSeconds ? OrbState.Idle : OrbState.Ready;
            }

            _activePrev = activeNow;
            Emit(_state);
        }
    }

    /// <summary>扫 sessions 树：每个会话文件的最近写入时间（UTC）。纯 stat，不读内容。</summary>
    private Dictionary<string, DateTime> ScanWrites()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string root = Path.Combine(_paths.Home, "sessions");
            if (!Directory.Exists(root)) return map;
            foreach (string group in Directory.EnumerateDirectories(root))
            {
                foreach (string sessionDir in Directory.EnumerateDirectories(group))
                {
                    foreach (string f in Directory.EnumerateFiles(sessionDir, "session*.jsonl.zstd"))
                    {
                        DateTime t;
                        try { t = File.GetLastWriteTimeUtc(f); } catch { continue; }
                        // 同目录可能同时存在 v3/v4 两个文件，取较新的一个代表该会话
                        string key = sessionDir;
                        if (!map.TryGetValue(key, out DateTime old) || t > old) map[key] = t;
                    }
                }
            }
        }
        catch { }
        return map;
    }

    private void Emit(OrbState s)
    {
        StateChanged?.Invoke(this, new StateChangedArgs(s, Texts[s]));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _timer.Dispose(); } catch { }
    }
}
