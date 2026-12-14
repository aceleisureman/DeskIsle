using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Native;
using WpfClipboard = System.Windows.Clipboard;
using WpfDataObject = System.Windows.DataObject;
using FormsClipboard = System.Windows.Forms.Clipboard;

namespace DesktopOrganizer.Services;

/// <summary>
/// 剪贴板历史监听、去重、持久化与写回服务。
/// 挂载到常驻窗口的 HwndSource 监听 WM_CLIPBOARDUPDATE，零轮询开销。
/// </summary>
internal sealed class ClipboardHistoryService : IDisposable
{
    private const int MaxUnpinnedEntries = 100;
    private const int MaxImageFileBytes = 25 * 1024 * 1024; // 25 MB 单图保护
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Dispatcher _dispatcher;
    private readonly string _rootDir;
    private readonly string _imagesDir;
    private readonly string _historyPath;
    private readonly DispatcherTimer _retryTimer;
    private readonly object _saveLock = new();
    private HwndSource? _source;
    private bool _listenerAttached;
    private bool _disposed;
    private bool _paused;
    private int _retryCount;
    private uint _lastSequence;
    private string? _suppressHash;
    private long _suppressUntilTick;
    private bool _saveQueued;

    public ObservableCollection<ClipboardEntry> Entries { get; } = new();

    public bool IsPaused
    {
        get => _paused;
        set
        {
            if (_paused == value) return;
            _paused = value;
            PausedChanged?.Invoke(value);
        }
    }

    public event Action<bool>? PausedChanged;
    public event Action? HistoryChanged;

    public ClipboardHistoryService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _rootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopOrganizer", "clipboard");
        _imagesDir = Path.Combine(_rootDir, "images");
        _historyPath = Path.Combine(_rootDir, "history.json");

        _retryTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        _retryTimer.Tick += (_, _) =>
        {
            _retryTimer.Stop();
            CaptureCurrentClipboard();
        };

