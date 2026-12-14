using System.Drawing;
using System.Runtime.InteropServices;
using DesktopOrganizer.Native;

namespace DesktopOrganizer.Services;

/// <summary>一枚托盘图标在一段采样窗口里的变化情况。</summary>
public sealed class TrayIconFlashState
{
    public string Name { get; init; } = "";

    public TrayIconZone Zone { get; init; }

    /// <summary>被采样的图标本体区域。</summary>
    public Rectangle Glyph { get; init; }

    public int Frames { get; init; }

    /// <summary>采样期内出现过的不同像素状态数量。闪动通常为 2（原图 / 提示图）。</summary>
    public int DistinctStates { get; init; }

    /// <summary>状态翻转次数（变 / 变回）。真正的闪动会 ≥ 2。</summary>
    public int Transitions { get; init; }

    /// <summary>相对首帧变化像素的峰值比例，用来区分“真的在动”和“抗锯齿噪点”。</summary>
    public double ChangedFraction { get; init; }

    /// <summary>采样期内光标停留在该图标上，像素变化可能只是悬停高亮。</summary>
    public bool WasHovered { get; init; }

    public bool IsFlashing { get; init; }

    public override string ToString() =>
        $"{(IsFlashing ? "闪动" : "静止")} {Name} states={DistinctStates} transitions={Transitions} peak={ChangedFraction:P1}";
}

/// <summary>
/// 托盘图标“闪动 / 动画”检测。UIA 不暴露闪动状态，这里按屏幕像素逐帧比对：
/// 图标区域出现两种以上稳定状态、且来回翻转两次以上，就判定为闪动。
/// </summary>
public static class TrayIconFlashDetector
{
    /// <summary>最近一次抓屏失败的原因，供诊断用；成功时为 null。</summary>
    public static string? LastCaptureError { get; private set; }

    /// <summary>采样若干帧，返回每枚图标的变化结论。</summary>
    /// <param name="icons">来源一般是 <see cref="TrayIconCatalog.Capture"/> 的结果。</param>
    /// <param name="frames">采样帧数，默认 15 帧。</param>
    /// <param name="intervalMs">帧间隔，默认 80ms（合计约 1.2 秒）。</param>
    /// <param name="pixelTolerance">单通道差值容忍度，低于它的抖动视为抗锯齿噪声。</param>
    /// <param name="changeThreshold">单帧变化像素占比超过它才算“状态变了”。</param>
    public static IReadOnlyList<TrayIconFlashState> Observe(
        IReadOnlyList<TrayIconEntry> icons,
        int frames = 15,
        int intervalMs = 80,
        double pixelTolerance = 20,
        double changeThreshold = 0.01)
    {
        if (icons.Count == 0) return Array.Empty<TrayIconFlashState>();
        frames = Math.Clamp(frames, 3, 60);
        intervalMs = Math.Clamp(intervalMs, 30, 500);

        var samplers = new List<Sampler>(icons.Count);
        try
        {
            foreach (var icon in icons)
            {
                var sampler = Sampler.TryCreate(icon);
                if (sampler is not null) samplers.Add(sampler);
            }
            if (samplers.Count == 0) return Array.Empty<TrayIconFlashState>();

            for (var frame = 0; frame < frames; frame++)
            {
                var cursorKnown = NativeMethods.GetCursorPos(out var cursor);
                foreach (var sampler in samplers)
                {
                    if (!sampler.Capture(out var fingerprint)) continue;
                    if (cursorKnown && sampler.Icon.Bounds.Contains(cursor.X, cursor.Y)) sampler.Hovered = true;
                    sampler.Push(fingerprint, frame, pixelTolerance, changeThreshold);
                }
                if (frame < frames - 1) Thread.Sleep(intervalMs);
            }

            return samplers.Select(sampler => sampler.ToState(frames)).ToArray();
        }
        finally
        {
            foreach (var sampler in samplers) sampler.Dispose();
        }
    }

    /// <summary>抓一枚图标当前的位图，给自绘面板当图标源用；抓不到返回 null。</summary>
    public static Bitmap? CaptureGlyph(TrayIconEntry icon)
    {
        try
        {
            using var sampler = new TrayGlyphSampler(icon);
            if (!sampler.TryRead(out _))
            {
                LastCaptureError = "图标区域抓屏失败";
                return null;
            }
            LastCaptureError = null;
            return sampler.Snapshot();
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
        {
            LastCaptureError = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    private sealed class Sampler : IDisposable
    {
        private readonly TrayGlyphSampler _sampler;
        private readonly HashSet<uint> _states = new();
        private int _lastChanged = -1;
        private int _transitions;
        private double _peak;

        private Sampler(TrayGlyphSampler sampler) => _sampler = sampler;

        public TrayIconEntry Icon => _sampler.Icon;

        public bool Hovered { get; set; }

        public static Sampler? TryCreate(TrayIconEntry icon)
        {
            var sampler = TrayGlyphSampler.TryCreate(icon, keepBaseline: true);
            return sampler is null ? null : new Sampler(sampler);
        }

        public bool Capture(out uint fingerprint)
        {
            if (_sampler.TryRead(out fingerprint)) return true;
            LastCaptureError = "图标区域抓屏失败";
            return false;
        }

        public void Push(uint fingerprint, int frame, double tolerance, double threshold)
        {
            _states.Add(fingerprint);
            if (frame == 0)
            {
                _sampler.StoreBaseline();
                return;
            }

            var fraction = _sampler.ChangedFraction(tolerance);
            var changed = fraction > threshold ? 1 : 0;
            if (_lastChanged >= 0 && changed != _lastChanged) _transitions++;
            _lastChanged = changed;
            if (fraction > _peak) _peak = fraction;
        }

        public TrayIconFlashState ToState(int frames) => new()
        {
            Name = Icon.Name,
            Zone = Icon.Zone,
            Glyph = Icon.Glyph,
            Frames = frames,
            DistinctStates = _states.Count,
            Transitions = _transitions,
            ChangedFraction = _peak,
            WasHovered = Hovered,
            IsFlashing = !Hovered && _states.Count >= 2 && _transitions >= 2,
        };

        public void Dispose() => _sampler.Dispose();
    }
}
