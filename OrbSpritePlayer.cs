using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace K_launcher;

/// <summary>
/// 悬浮球精灵图播放引擎：行动队列 + 状态权重抽取 + 6 秒一轮，切换动画无任何过渡直接切换。
/// 精灵图结构：720×720 竖排帧，总帧数 = 图高 / 720，一轮 6 秒，每帧 6000/N 毫秒。
/// 不看图片内容，只按结构加载使用。
/// </summary>
public sealed class OrbSpritePlayer
{
    public enum State { Idle, Ready, Error, Thinking }

    // ---- 输出（窗口 Rendering 循环读取） ----
    public ImageSource? CurrentFrame { get; private set; }
    public double CurrentOpacity { get; private set; } = 1.0;

    /// <summary>行动切换（换 sprite）时触发，用于粒子/Q弹联动。</summary>
    public event EventHandler? ActionChanged;

    /// <summary>精灵素材目录：安装目录下的 texture\（Pack-DSH 打包时随之分发，用户机器上随启动器就位）。</summary>
    private static readonly string SpriteDir = Path.Combine(AppContext.BaseDirectory, "texture");
    private const int FrameSize = 256;            // 帧渲染尺寸（显示 ≤160 DIP，150% 缩放才 240 物理像素）
    private const double CycleMs = 5400.0;        // 一轮 5.4 秒（每帧 = 5400 / 总帧数）

    // 状态权重表（总和不为 100 时按比例归一化）
    private static readonly (string Name, int W)[][] Weights =
    {
        /* Idle */     new[] { ("daze_sprite", 20), ("normal_sprite", 20), ("happy_sprite", 20), ("thinking_sprite", 20), ("cute_sprite", 20) },
        /* Ready */    new[] { ("cute_sprite", 60), ("happy_sprite", 40) },
        /* Error */    new[] { ("daze_sprite", 40), ("shock_sprite", 60) },
        /* Thinking */ new[] { ("thinking_sprite", 50), ("daze_sprite", 30), ("normal_sprite", 20) },
    };

    private readonly Random _rng = new();
    private readonly Queue<string> _queue = new();
    // 跨线程读写（UI 线程 Play/TrimCache vs 后台 LoadSpriteAsync 写入）必须用并发字典——
    // 普通 Dictionary 并发读写会内部状态损坏，小概率炸掉悬浮球动画线程。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource[]> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private State _state = State.Idle;
    private string? _playing;                 // 正在播放的 sprite
    private ImageSource[]? _frames;           // 当前帧序列
    private double _perFrameMs = 41.4;
    private double _elapsedMs;
    private int _frameIndex = -1;
    private string? _prefetching;

    /// <summary>当前状态（决定补充行动的权重表）。</summary>
    public void SetState(State s) { _state = s; }

    /// <summary>启动：补队列并播第一个行动。</summary>
    public void Start()
    {
        if (_playing is not null) return;
        Advance();
    }

    /// <summary>由窗口 Rendering 循环驱动；dtMs 为距上一拍的毫秒数。</summary>
    public void Tick(double dtMs)
    {
        if (_frames is null || _frames.Length == 0) return;
        _elapsedMs += dtMs;
        if (_elapsedMs >= CycleMs)
        {
            Advance();   // 一轮播完 = 一次行动完成 → 出队下一个
            return;
        }
        int idx = (int)(_elapsedMs / _perFrameMs);
        if (idx >= _frames.Length) idx = _frames.Length - 1;
        if (idx == _frameIndex) return;
        _frameIndex = idx;
        CurrentFrame = _frames[idx];
        // 无过渡直接切换：不透明度恒为 1
        CurrentOpacity = 1.0;
    }

    // ---------------------------------------------------------------

    /// <summary>行动完成 → 出队下一个；队列长度 ≤2 时按状态权重逐个补充到 >2（空队列立即补）。</summary>
    private void Advance()
    {
        if (_queue.Count == 0) _queue.Enqueue(Pick());          // 空队列立即追加
        string next = _queue.Dequeue();
        while (_queue.Count <= 2) _queue.Enqueue(Pick());       // 补充到 > 2
        TrimCache();   // 内存守卫：只留 正在播放+队列内，其余释放（每张解码 ~38MB）
        Play(next);
    }

