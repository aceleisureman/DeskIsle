using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Services;

/// <summary>快捷窗口的图标和名称展示，不改变真实启动路径或系统使用记录。</summary>
internal sealed class LauncherPresentationResolver : IDisposable
{
    internal sealed record Presentation(string Name, ImageSource? Icon, string Detail, bool IsFallback);
    private sealed record Cached(Presentation Value, string OriginalName, ImageSource? OriginalIcon, long Time, long LastUsed);
    private readonly Dictionary<string, Cached> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<byte[]?> DefaultPixels = new(ReadDefaultPixels);
    private sealed record Waiter(CancellationToken Token, TaskCompletionSource<Presentation> Completion);
    private sealed record Request(string Name, string Path, ImageSource? Icon, List<Waiter> Waiters);
    private readonly object _requestLock = new();
    private readonly LinkedList<Request> _requests = new();
    private Request? _activeRequest;
    private readonly Thread _worker;
    private bool _disposed;

    public LauncherPresentationResolver()
    {
        // Shell 和 WPF 图标处理使用专用 STA 线程，绝不占用键盘输入所在的 Dispatcher。
        _worker = new Thread(ReadRequests) { IsBackground = true, Name = "Launcher icons" };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
    }

    internal Task<Presentation> ResolveAsync(string name, string path, ImageSource? current, CancellationToken token)
    {
        var completion = new TaskCompletionSource<Presentation>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_requestLock)
        {
            if (_disposed || token.IsCancellationRequested)
            {
                completion.TrySetCanceled();
                return completion.Task;
            }
            // 取消的搜索不占队列位置；重复路径与展示源共享一次 Shell 图标读取。
            PruneCancelledRequests();
            Request? shared = Matches(_activeRequest, name, path, current) ? _activeRequest : null;
            if (shared is null)
            {
                for (var node = _requests.First; node is not null; node = node.Next)
                {
                    if (!Matches(node.Value, name, path, current)) continue;
                    shared = node.Value;
                    _requests.Remove(node);
                    _requests.AddFirst(node);
                    break;
                }
            }
            if (shared is not null) shared.Waiters.Add(new Waiter(token, completion));
            else
            {
                if (_requests.Count >= 128)
                {
                    CancelRequest(_requests.Last!.Value);
                    _requests.RemoveLast();
                }
                // 新进入视口的行优先，缓慢的 Shell 处理不能形成无界积压。
                _requests.AddFirst(new Request(name, path, current, new List<Waiter> { new(token, completion) }));
                Monitor.Pulse(_requestLock);
            }
        }
        return completion.Task.WaitAsync(token);
    }

    private static bool Matches(Request? request, string name, string path, ImageSource? icon) => request is not null
        && request.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && request.Name == name
        && ReferenceEquals(request.Icon, icon);

    private static void PruneWaiters(Request request)
    {
        for (var index = request.Waiters.Count - 1; index >= 0; index--)
        {
            var waiter = request.Waiters[index];
            if (!waiter.Token.IsCancellationRequested) continue;
            waiter.Completion.TrySetCanceled();
            request.Waiters.RemoveAt(index);
        }
    }

    private void PruneCancelledRequests()
    {
        if (_activeRequest is not null) PruneWaiters(_activeRequest);
        for (var node = _requests.First; node is not null;)
        {
            var next = node.Next;
            PruneWaiters(node.Value);
            if (node.Value.Waiters.Count == 0) _requests.Remove(node);
            node = next;
        }
    }

    private static void CancelRequest(Request request)
    {
        foreach (var waiter in request.Waiters) waiter.Completion.TrySetCanceled();
    }

    private void ReadRequests()
    {
        while (true)
        {
            Request request;
            lock (_requestLock)
            {
                while (!_disposed && _requests.Count == 0) Monitor.Wait(_requestLock);
                if (_disposed) return;
                request = _requests.First!.Value;
                _requests.RemoveFirst();
                PruneWaiters(request);
                if (request.Waiters.Count == 0) continue;
                _activeRequest = request;
            }
            Presentation value;
            try { value = Resolve(request.Name, request.Path, request.Icon); }
            catch (Exception)
            {
                // 单个图标失败不影响搜索和其余队列。
                value = new Presentation(request.Name, request.Icon, "应用程序", request.Icon is null);
            }
            lock (_requestLock)
            {
                _activeRequest = null;
                foreach (var waiter in request.Waiters)
                {
                    if (_disposed || waiter.Token.IsCancellationRequested) waiter.Completion.TrySetCanceled();
                    else waiter.Completion.TrySetResult(value);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_requestLock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var request in _requests) CancelRequest(request);
            _requests.Clear();
            if (_activeRequest is not null) CancelRequest(_activeRequest);
            Monitor.PulseAll(_requestLock);
        }
    }

    private Presentation Resolve(string name, string path, ImageSource? current)
    {
        if (_cache.TryGetValue(path, out var cached) && name == cached.OriginalName && ReferenceEquals(current, cached.OriginalIcon)
            && Environment.TickCount64 - cached.Time < 120000)
        {
            _cache[path] = cached with { LastUsed = Environment.TickCount64 };
            return cached.Value;
        }

        var displayName = name;
        var detail = "应用程序";
        ImageSource? icon = null;
        // 优先复用目录缓存；小尺寸缓存图标在快捷搜索中会被放大，改向 Shell 请求更大的位图。
        if (Usable(current))
        {
            icon = current;
            if (current is BitmapSource currentBitmap
                && Math.Min(currentBitmap.PixelWidth, currentBitmap.PixelHeight) < 96)
            {
                var shell = SystemStartAppCatalog.GetIcon(path);
                if (Usable(shell) && shell is BitmapSource shellBitmap
                    && Math.Min(shellBitmap.PixelWidth, shellBitmap.PixelHeight)
                        > Math.Min(currentBitmap.PixelWidth, currentBitmap.PixelHeight))
                    icon = shell;
            }
        }
        else
        {
            var shell = SystemStartAppCatalog.GetIcon(path);
            if (Usable(shell)) icon = shell;
            else
            {
                var associated = PanelDataService.GetIcon(path);
                if (Usable(associated)) icon = associated;
            }
        }

        if (Path.GetFileName(path).Equals("timwp.exe", StringComparison.OrdinalIgnoreCase))
        {
            var metadata = ReadMetadata(path);
            // 仅在程序自身及父目录主程序的产品、厂商均匹配时借用 QQ 的图标。
            if (metadata is { ProductName: "QQ", CompanyName: "Tencent" })
            {
                if (name.Equals("timwp", StringComparison.OrdinalIgnoreCase)) displayName = "QQ 辅助程序";
                detail = "QQ 辅助程序 · timwp";
                if (icon is null)
                {
                    var parent = GetParent(path);
                    for (var depth = 0; parent is not null && depth < 5; depth++, parent = parent.Parent)
                    {
                        var candidate = Path.Combine(parent.FullName, "QQ.exe");
                        var owner = ReadMetadata(candidate);
                        if (owner is not { ProductName: "QQ", CompanyName: "Tencent" }) continue;
                        var ownerIcon = SystemStartAppCatalog.GetIcon(candidate);
                        if (!Usable(ownerIcon)) ownerIcon = PanelDataService.GetIcon(candidate);
                        if (!Usable(ownerIcon)) continue;
                        icon = ownerIcon;
                        detail += " · 使用所属应用图标";
                        break;
                    }
                }
            }
        }
        else if (IsSystemRundll(path))
        {
            if (name.Equals("rundll32", StringComparison.OrdinalIgnoreCase)) displayName = "Windows 组件";
            detail = "rundll32 · 系统组件";
            // 组件没有独立应用标志，显示明确的系统组件标识。
            if (icon is null) icon = CreateComponentIcon();
        }

        var result = new Presentation(displayName, icon, detail + (icon is null ? " · 暂无独立图标" : ""), icon is null);
        if (_cache.Count >= 512 && !_cache.ContainsKey(path))
            _cache.Remove(_cache.MinBy(item => item.Value.LastUsed).Key);
        var now = Environment.TickCount64;
        _cache[path] = new Cached(result, name, current, now, now);
        return result;
    }

    private static FileVersionInfo? ReadMetadata(string path)
    {
        try { return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static DirectoryInfo? GetParent(string path)
    {
        try { return Directory.GetParent(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool IsSystemRundll(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return path.Equals(Path.Combine(windows, "System32", "rundll32.exe"), StringComparison.OrdinalIgnoreCase)
            || path.Equals(Path.Combine(windows, "SysWOW64", "rundll32.exe"), StringComparison.OrdinalIgnoreCase);
    }

    private static bool Usable(ImageSource? icon)
    {
        if (!AppIconPixels.Inspect(icon).Visible) return false;
        if (DefaultPixels.Value is not { } reference || Pixels(icon!) is not { } pixels) return true;
        long difference = 0;
        for (var i = 0; i < pixels.Length; i++) difference += Math.Abs(pixels[i] - reference[i]);
        // 小幅缩放插值允许少量差异；只排除与系统默认应用图标高度一致的图像。
        return difference / (double)pixels.Length > 5;
    }

    private static byte[]? ReadDefaultPixels()
    {
        try
        {
            using var icon = (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return Pixels(bitmap);
        }
        catch { return null; }
    }

    private static byte[]? Pixels(ImageSource icon)
    {
        try
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var context = visual.RenderOpen()) context.DrawImage(icon, new Rect(0, 0, 32, 32));
            var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[32 * 32 * 4];
            bitmap.CopyPixels(pixels, 32 * 4, 0);
            return pixels;
        }
        catch { return null; }
    }

    private static ImageSource CreateComponentIcon()
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 116, 215));
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            foreach (var rect in new[] { new Rect(2, 2, 9, 9), new Rect(15, 2, 9, 9),
                         new Rect(2, 15, 9, 9), new Rect(15, 15, 9, 9) })
                context.DrawRoundedRectangle(brush, null, rect, 2, 2);
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
}
