using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageSource = System.Windows.Media.ImageSource;

namespace DesktopOrganizer.Services;

/// <summary>
/// 取文件夹的真实资源管理器图标：优先 256px（jumbo）系统图标列表再缩放，
/// 这样自定义图标（desktop.ini 的 IconResource）和系统文件夹图标都能原样显示。
/// </summary>
internal static class ShellFolderIcons
{
    private const int ShgfiSysIconIndex = 0x000004000;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const int ShilJumbo = 0x4;
    private const uint IldTransparent = 0x00000001;
    private const int IconCacheLifetimeMs = 300_000;
    private const int MaxCachedIcons = 256;
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, (ImageSource Icon, long CachedAt)> Cache = new(StringComparer.OrdinalIgnoreCase);
    // 绝大多数普通文件夹共享同一个系统图标索引（info.iIcon）；按索引复用可省去 99% 的 GDI 提取与像素归一化。
    private static readonly Dictionary<(int Size, int SysIndex), ImageSource> SysIndexCache = new();

    private static readonly Guid IidImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    // SHGetImageList 需要 ref Guid，只读字段不能按 ref 传，这里用可变副本。
    private static Guid ImageListIid = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShFileInfo info,
        uint size, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int imageList, ref Guid riid, out IntPtr list);

    [DllImport("comctl32.dll")]
    private static extern IntPtr ImageList_GetIcon(IntPtr list, int index, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    /// <summary>取系统默认 Windows 文件夹图标（无需真实磁盘路径）。</summary>
    public static ImageSource? ForDefaultFolder(int targetSize = 64)
    {
        try
        {
            var info = new ShFileInfo();
            if (SHGetFileInfo("folder", 0x10u, ref info,
                    (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiSysIconIndex | ShgfiUseFileAttributes) == IntPtr.Zero
                || info.iIcon < 0)
                return null;

            lock (CacheGate)
            {
                if (SysIndexCache.TryGetValue((targetSize, info.iIcon), out var indexed))
                    return indexed;
            }

            if (SHGetImageList(ShilJumbo, ref ImageListIid, out var list) == 0 && list != IntPtr.Zero)
            {
                try
                {
                    var handle = ImageList_GetIcon(list, info.iIcon, IldTransparent);
                    if (handle != IntPtr.Zero)
                    {
                        try
                        {
                            var normalized = NormalizeIcon(FromIconHandle(handle, targetSize));
                            if (normalized is not null)
                            {
                                lock (CacheGate) { SysIndexCache[(targetSize, info.iIcon)] = normalized; }
                            }
                            return normalized;
                        }
                        finally { DestroyIcon(handle); }
                    }
                }
                finally { Marshal.Release(list); }
            }
        }
        catch { }
        return null;
    }

    /// <summary>取某路径的 shell 图标；失败时返回 null，由界面回落到线条图标。</summary>
    public static ImageSource? ForPath(string path, int targetSize = 64)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (TryGetCached(path, out var cached, targetSize)) return cached;
        var icon = ReadIcon(path, targetSize);
        if (icon is null) return null;
        lock (CacheGate)
        {
            Cache[CacheKey(path, targetSize)] = (icon, Environment.TickCount64);
            if (Cache.Count > MaxCachedIcons)
            {
                var oldest = Cache.OrderBy(item => item.Value.CachedAt).First().Key;
                Cache.Remove(oldest);
            }
        }
        return icon;
    }

    /// <summary>仅访问内存缓存，供 UI 线程直接复用已冻结的图标。</summary>
    public static bool TryGetCached(string path, out ImageSource? icon, int targetSize = 64)
    {
        icon = null;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var key = CacheKey(path, targetSize);
        lock (CacheGate)
        {
            if (!Cache.TryGetValue(key, out var cached)) return false;
            if (Environment.TickCount64 - cached.CachedAt >= IconCacheLifetimeMs)
            {
                Cache.Remove(key);
                return false;
            }
            icon = cached.Icon;
            return true;
        }
    }

    private static string CacheKey(string path, int targetSize) =>
        $"{targetSize}:{Path.TrimEndingDirectorySeparator(path)}";

    private static ImageSource? ReadIcon(string path, int targetSize)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path)) return null;

            var info = new ShFileInfo();
            if (SHGetFileInfo(path, isDirectory ? 0x10u : 0u, ref info,
                    (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiSysIconIndex) == IntPtr.Zero || info.iIcon < 0)
                return NormalizeIcon(PanelDataService.GetIcon(path));

            lock (CacheGate)
            {
                if (SysIndexCache.TryGetValue((targetSize, info.iIcon), out var indexed))
                    return indexed;
            }

            // jumbo 图标列表是 256px 的，缩到目标尺寸最清晰；
            // 注意系统图像列表的 IImageList 指针可直接当 HIMAGELIST 用。
            if (SHGetImageList(ShilJumbo, ref ImageListIid, out var list) == 0 && list != IntPtr.Zero)
            {
                try
                {
                    var handle = ImageList_GetIcon(list, info.iIcon, IldTransparent);
                    if (handle != IntPtr.Zero)
                    {
                        try
                        {
                            var normalized = NormalizeIcon(FromIconHandle(handle, targetSize));
                            if (normalized is not null)
                            {
                                lock (CacheGate) { SysIndexCache[(targetSize, info.iIcon)] = normalized; }
                            }
                            return normalized;
                        }
                        finally
                        {
                            DestroyIcon(handle);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(list);
                }
            }
            return NormalizeIcon(PanelDataService.GetIcon(path));
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource FromIconHandle(IntPtr handle, int targetSize)
    {
        var source = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty,
            BitmapSizeOptions.FromWidthAndHeight(targetSize, targetSize));
        source.Freeze();
        return source;
    }

    private static ImageSource? NormalizeIcon(ImageSource? icon) => AppIconFrames.Normalize(icon);
}
