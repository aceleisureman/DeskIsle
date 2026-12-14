using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopOrganizer.Services;

/// <summary>
/// 单枚托盘图标的抓帧器。缓存图标尺寸和托管像素，按帧给出指纹和与基准帧的差异比例。
/// <see cref="TrayIconFlashDetector"/> 和 <see cref="TrayIconWatcher"/> 共用这一套抓帧逻辑。
/// </summary>
internal sealed class TrayGlyphSampler : IDisposable
{
    // 逐枚回退诊断才延迟创建 GDI 对象。常态批量采样只保留托管像素。
    private Bitmap? _bitmap;
    private Graphics? _graphics;
    private readonly Rectangle _glyph;
    private readonly int _width;
    private readonly int _height;
    private readonly byte[] _pixels;
    private readonly byte[]? _baseline;
    private readonly int _pixelCount;
    private readonly bool _foregroundOnly;
    private bool _hasPixels;
    private bool _disposed;

    public TrayGlyphSampler(TrayIconEntry icon, bool keepBaseline = false, bool foregroundOnly = false)
    {
        Icon = icon;
        Key = TrayIconCatalog.Key(icon);
        _foregroundOnly = foregroundOnly;
        _glyph = icon.Glyph;
        _width = Math.Max(1, _glyph.Width);
        _height = Math.Max(1, _glyph.Height);
        _pixelCount = _width * _height;
        _pixels = new byte[_pixelCount * 4];
        if (keepBaseline) _baseline = new byte[_pixels.Length];
    }

    public TrayIconEntry Icon { get; }

    /// <summary>稳定标识，和 <see cref="TrayIconCatalog.Key"/> 一致。</summary>
    public string Key { get; }