    private string Pick()
    {
        var table = Weights[(int)_state];
        int total = 0;
        foreach (var it in table) total += it.W;
        int roll = _rng.Next(total);
        foreach (var it in table)
        {
            if (roll < it.W) return it.Name;
            roll -= it.W;
        }
        return table[0].Name;
    }

    private void Play(string name)
    {
        _playing = name;
        _elapsedMs = 0;
        _frameIndex = -1;

        if (_cache.TryGetValue(name, out var frames))
        {
            ApplyFrames(frames);
        }
        else
        {
            _frames = null;
            CurrentFrame = null;
            _ = LoadThenPlayAsync(name);   // 后台解码，好了自动开播
        }
        PrefetchNext();
        ActionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyFrames(ImageSource[] frames)
    {
        if (_playing is null) return;
        _frames = frames;
        _perFrameMs = CycleMs / frames.Length;   // 每帧显示时长 = 6000 / 总帧数
        _elapsedMs = 0;
        _frameIndex = -1;
    }

    private async Task LoadThenPlayAsync(string name)
    {
        var frames = await LoadSpriteAsync(name);
        if (frames is null) return;
        if (_playing != name) return;   // 期间已切走
        ApplyFrames(frames);
    }

    /// <summary>内存守卫：只保留 正在播放+队列内 的 sprite，其余从缓存释放（GC 回收大图）。</summary>
    private void TrimCache()
    {
        var keep = new HashSet<string>(_queue);
        if (_playing is not null) keep.Add(_playing);
        foreach (var k in _cache.Keys.ToList())
            if (!keep.Contains(k)) _cache.TryRemove(k, out _);
    }

    /// <summary>预取队列头部（下一个行动）的 sprite，利用当前 6 秒播放期后台解码。</summary>
    private void PrefetchNext()
    {
        if (!_queue.TryPeek(out string? next)) return;
        if (_cache.ContainsKey(next)) return;
        if (_prefetching == next) return;
        _prefetching = next;
        _ = Task.Run(async () =>
        {
            try { await LoadSpriteAsync(next); } catch { }
        });
    }

    /// <summary>加载并切帧（后台线程解码+冻结，UI 线程安全）。文件缺失/损坏返回 null。</summary>
    private async Task<ImageSource[]?> LoadSpriteAsync(string name)
    {
        if (_cache.TryGetValue(name, out var hit)) return hit;
        await _loadLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(name, out var again)) return again;
            string path = Path.Combine(SpriteDir, name + ".png");
            if (!File.Exists(path)) return null;

            // 关键教训：超长条带 alpha 的精灵图绝不能用 DecodePixelWidth 降采样——
            // WPF 加载期缩放会把透明边缘的白色渗进角色（洗白）。
            // 正确做法：全分辨率取帧 → RenderTargetBitmap 以 Pbgra32(预乘 alpha) 高质量缩放到帧尺寸。
            var frames = await Task.Run(() =>
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(path);
                bi.CacheOption = BitmapCacheOption.OnLoad;   // 全分辨率解码（大瞬时内存，用完即弃）
                bi.EndInit();
                int fw = bi.PixelWidth;                 // 720
                int count = bi.PixelHeight / fw;        // 总帧数 = 图高 / 帧高
                if (count <= 0) return null;
                var arr = new ImageSource[count];
                for (int i = 0; i < count; i++)
                {
                    var crop = new CroppedBitmap(bi, new Int32Rect(0, i * fw, fw, fw));
                    var dv = new DrawingVisual();
                    RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
                    using (var dc = dv.RenderOpen())
                        dc.DrawImage(crop, new Rect(0, 0, FrameSize, FrameSize));
                    var rtb = new RenderTargetBitmap(FrameSize, FrameSize, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(dv);
                    rtb.Freeze();
                    arr[i] = rtb;
                }
                return arr;
            }).ConfigureAwait(false);

            if (frames is not null)
            {
                _cache[name] = frames;
                if (_prefetching == name) _prefetching = null;
            }
            return frames;
        }
        catch { return null; }
        finally { _loadLock.Release(); }
    }
}