        LoadFromDisk();
    }

    /// <summary>把剪贴板监听挂到常驻窗口句柄，立即生效。</summary>
    public void Attach(HwndSource source)
    {
        if (_disposed || ReferenceEquals(_source, source)) return;
        Detach();
        _source = source;
        _source.AddHook(HandleWindowMessage);
        _listenerAttached = NativeMethods.AddClipboardFormatListener(source.Handle);
        _lastSequence = NativeMethods.GetClipboardSequenceNumber();
    }

    public void Detach()
    {
        if (_source is null) return;
        try
        {
            if (_listenerAttached)
                NativeMethods.RemoveClipboardFormatListener(_source.Handle);
            _source.RemoveHook(HandleWindowMessage);
        }
        catch { }
        _listenerAttached = false;
        _source = null;
    }

    private IntPtr HandleWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE && !_disposed && !_paused)
        {
            var seq = NativeMethods.GetClipboardSequenceNumber();
            if (seq != 0 && seq == _lastSequence) return IntPtr.Zero;
            _lastSequence = seq;
            _retryCount = 0;
            // 给源应用 35ms 完成延迟渲染（Delayed Rendering），减少 CLIPBRD_E_CANT_OPEN。
            _retryTimer.Stop();
            _retryTimer.Interval = TimeSpan.FromMilliseconds(35);
            _retryTimer.Start();
        }
        return IntPtr.Zero;
    }

    private void CaptureCurrentClipboard()
    {
        if (_disposed || _paused) return;
        try
        {
            var entry = TryReadClipboardEntry();
            if (entry is null) return;

            if (_suppressHash is not null
                && Environment.TickCount64 <= _suppressUntilTick
                && string.Equals(entry.ContentHash, _suppressHash, StringComparison.Ordinal))
            {
                _suppressHash = null;
                return;
            }

            InsertOrPromote(entry);
        }
        catch (COMException)
        {
            ScheduleRetry();
        }
        catch (ExternalException)
        {
            ScheduleRetry();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"读取剪贴板失败：{ex.Message}");
        }
    }

    private void ScheduleRetry()
    {
        if (_disposed || _retryCount >= 3) return;
        _retryCount++;
        _retryTimer.Stop();
        _retryTimer.Interval = TimeSpan.FromMilliseconds(_retryCount switch { 1 => 60, 2 => 140, _ => 280 });
        _retryTimer.Start();
    }

    private ClipboardEntry? TryReadClipboardEntry()
    {
        var sourceApp = TryGetForegroundProcessName();

        // 1. 优先读取无损 PNG 流（保留微信/QQ/设计软件表情包与贴图的透明通道）
        if (WpfClipboard.ContainsData("PNG"))
        {
            if (WpfClipboard.GetData("PNG") is MemoryStream pngStream && pngStream.Length > 0 && pngStream.Length <= MaxImageFileBytes)
            {
                var bytes = pngStream.ToArray();
                return BuildImageEntry(bytes, ".png", sourceApp, filePaths: null);
            }
        }

        // 2. 文件列表：单张图片/GIF 表情包直接按图片展示，多文件/非图片按文件条目展示
        if (WpfClipboard.ContainsFileDropList())
        {
            var files = WpfClipboard.GetFileDropList();
            if (files is { Count: > 0 })
            {
                var paths = new List<string>(files.Count);
                foreach (var f in files)
                {
                    if (!string.IsNullOrWhiteSpace(f)) paths.Add(f);
                }
                if (paths.Count == 1 && IsReadableImageFile(paths[0], out var ext))
                {
                    try
                    {
                        var info = new FileInfo(paths[0]);
                        if (info.Length > 0 && info.Length <= MaxImageFileBytes)
                        {
                            var bytes = File.ReadAllBytes(paths[0]);
                            return BuildImageEntry(bytes, ext, sourceApp, paths);
                        }
                    }
                    catch { }
                }
                if (paths.Count > 0)
                {
                    var key = string.Join("\n", paths);
                    return new ClipboardEntry
                    {
                        Kind = ClipboardEntryKind.Files,
                        FilePaths = paths,
                        Text = key,
                        ContentHash = HashString("FILES:" + key),
                        SourceApp = sourceApp,
                        CreatedAt = DateTimeOffset.Now,
                    };
                }
            }
        }

        // 3. 标准剪贴板位图（截图、网页复制图片、表情包等）
        if (WpfClipboard.ContainsImage())
        {
            var pngBytes = CaptureBitmapAsPngBytes();
            if (pngBytes is { Length: > 0 } && pngBytes.Length <= MaxImageFileBytes)
                return BuildImageEntry(pngBytes, ".png", sourceApp, filePaths: null);
        }

        // 4. 文本与纯 Emoji 表情
        if (WpfClipboard.ContainsText())
        {
            var text = WpfClipboard.GetText(System.Windows.TextDataFormat.UnicodeText);
            if (string.IsNullOrWhiteSpace(text)) return null;
            var isEmoji = ClipboardEntry.IsPureEmojiText(text);
            return new ClipboardEntry
            {
                Kind = isEmoji ? ClipboardEntryKind.Emoji : ClipboardEntryKind.Text,
                Text = text,
                ContentHash = HashString((isEmoji ? "EMOJI:" : "TEXT:") + text),
                SourceApp = sourceApp,
                CreatedAt = DateTimeOffset.Now,
            };
        }

        return null;
    }

    private ClipboardEntry? BuildImageEntry(byte[] bytes, string extension, string sourceApp, List<string>? filePaths)
    {
        var hash = HashBytes(bytes);
        var (width, height) = ReadImageDimensions(bytes);
        if (width <= 0 || height <= 0) return null;

        Directory.CreateDirectory(_imagesDir);
        var fileName = $"{hash[..16]}{extension.ToLowerInvariant()}";
        var fullPath = Path.Combine(_imagesDir, fileName);
        if (!File.Exists(fullPath))
        {
            try { File.WriteAllBytes(fullPath, bytes); }
            catch { return null; }
        }

        var entry = new ClipboardEntry
        {
            Kind = ClipboardEntryKind.Image,
            ImageFileName = fileName,
            ImageFullPath = fullPath,
            ImageWidth = width,
            ImageHeight = height,
            FilePaths = filePaths ?? new List<string>(),
            ContentHash = "IMG:" + hash,
            SourceApp = sourceApp,
            CreatedAt = DateTimeOffset.Now,
        };
        entry.Thumbnail = ClipboardEntry.LoadThumbnail(fullPath);
        return entry;
    }

    private static byte[]? CaptureBitmapAsPngBytes()
    {
        // WinForms Clipboard.GetImage 在部分透明 PNG / 32bpp DIB 上比 WPF 更稳，先尝试 WinForms，失败再退回 WPF。
        try
        {
            using var img = FormsClipboard.GetImage();
            if (img is not null)
            {
                using var ms = new MemoryStream();
                img.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
        catch { }

        try
        {
            var src = WpfClipboard.GetImage();
            if (src is not null)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(src));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }
        }
        catch { }

        return null;
    }

    private static (int Width, int Height) ReadImageDimensions(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                return (frame.PixelWidth, frame.PixelHeight);
            }
        }
        catch { }
        return (0, 0);
    }

    private static bool IsReadableImageFile(string path, out string ext)
    {
        ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ImageExtensions.Contains(ext) && File.Exists(path);
    }

    private void InsertOrPromote(ClipboardEntry incoming)
    {
        var existing = Entries.FirstOrDefault(e => string.Equals(e.ContentHash, incoming.ContentHash, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.CreatedAt = DateTimeOffset.Now;
            if (!string.IsNullOrWhiteSpace(incoming.SourceApp))
                existing.SourceApp = incoming.SourceApp;
            MoveEntryToProperSlot(existing);
        }
        else
        {
            var insertIndex = incoming.Pinned ? 0 : Entries.Count(e => e.Pinned);
            Entries.Insert(insertIndex, incoming);
            TrimExcess();
        }

        HistoryChanged?.Invoke();
        QueueSave();
    }

    private void MoveEntryToProperSlot(ClipboardEntry entry)
    {
        var currentIndex = Entries.IndexOf(entry);
        if (currentIndex < 0) return;
        var targetIndex = entry.Pinned ? 0 : Entries.Count(e => e.Pinned);
        if (currentIndex == targetIndex) return;
        if (currentIndex < targetIndex) targetIndex--;
        Entries.Move(currentIndex, Math.Clamp(targetIndex, 0, Entries.Count - 1));
    }

    private void TrimExcess()
    {
        var unpinnedCount = Entries.Count(e => !e.Pinned);
        while (unpinnedCount > MaxUnpinnedEntries)
        {
            var victim = Entries.LastOrDefault(e => !e.Pinned);
            if (victim is null) break;
            Entries.Remove(victim);
            unpinnedCount--;
        }
    }

    /// <summary>将历史记录写回系统剪贴板。返回 true 表示写入成功。</summary>
    public bool CopyToClipboard(ClipboardEntry entry)
    {
        _suppressHash = entry.ContentHash;
        _suppressUntilTick = Environment.TickCount64 + 1500;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                switch (entry.Kind)
                {
                    case ClipboardEntryKind.Text:
                    case ClipboardEntryKind.Emoji:
                        WpfClipboard.SetText(entry.Text, System.Windows.TextDataFormat.UnicodeText);
                        break;

                    case ClipboardEntryKind.Image:
                        if (!CopyImageToClipboard(entry)) return false;
                        break;

                    case ClipboardEntryKind.Files:
                        var col = new StringCollection();
                        foreach (var p in entry.FilePaths) col.Add(p);
                        if (col.Count == 0) return false;
                        WpfClipboard.SetFileDropList(col);
                        break;
                }

                _lastSequence = NativeMethods.GetClipboardSequenceNumber();
                return true;
            }
            catch (COMException)
            {
                Thread.Sleep(30);
            }
            catch (ExternalException)
            {
                Thread.Sleep(30);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"写入剪贴板失败：{ex.Message}");
                return false;
            }
        }
        return false;
    }

    private static bool CopyImageToClipboard(ClipboardEntry entry)
    {
        var path = entry.ImageFullPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

        var data = new WpfDataObject();
        var bytes = File.ReadAllBytes(path);

        // 若是 GIF 表情包且本地文件存在，优先同时写入文件拖放列表，微信/QQ 粘贴可直接发动态表情！
        if (entry.IsAnimatedFormat)
        {
            var files = new StringCollection { path };
            data.SetFileDropList(files);
        }
        else if (entry.FilePaths.Count == 1 && File.Exists(entry.FilePaths[0]))
        {
            var files = new StringCollection { entry.FilePaths[0] };
            data.SetFileDropList(files);
        }

        // 写入原始 PNG 流（保留透明通道）+ 标准 BitmapSource（兼容所有应用）
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            data.SetData("PNG", new MemoryStream(bytes, writable: false));
        }

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(bytes, writable: false);
        bmp.EndInit();
        bmp.Freeze();
        data.SetImage(bmp);

        WpfClipboard.SetDataObject(data, true);
        return true;
    }

    public void TogglePin(ClipboardEntry entry)
    {
        if (!Entries.Contains(entry)) return;
        entry.Pinned = !entry.Pinned;
        MoveEntryToProperSlot(entry);
        HistoryChanged?.Invoke();
        QueueSave();
    }

    public void Remove(ClipboardEntry entry)
    {
        if (!Entries.Remove(entry)) return;
        HistoryChanged?.Invoke();
        QueueSave();
    }

    public void ClearUnpinned()
    {
        var removed = false;
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (Entries[i].Pinned) continue;
            Entries.RemoveAt(i);
            removed = true;
        }
        if (!removed) return;
        HistoryChanged?.Invoke();
        QueueSave();
    }

    public void RefreshRelativeTimes()
    {
        foreach (var entry in Entries) entry.RefreshRelativeTime();
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_historyPath)) return;
            var json = File.ReadAllText(_historyPath);
            var list = JsonSerializer.Deserialize<List<ClipboardEntry>>(json);
            if (list is null) return;

            var ordered = list
                .Where(e => e is not null)
                .OrderByDescending(e => e.Pinned)
                .ThenByDescending(e => e.CreatedAt);

            foreach (var entry in ordered)
            {
                if (entry.Kind == ClipboardEntryKind.Image)
                {
                    if (string.IsNullOrEmpty(entry.ImageFileName)) continue;
                    var fullPath = Path.Combine(_imagesDir, entry.ImageFileName);
                    if (!File.Exists(fullPath)) continue;
                    entry.ImageFullPath = fullPath;
                }
                Entries.Add(entry);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"加载剪贴板历史失败：{ex.Message}");
        }
    }

    private void QueueSave()
    {
        if (_saveQueued || _disposed) return;
        _saveQueued = true;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _saveQueued = false;
            var snapshot = Entries.Select(e => new ClipboardEntry
            {
                Id = e.Id,
                Kind = e.Kind,
                Text = e.Text,
                ImageFileName = e.ImageFileName,
                ImageWidth = e.ImageWidth,
                ImageHeight = e.ImageHeight,
                FilePaths = e.FilePaths.ToList(),
                ContentHash = e.ContentHash,
                SourceApp = e.SourceApp,
                CreatedAt = e.CreatedAt,
                Pinned = e.Pinned,
            }).ToList();

            var keepImages = snapshot
                .Where(e => !string.IsNullOrEmpty(e.ImageFileName))
                .Select(e => e.ImageFileName!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            _ = Task.Run(() => PersistSnapshot(snapshot, keepImages));
        }));
    }

    private void PersistSnapshot(List<ClipboardEntry> snapshot, HashSet<string> keepImages)
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(_rootDir);
                var tmp = _historyPath + ".tmp";
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions));
                if (File.Exists(_historyPath)) File.Replace(tmp, _historyPath, null);
                else File.Move(tmp, _historyPath);

                if (Directory.Exists(_imagesDir))
                {
                    foreach (var file in Directory.EnumerateFiles(_imagesDir))
                    {
                        var name = Path.GetFileName(file);
                        if (!keepImages.Contains(name))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"保存剪贴板历史失败：{ex.Message}");
            }
        }
    }

    private static string TryGetForegroundProcessName()
    {
        try
        {
            var hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return string.Empty;
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == Environment.ProcessId) return string.Empty;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string HashString(string text) => HashBytes(Encoding.UTF8.GetBytes(text));

    private static string HashBytes(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retryTimer.Stop();
        Detach();
    }
}
