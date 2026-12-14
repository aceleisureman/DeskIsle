using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Services;

/// <summary>一次缩略图请求的结果。</summary>
internal readonly record struct ThumbnailResult(BitmapSource? Bitmap, bool IsStale, string? Reason)
{
    public static ThumbnailResult Miss(string reason) => new(null, false, reason);
}

/// <summary>
/// 抓取某个顶层窗口的一张预览位图。
///
/// Windows 本身没有“把某个窗口截成位图”的直达 API：任务栏/Aero Peek 用的是 DWM 的
/// 实时缩略图（DwmRegisterThumbnail），它只能把画面合成进自己的窗口，拿不到像素。
/// 所以这里走 PrintWindow(PW_RENDERFULLCONTENT)：对大多数 Win32/UWP 窗口能拿到
/// 即便被遮挡或不在屏幕内的完整内容；失败时退回窗口 DC 的 BitBlt。
/// 结果缩到预览卡片尺寸后 Freeze，可安全跨线程交给 UI。
///
/// <para>
/// 最小化的窗口抓不到画面（窗口矩形会缩成 -32000 处的 160x28 幽灵矩形，PrintWindow
/// 只返回一张废图），所以每次成功的画面都按窗口句柄缓存一份，抓不到时回退到缓存并标记
/// <see cref="ThumbnailResult.IsStale"/>，界面上提示“最小化 · 上次画面”。
/// </para>
/// </summary>
internal static class WindowThumbnailService
{
    private const uint PwRenderFullContent = 2;
    private const uint Srccopy = 0x00CC0020;
    private const uint BiRgb = 0;
    private const int DibRgbColors = 0;
    private const int DwmwaExtendedFrameBounds = 9;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    // 整幅图的亮度差小于这个阈值就当作空白帧（最小化或 GPU 独占的窗口经常这样）。
    private const int BlankLumaRange = 6;
    // 最小化窗口停在 -32000；用这个界限而不是精确值，免得被 DPI 折算带偏。
    private const int MinimizedOrigin = -10000;
    // 缓存条数上限：预览最多 12 张，留一倍余量足够，再多就是泄漏。
    private const int CacheLimit = 24;

    /// <summary>缓存住的上一次画面：句柄 + 进程号一起校验，防止句柄被复用后显示成别人的窗口。</summary>
    private sealed record CachedThumbnail(BitmapSource Bitmap, uint ProcessId, DateTime CapturedAt);

    private static readonly object CacheGate = new();
    private static readonly Dictionary<IntPtr, CachedThumbnail> Cache = new();

    /// <summary>缓存命中次数与未命中次数，诊断用。</summary>
    internal static (int Hits, int Misses) CacheStats
    {
        get { lock (CacheGate) return (_cacheHits, _cacheMisses); }
    }

    private static int _cacheHits;
    private static int _cacheMisses;

    /// <summary>
    /// 抓一张预览图。窗口最小化、挂起、已销毁或返回空白帧时回退到缓存画面。
    /// 必须在后台线程调用：PrintWindow 是同步调用，目标卡住会跟着卡住。
    /// </summary>
    internal static ThumbnailResult Capture(IntPtr hwnd, int maxEdge = 900)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return ThumbnailResult.Miss("窗口已关闭");

        if (IsIconic(hwnd))
        {
            // 最小化：直接走缓存，不去碰那张 160x28 的幽灵矩形。
            return FromCache(hwnd, "窗口已最小化") ?? ThumbnailResult.Miss("窗口已最小化，暂无缓存画面");
        }

        if (!IsResponding(hwnd)) return FromCache(hwnd, "窗口无响应") ?? ThumbnailResult.Miss("窗口无响应");
        if (!GetWindowRect(hwnd, out var bounds)) return ThumbnailResult.Miss("读不到窗口位置");

        // 有些应用最小化后仍报告非最小化状态，只能靠这个 -32000 的坐标认出来。
        if (bounds.Left <= MinimizedOrigin || bounds.Top <= MinimizedOrigin)
            return FromCache(hwnd, "窗口已最小化") ?? ThumbnailResult.Miss("窗口已最小化，暂无缓存画面");