    public static TrayGlyphSampler? TryCreate(TrayIconEntry icon, bool keepBaseline = false, bool foregroundOnly = false)
    {
        try
        {
            return new TrayGlyphSampler(icon, keepBaseline, foregroundOnly);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>同一采集线程复用整帧资源。每批只锁定和读取一次 GDI 位图，随后在托管内存中切片。</summary>
    internal sealed class FrameBuffer : IDisposable
    {
        private Bitmap? _bitmap;
        private Graphics? _graphics;
        private byte[] _pixels = [];
        private Rectangle _origin;
        private bool _disposed;

        public bool TryCapture(IReadOnlyList<TrayGlyphSampler> samplers)
        {
            _origin = Rectangle.Empty;
            if (_disposed) return false;
            var left = int.MaxValue;
            var top = int.MaxValue;
            var right = int.MinValue;
            var bottom = int.MinValue;
            for (var index = 0; index < samplers.Count; index++)
            {
                var glyph = samplers[index]._glyph;
                if (glyph.Width <= 0 || glyph.Height <= 0) continue;
                left = Math.Min(left, glyph.Left);
                top = Math.Min(top, glyph.Top);
                right = Math.Max(right, glyph.Right);
                bottom = Math.Max(bottom, glyph.Bottom);
            }
            if (left == int.MaxValue) return false;

            try
            {
                var width = checked(right - left);
                var height = checked(bottom - top);
                if (width <= 0 || height <= 0) return false;
                // 悬停会暂时排除边缘图标，只扩容不缩小，避免范围来回变化时重复创建 GDI 对象。
                if (_bitmap is null || _bitmap.Width < width || _bitmap.Height < height)
                    Resize(Math.Max(width, _bitmap?.Width ?? 0), Math.Max(height, _bitmap?.Height ?? 0));
                _graphics!.CopyFromScreen(left, top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                var data = _bitmap!.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try { CopyRows(data, _pixels, width, height); }
                finally { _bitmap.UnlockBits(data); }
                _origin = new Rectangle(left, top, width, height);
                return true;
            }
            catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException
                or OutOfMemoryException or OverflowException)
            {
                return false;
            }
        }

        private void Resize(int width, int height)
        {
            var pixels = new byte[checked(width * height * 4)];
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            Graphics graphics;
            try { graphics = Graphics.FromImage(bitmap); }
            catch { bitmap.Dispose(); throw; }
            _graphics?.Dispose();
            _bitmap?.Dispose();
            _bitmap = bitmap;
            _graphics = graphics;
            _pixels = pixels;
        }

        internal bool TryCopyTo(Rectangle glyph, byte[] destination)
        {
            if (_disposed || _origin.IsEmpty || glyph.Width <= 0 || glyph.Height <= 0) return false;
            var x = (long)glyph.Left - _origin.Left;
            var y = (long)glyph.Top - _origin.Top;
            if (x < 0 || y < 0 || x + glyph.Width > _origin.Width || y + glyph.Height > _origin.Height
                || (long)glyph.Width * glyph.Height * 4 != destination.Length) return false;
            var rowBytes = glyph.Width * 4;
            var sourceStride = _origin.Width * 4;
            var sourceOffset = (int)y * sourceStride + (int)x * 4;
            for (var row = 0; row < glyph.Height; row++)
                Buffer.BlockCopy(_pixels, sourceOffset + row * sourceStride, destination, row * rowBytes, rowBytes);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _origin = Rectangle.Empty;
            _graphics?.Dispose();
            _bitmap?.Dispose();
            _graphics = null;
            _bitmap = null;
            _pixels = [];
        }
    }

    /// <summary>读取本批已复制的像素，不再为每枚图标锁定 GDI 位图。</summary>
    public bool TryReadFrom(FrameBuffer frame, out uint fingerprint)
    {
        fingerprint = 0;
        _hasPixels = false;
        if (_disposed || !frame.TryCopyTo(_glyph, _pixels)) return false;
        _hasPixels = true;
        fingerprint = Fingerprint(_pixels);
        return true;
    }

    // 输出始终按从上到下的紧密 BGRA 行排列，兼容带填充和负 stride 的 GDI 位图。
    private static void CopyRows(BitmapData data, byte[] destination, int width, int height)
    {
        var rowBytes = checked(width * 4);
        if (Math.Abs((long)data.Stride) < rowBytes) throw new ArgumentException("位图行跨度小于像素宽度。", nameof(data));
        if (data.Stride == rowBytes)
        {
            Marshal.Copy(data.Scan0, destination, 0, checked(rowBytes * height));
            return;
        }
        for (var row = 0; row < height; row++)
            Marshal.Copy(IntPtr.Add(data.Scan0, checked(row * data.Stride)), destination, row * rowBytes, rowBytes);
    }

    /// <summary>抓一帧。锁屏、独占全屏、显示器热插拔都会让 BitBlt 失败，此时返回 false。</summary>
    public bool TryRead(out uint fingerprint)
    {
        fingerprint = 0;
        _hasPixels = false;
        if (_disposed || _glyph.Width <= 0 || _glyph.Height <= 0) return false;

        try
        {
            EnsureLegacyBitmap();
            _graphics!.CopyFromScreen(_glyph.Left, _glyph.Top, 0, 0, _bitmap!.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException
            or OutOfMemoryException or OverflowException)
        {
            return false;
        }

        BitmapData? data = null;
        try
        {
            data = _bitmap!.LockBits(new Rectangle(0, 0, _width, _height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            CopyRows(data, _pixels, _width, _height);
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException
            or OutOfMemoryException or OverflowException) { return false; }
        finally
        {
            if (data is not null) _bitmap!.UnlockBits(data);
        }

        _hasPixels = true;
        fingerprint = Fingerprint(_pixels);
        return true;
    }

    private void EnsureLegacyBitmap()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TrayGlyphSampler));
        if (_bitmap is not null) return;
        var bitmap = new Bitmap(_width, _height, PixelFormat.Format32bppArgb);
        Graphics graphics;
        try { graphics = Graphics.FromImage(bitmap); }
        catch { bitmap.Dispose(); throw; }
        _bitmap = bitmap;
        _graphics = graphics;
    }

    /// <summary>把当前帧记成基准帧（变化比例以它为分母）。</summary>
    public void StoreBaseline()
    {
        if (_hasPixels && !_disposed && _baseline is not null) Buffer.BlockCopy(_pixels, 0, _baseline, 0, _pixels.Length);
    }

    /// <summary>
    /// 从一张已经抓好的整条托盘截图里切出本图标的像素。
    /// 单枚 <see cref="TryRead"/> 走一次 BitBlt 要 ~16ms（等 DWM 合成），十枚就是 160ms；
    /// 整条托盘一次抓完再切片，成本直接降到一次。
    /// </summary>
    public bool TryReadFrom(Bitmap frame, Point frameOrigin, out uint fingerprint)
    {
        fingerprint = 0;
        _hasPixels = false;
        if (_disposed) return false;
        var glyph = _glyph;
        if (glyph.Width <= 0 || glyph.Height <= 0) return false;

        var source = new Rectangle(glyph.Left - frameOrigin.X, glyph.Top - frameOrigin.Y, glyph.Width, glyph.Height);
        if (source.Left < 0 || source.Top < 0 || source.Right > frame.Width || source.Bottom > frame.Height)
        {
            // 截图范围算错了就退回逐枚抓，宁可慢也不要读错像素。
            return TryRead(out fingerprint);
        }

        try
        {
            var data = frame.LockBits(source, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                CopyRows(data, _pixels, _width, _height);
            }
            finally
            {
                frame.UnlockBits(data);
            }
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException
            or OutOfMemoryException or OverflowException)
        {
            return TryRead(out fingerprint);
        }

        _hasPixels = true;
        fingerprint = Fingerprint(_pixels);
        return true;
    }

    /// <summary>
    /// 一批图标共用一次整条托盘截图：算出所有图标本体的并集区域，抓一次，再逐个切片。
    /// 返回与 <paramref name="samplers"/> 等长的结果，true 表示这一枚读到了。
    /// </summary>
    public static Bitmap? CaptureFrame(IEnumerable<TrayGlyphSampler> samplers, out Rectangle origin, out List<TrayGlyphSampler> members)
    {
        origin = Rectangle.Empty;
        members = new List<TrayGlyphSampler>();

        var left = int.MaxValue;
        var top = int.MaxValue;
        var right = int.MinValue;
        var bottom = int.MinValue;
        foreach (var sampler in samplers)
        {
            var glyph = sampler._glyph;
            if (glyph.Width <= 0 || glyph.Height <= 0) continue;
            members.Add(sampler);
            left = Math.Min(left, glyph.Left);
            top = Math.Min(top, glyph.Top);
            right = Math.Max(right, glyph.Right);
            bottom = Math.Max(bottom, glyph.Bottom);
        }

        if (members.Count == 0) return null;

        origin = Rectangle.FromLTRB(left, top, right, bottom);
        if (origin.Width <= 0 || origin.Height <= 0) return null;

        Bitmap? frame = null;
        try
        {
            frame = new Bitmap(origin.Width, origin.Height, PixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(frame);
            graphics.CopyFromScreen(origin.Left, origin.Top, 0, 0, frame.Size, CopyPixelOperation.SourceCopy);
            return frame;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            frame?.Dispose();
            return null;
        }
    }

    /// <summary>当前帧相对基准帧的变化像素比例。</summary>
    public double ChangedFraction(double tolerance)
    {
        if (!_hasPixels || _baseline is null || _pixelCount == 0) return 0;
        var changed = 0;
        for (var offset = 0; offset < _pixels.Length; offset += 4)
        {
            var diff = Math.Abs(_pixels[offset] - _baseline[offset])
                       + Math.Abs(_pixels[offset + 1] - _baseline[offset + 1])
                       + Math.Abs(_pixels[offset + 2] - _baseline[offset + 2]);
            if (diff > tolerance * 3) changed++;
        }
        return (double)changed / _pixelCount;
    }

    // 批量切片只写入 _pixels，_bitmap 仅供单枚抓屏使用。屏幕 RGB 已经合成，GDI 返回的 alpha 不可靠。
    private byte[] CopyScreenPixels()
    {
        var pixels = (byte[])_pixels.Clone();
        for (var offset = 3; offset < pixels.Length; offset += 4) pixels[offset] = 255;
        return pixels;
    }

    /// <summary>当前帧的位图副本，调用方负责释放。</summary>
    public Bitmap? Snapshot() => _hasPixels && !_disposed ? CreateSnapshot(CopyScreenPixels()) : null;

    /// <summary>
    /// 当前帧的位图副本，并把“从边框连通过去的背景像素”抠成透明。
    /// 托盘图标在任务栏上是浮在底色上的，不抠的话贴进面板会带一圈方块底。
    /// 细线图标在较大的裁剪区域里占比很小。只排除纯背景和零星噪点，留待下一帧补图。
    /// </summary>
    public Bitmap? SnapshotKeyed(int tolerance = 26)
    {
        if (!_hasPixels || _disposed) return null;
        var width = _width;
        var height = _height;
        var background = GuessBackground();
        var keyed = CopyScreenPixels();
        var visited = new bool[_pixelCount];
        var queue = new Queue<int>();

        // 从四条边的像素起做洪水填充：只有和背景色相近、且能从边界连通过来的才抠掉，
        // 这样图标内部同色的部分不会被挖空。
        for (var x = 0; x < width; x++)
        {
            Enqueue(x, 0);
            Enqueue(x, height - 1);
        }
        for (var y = 0; y < height; y++)
        {
            Enqueue(0, y);
            Enqueue(width - 1, y);
        }

        while (queue.Count > 0)
        {
            var index = queue.Dequeue();
            var offset = index * 4;
            if (!IsBackground(keyed, offset, background, tolerance)) continue;
            keyed[offset + 3] = 0;

            var x = index % width;
            var y = index / width;
            if (x > 0) Enqueue(x - 1, y);
            if (x < width - 1) Enqueue(x + 1, y);
            if (y > 0) Enqueue(x, y - 1);
            if (y < height - 1) Enqueue(x, y + 1);
        }

        var opaque = 0;
        for (var offset = 3; offset < keyed.Length; offset += 4) if (keyed[offset] != 0) opaque++;
        return opaque < 4 ? null : CreateSnapshot(keyed);

        void Enqueue(int x, int y)
        {
            var index = y * width + x;
            if (index < 0 || index >= _pixelCount || visited[index]) return;
            visited[index] = true;
            queue.Enqueue(index);
        }
    }

    private Bitmap? CreateSnapshot(byte[] pixels)
    {
        Bitmap? result = null;
        try
        {
            result = new Bitmap(_width, _height, PixelFormat.Format32bppArgb);
            var data = result.LockBits(new Rectangle(Point.Empty, result.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            }
            finally
            {
                result.UnlockBits(data);
            }
            return result;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
        {
            result?.Dispose();
            return null;
        }
    }

    /// <summary>取四角像素的代表色当背景：托盘图标（哪怕是实色方块）四角通常是底色或圆角缺口。</summary>
    private (byte B, byte G, byte R) GuessBackground()
    {
        Span<int> corners = stackalloc int[4]
        {
            0,
            _width - 1,
            (_height - 1) * _width,
            (_height - 1) * _width + _width - 1,
        };

        // 取四角里出现最多的那一个（量化到 8 级，抗一点压缩噪声）。
        Span<int> buckets = stackalloc int[4];
        var winner = 0;
        var bestCount = 0;
        for (var i = 0; i < corners.Length; i++)
        {
            var offset = corners[i] * 4;
            var key = (_pixels[offset] >> 3) << 10 | (_pixels[offset + 1] >> 3) << 5 | (_pixels[offset + 2] >> 3);
            buckets[i] = key;
            var count = 1;
            for (var j = 0; j < i; j++)
                if (buckets[j] == key) count++;
            if (count <= bestCount) continue;
            winner = offset;
            bestCount = count;
        }
        return (_pixels[winner], _pixels[winner + 1], _pixels[winner + 2]);
    }

    private static bool IsBackground(byte[] pixels, int offset, (byte B, byte G, byte R) background, int tolerance) =>
        Math.Abs(pixels[offset] - background.B) <= tolerance
        && Math.Abs(pixels[offset + 1] - background.G) <= tolerance
        && Math.Abs(pixels[offset + 2] - background.R) <= tolerance;

    private uint Fingerprint(byte[] pixels)
    {
        unchecked
        {
            var hash = 2166136261u;
            var background = _foregroundOnly ? GuessBackground() : default;
            for (var offset = 0; offset < pixels.Length; offset += 4)
            {
                // 只在 Dock 的实时采样中屏蔽背景。保留像素位置，独立诊断仍比较完整帧。
                if (_foregroundOnly && IsBackground(pixels, offset, background, 26))
                {
                    hash = (hash ^ 0xffu) * 16777619u;
                    continue;
                }
                // 8 为量化步长：压掉 DWM 抖动噪声，又留得住图标状态差异。
                hash = (hash ^ (uint)(pixels[offset] >> 3)) * 16777619u;
                hash = (hash ^ (uint)(pixels[offset + 1] >> 3)) * 16777619u;
                hash = (hash ^ (uint)(pixels[offset + 2] >> 3)) * 16777619u;
            }
            return hash;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hasPixels = false;
        _graphics?.Dispose();
        _bitmap?.Dispose();
        _graphics = null;
        _bitmap = null;
    }
}
