using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Services;

/// <summary>把托盘图标的 GDI 位图转成 WPF 能用的冻结位图源。</summary>
internal static class TrayGlyphImage
{
    public static BitmapSource? ToImageSource(Bitmap bitmap)
    {
        BitmapSource? source = null;
        try
        {
            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                source = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Bgra32, null,
                    data.Scan0, data.Stride * bitmap.Height, data.Stride);
                source.Freeze();
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or InvalidOperationException)
        {
            return null;
        }
        return source;
    }

    /// <summary>直接复用本次采样的像素，不再单独抓屏。</summary>
    public static BitmapSource? FromSample(TrayGlyphSampler sampler)
    {
        using var glyph = sampler.SnapshotKeyed();
        return glyph is null ? null : AppIconFrames.Normalize(ToImageSource(glyph)) as BitmapSource;
    }

    /// <summary>浮层显示期间一次抓取所有隐藏图标，关闭后再匹配高清图标。</summary>
    public static Dictionary<string, BitmapSource> CaptureScreenMany(IEnumerable<TrayIconEntry> icons)
    {
        var results = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        var stamp = TrayEventLog.Stamp();

        var samplers = new List<TrayGlyphSampler>();
        foreach (var icon in icons)
        {
            var sampler = TrayGlyphSampler.TryCreate(icon);
            if (sampler is not null) samplers.Add(sampler);
        }
        if (samplers.Count == 0) return results;

        try
        {
            var frame = TrayGlyphSampler.CaptureFrame(samplers, out var origin, out var members);
            if (frame is null)
            {
                // 整条抓屏失败就退回逐枚，慢但能出图。
                foreach (var sampler in samplers)
                {
                    if (!sampler.TryRead(out _)) continue;
                    if (FromSample(sampler) is { } source) results[sampler.Key] = source;
                }
                TrayEventLog.Event("glyph.captureMany", TrayEventLog.Elapsed(stamp), $"fallback=1 count={results.Count}");
                return results;
            }

            using (frame)
            {
                foreach (var sampler in members)
                {
                    if (!sampler.TryReadFrom(frame, origin.Location, out _)) continue;
                    if (FromSample(sampler) is { } source) results[sampler.Key] = source;
                }
            }
            TrayEventLog.Event("glyph.captureMany", TrayEventLog.Elapsed(stamp),
                $"count={results.Count} frame={origin.Width}x{origin.Height}");
        }
        finally
        {
            foreach (var sampler in samplers) sampler.Dispose();
        }

        return results;
    }
}