        int frameWidth = bounds.Right - bounds.Left, frameHeight = bounds.Bottom - bounds.Top;
        if (frameWidth < 16 || frameHeight < 16 || frameWidth > 16000 || frameHeight > 16000)
            return FromCache(hwnd, "窗口尺寸异常") ?? ThumbnailResult.Miss("窗口尺寸异常");
        var (cropX, cropY, width, height) = ReadVisibleArea(hwnd, bounds, frameWidth, frameHeight);

        var bitmap = CaptureLive(hwnd, frameWidth, frameHeight, cropX, cropY, width, height, maxEdge);
        if (bitmap is not null)
        {
            Store(hwnd, bitmap);
            return new ThumbnailResult(bitmap, false, null);
        }

        return FromCache(hwnd, "抓不到当前画面") ?? ThumbnailResult.Miss("该窗口暂时无法预览");
    }

    private static BitmapSource? CaptureLive(IntPtr hwnd, int frameWidth, int frameHeight,
        int cropX, int cropY, int width, int height, int maxEdge)
    {
        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, dib = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            // 32 位 DIB：省掉 GetDIBits 的第二次拷贝，bits 直接就是 Bgra32 像素。
            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = frameWidth,
                    Height = -frameHeight, // 负高度 = 自上而下，和 WPF 的行序一致
                    Planes = 1,
                    BitCount = 32,
                    Compression = BiRgb,
                },
            };
            dib = CreateDIBSection(memDc, ref info, DibRgbColors, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;
            previous = SelectObject(memDc, dib);

            if (!PrintWindow(hwnd, memDc, PwRenderFullContent))
            {
                // PrintWindow 少数窗口会失败（自绘/无 WM_PRINT 处理）；退一步截可见部分。
                var windowDc = GetWindowDC(hwnd);
                if (windowDc == IntPtr.Zero) return null;
                try { BitBlt(memDc, 0, 0, frameWidth, frameHeight, windowDc, 0, 0, Srccopy); }
                finally { ReleaseDC(hwnd, windowDc); }
            }

            var full = RentBuffer(ref _fullBuffer, frameWidth * 4 * frameHeight);
            Marshal.Copy(bits, full, 0, full.Length);

            // PrintWindow 按窗口矩形起画，Win10 起四周有不可见边框，这里按 DWM 的可见区域裁掉，
            // 同一次遍历里直接做盒式缩放（预览卡片只需要几百像素宽，没必要留一张原尺寸位图）。
            var edge = Math.Max(width, height);
            var scale = edge > maxEdge ? maxEdge / (double)edge : 1;
            int targetWidth = Math.Max(1, (int)Math.Round(width * scale));
            int targetHeight = Math.Max(1, (int)Math.Round(height * scale));
            var pixels = RentBuffer(ref _previewBuffer, targetWidth * 4 * targetHeight);
            if (!Resample(full, frameWidth, cropX, cropY, width, height, pixels, targetWidth, targetHeight))
                return null;

            var bitmap = BitmapSource.Create(targetWidth, targetHeight, 96, 96,
                PixelFormats.Bgra32, null, pixels, targetWidth * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or ExternalException or OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"抓取窗口预览失败：{ex.Message}");
            return null;
        }
        finally
        {
            if (memDc != IntPtr.Zero && previous != IntPtr.Zero) SelectObject(memDc, previous);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void Store(IntPtr hwnd, BitmapSource bitmap)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        lock (CacheGate)
        {
            Cache[hwnd] = new CachedThumbnail(bitmap, pid, DateTime.UtcNow);
            if (Cache.Count <= CacheLimit) return;

            // 超限就丢掉最旧的一半，比逐条 LRU 便宜且够用。
            foreach (var key in Cache.OrderBy(pair => pair.Value.CapturedAt)
                         .Take(Cache.Count - CacheLimit).Select(pair => pair.Key).ToArray())
            {
                Cache.Remove(key);
            }
        }
    }

    private static ThumbnailResult? FromCache(IntPtr hwnd, string reason)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        lock (CacheGate)
        {
            if (!Cache.TryGetValue(hwnd, out var entry) || entry.ProcessId != pid)
            {
                _cacheMisses++;
                return null;
            }
            _cacheHits++;
            return new ThumbnailResult(entry.Bitmap, true, reason);
        }
    }

    /// <summary>句柄被新窗口复用时，旧缓存必须作废。</summary>
    internal static void Forget(IntPtr hwnd)
    {
        lock (CacheGate) Cache.Remove(hwnd);
    }


    /// <summary>
    /// DWM 的可见区域（去掉 Win10 起的不可见调整边框与投影）在窗口矩形里的位置。
    /// 取不到时整幅窗口矩形就是可见区域。
    /// </summary>
    private static (int X, int Y, int Width, int Height) ReadVisibleArea(
        IntPtr hwnd, Rect bounds, int width, int height)
    {
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out var frame, Marshal.SizeOf<Rect>()) != 0
            || frame.Right <= frame.Left || frame.Bottom <= frame.Top)
            return (0, 0, width, height);
        var x = Math.Clamp(frame.Left - bounds.Left, 0, width - 1);
        var y = Math.Clamp(frame.Top - bounds.Top, 0, height - 1);
        return (x, y,
            Math.Clamp(frame.Right - frame.Left, 8, width - x),
            Math.Clamp(frame.Bottom - frame.Top, 8, height - y));
    }

    /// <summary>目标窗口不处理消息时会立刻失败，避免 PrintWindow 把抓图线程拖死。</summary>
    private static bool IsResponding(IntPtr hwnd) => SendMessageTimeout(hwnd, 0 /* WM_NULL */,
        IntPtr.Zero, IntPtr.Zero, SmtoBlock | SmtoAbortIfHung, 60, out _) != IntPtr.Zero;

    // 预览是定时刷新的：缓冲按尺寸复用，避免每隔一秒就往大对象堆里丢几 MB。
    [ThreadStatic] private static byte[]? _fullBuffer;
    [ThreadStatic] private static byte[]? _previewBuffer;

    private static byte[] RentBuffer(ref byte[]? buffer, int size)
    {
        if (buffer is null || buffer.Length != size) buffer = new byte[size];
        return buffer;
    }

    /// <summary>
    /// 从抓到的整幅窗口里裁出可见区域、缩到预览尺寸，顺便把 alpha 拉满（PrintWindow 不写 alpha），
    /// 返回 false 表示这帧是空白（最小化或独占 GPU 的窗口）。
    /// </summary>
    private static bool Resample(byte[] source, int sourceWidth, int cropX, int cropY,
        int width, int height, byte[] target, int targetWidth, int targetHeight)
    {
        var min = 255;
        var max = 0;
        for (var y = 0; y < targetHeight; y++)
        {
            var rowStart = y * height / targetHeight;
            var rowEnd = Math.Max(rowStart + 1, (y + 1) * height / targetHeight);
            for (var x = 0; x < targetWidth; x++)
            {
                var columnStart = x * width / targetWidth;
                var columnEnd = Math.Max(columnStart + 1, (x + 1) * width / targetWidth);
                int sumB = 0, sumG = 0, sumR = 0, count = 0;
                for (var sy = rowStart; sy < rowEnd; sy++)
                {
                    var sourceRow = ((sy + cropY) * sourceWidth + cropX) * 4;
                    for (var sx = columnStart; sx < columnEnd; sx++)
                    {
                        var i = sourceRow + sx * 4;
                        sumB += source[i];
                        sumG += source[i + 1];
                        sumR += source[i + 2];
                        count++;
                    }
                }
                if (count == 0) return false;
                var o = (y * targetWidth + x) * 4;
                target[o] = (byte)(sumB / count);
                target[o + 1] = (byte)(sumG / count);
                target[o + 2] = (byte)(sumR / count);
                target[o + 3] = 255;
                var luma = (target[o] * 114 + target[o + 1] * 587 + target[o + 2] * 299) / 1000;
                if (luma < min) min = luma;
                if (luma > max) max = luma;
            }
        }
        return max - min >= BlankLumaRange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowDC(IntPtr hwnd);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, int usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint rop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect value, int size);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam,
        IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
