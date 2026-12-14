using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Native;

namespace DesktopOrganizer.Services;

internal readonly record struct RunningWindowId(IntPtr Handle, uint ProcessId);
internal sealed record RunningWindow(RunningWindowId Id, string Title);
internal sealed record RunningDockApp(
    string Key, string Name, ImageSource? Icon, bool IsActive, IReadOnlyList<RunningWindow> Windows)
{
    public string? ExecutablePath { get; init; }

    public string? DisplayName { get; init; }
}

/// <summary>用 Windows 的顶层窗口和应用标识构建 Dock 列表，图标与标识在窗口存活期间复用。</summary>
internal sealed partial class RunningWindowCatalog
{
    private sealed record Candidate(RunningWindow Window, string ClassName);
    private sealed record Identity(string Key, string? AppId, string? Path);
    private sealed record Presentation(string? Name, ImageSource? Icon, long RetryIconAt);

    private readonly Dictionary<RunningWindowId, Identity> _windowIdentities = new();
    private readonly Dictionary<string, Presentation> _presentations = new(StringComparer.OrdinalIgnoreCase);

    // 同一个目录实例只由一个后台刷新调用；从它返回的位图都已冻结。
    internal IReadOnlyList<RunningDockApp> Capture()
    {
        int com = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        try { return CaptureCore(); }
        finally { if (com >= 0) CoUninitialize(); }
    }

    private IReadOnlyList<RunningDockApp> CaptureCore()
    {
        var windows = ReadWindows();
        var active = FindActiveWindow(windows);
        var live = new HashSet<RunningWindowId>();
        var groups = new Dictionary<string, (Identity Identity, List<RunningWindow> Windows)>(StringComparer.OrdinalIgnoreCase);
        var processes = new Dictionary<uint, (string? Path, string? AppId)>();

        foreach (var candidate in windows)
        {
            var window = candidate.Window;
            live.Add(window.Id);
            if (!_windowIdentities.TryGetValue(window.Id, out var identity))
            {
                identity = ReadIdentity(candidate, processes);
                // 商店应用的框架可能先出现，内容窗口稍晚才挂载。
                if (candidate.ClassName != "ApplicationFrameWindow" || identity.AppId is not null || identity.Path is not null)
                    _windowIdentities[window.Id] = identity;
            }
            if (!groups.TryGetValue(identity.Key, out var group))
                groups.Add(identity.Key, group = (identity, new List<RunningWindow>()));
            group.Windows.Add(window);
        }

        foreach (var id in _windowIdentities.Keys.Where(id => !live.Contains(id)).ToArray())
            _windowIdentities.Remove(id);
        foreach (var key in _presentations.Keys.Where(key => !groups.ContainsKey(key)).ToArray())
            _presentations.Remove(key);

        var apps = new List<RunningDockApp>(groups.Count);
        var now = Environment.TickCount64;
        foreach (var (key, group) in groups)
        {
            var ordered = group.Windows;
            int activeIndex = ordered.FindIndex(w => w.Id.Handle == active);
            if (activeIndex > 0)
            {
                var selected = ordered[activeIndex];
                ordered.RemoveAt(activeIndex);
                ordered.Insert(0, selected);
            }
            if (!_presentations.TryGetValue(key, out var view))
                view = new Presentation(ReadDisplayName(group.Identity), null, 0);
            if (view.Icon is null && now >= view.RetryIconAt)
            {
                view = view with { Icon = ReadIcon(group.Identity, ordered[0]), RetryIconAt = now + 5000 };
                _presentations[key] = view;
            }
            string name = string.IsNullOrWhiteSpace(view.Name) ? ordered[0].Title : view.Name;
            apps.Add(new RunningDockApp(key, name, view.Icon, activeIndex >= 0, ordered)
            {
                ExecutablePath = group.Identity.Path,
                DisplayName = view.Name,
            });
        }
        return apps;
    }

    private static List<Candidate> ReadWindows()
    {
        var windows = new List<Candidate>();
        var title = new StringBuilder(1024);
        var className = new StringBuilder(128);
        var shell = GetShellWindow();
        var ownProcess = (uint)Environment.ProcessId;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == shell || !NativeMethods.IsWindowVisible(hwnd)) return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == ownProcess) return true;

            int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            bool appWindow = (style & NativeMethods.WS_EX_APPWINDOW) != 0;
            if ((style & NativeMethods.WS_EX_TOOLWINDOW) != 0 ||
                (!appWindow && ((style & NativeMethods.WS_EX_NOACTIVATE) != 0 || GetWindow(hwnd, GwOwner) != IntPtr.Zero)))
                return true;
            if ((NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & NativeMethods.WS_CHILD) != 0) return true;
            if (IsCloaked(hwnd)) return true;

            title.Clear();
            GetWindowText(hwnd, title, title.Capacity);
            var caption = title.ToString().Trim();
            if (caption.Length == 0 && !appWindow) return true;
            className.Clear();
            NativeMethods.GetClassName(hwnd, className, className.Capacity);
            var kind = className.ToString();
            if (kind is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "MultitaskingViewFrame" or "TaskListThumbnailWnd") return true;
            windows.Add(new Candidate(new RunningWindow(new RunningWindowId(hwnd, pid),
                caption.Length == 0 ? "应用窗口" : caption), kind));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static bool IsCloaked(IntPtr hwnd) =>
        NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
        && cloaked != 0;

    private static IntPtr FindActiveWindow(List<Candidate> windows)
    {
        // 有模式对话框时前台 HWND 可能不在任务栏，沿所属窗口找到对应图标。
        var current = NativeMethods.GetForegroundWindow();
        for (int depth = 0; current != IntPtr.Zero && depth < 16; depth++)
        {
            if (windows.Exists(candidate => candidate.Window.Id.Handle == current)) return current;
            current = GetWindow(current, GwOwner);
        }
        return IntPtr.Zero;
    }

    private static Identity ReadIdentity(Candidate candidate, Dictionary<uint, (string? Path, string? AppId)> processes)
    {
        var (hwnd, pid) = candidate.Window.Id;
        var appId = ReadWindowAppId(hwnd);
        bool isFrame = candidate.ClassName == "ApplicationFrameWindow";
        uint appProcess = isFrame ? FindHostedProcess(hwnd, pid) : pid;
        if (appProcess == 0) appProcess = pid;
        if (!processes.TryGetValue(appProcess, out var process))
            processes[appProcess] = process = ReadProcessIdentity(appProcess);
        appId ??= process.AppId;
        // 某些商店应用的内容尚未挂到应用框架上，避免把所有框架混成一个应用。
        if (isFrame && appProcess == pid)
            return new Identity(appId is null ? $"window:{hwnd}" : "app:" + appId, appId, null);
        string key = appId is not null ? "app:" + appId
            : process.Path is not null ? "exe:" + process.Path : $"process:{appProcess}";
        return new Identity(key, appId, process.Path);
    }

    private static uint FindHostedProcess(IntPtr hwnd, uint owner)
    {
        uint hosted = 0;
        var kind = new StringBuilder(128);
        NativeMethods.EnumChildWindows(hwnd, (child, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(child, out var pid);
            if (pid == 0 || pid == owner) return true;
            kind.Clear();
            NativeMethods.GetClassName(child, kind, kind.Capacity);
            if (!kind.ToString().Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal)) return true;
            hosted = pid;
            return false;
        }, IntPtr.Zero);
        return hosted;
    }

    private static (string? Path, string? AppId) ReadProcessIdentity(uint pid)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid) return (null, null);
        var path = new StringBuilder(4096);
        uint length = (uint)path.Capacity;
        string? exe = QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString() : null;
        var id = new StringBuilder(261);
        length = (uint)id.Capacity;
        string? appId = GetApplicationUserModelId(process, ref length, id) == 0 ? id.ToString() : null;
        return (exe, string.IsNullOrWhiteSpace(appId) ? null : appId);
    }

    private static string? ReadDisplayName(Identity identity)
    {
        if (identity.Path is not { } path || path.StartsWith(@"\\", StringComparison.Ordinal)
            || identity.AppId?.Contains('!') == true) return null;
        try
        {
            var displayName = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(displayName)) return displayName.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or ExternalException or Win32Exception or SecurityException) { }
        return Path.GetFileNameWithoutExtension(path);
    }

    private static ImageSource? ReadIcon(Identity identity, RunningWindow window)
    {
        if (identity.AppId is { } id && id.Contains('!')
            && SystemStartAppCatalog.GetIcon(SystemStartAppCatalog.ShellPrefix + id) is { } packaged)
            return AppIconFrames.Normalize(packaged);

        // 普通桌面程序优先从 Shell 读取高分辨率图标。窗口 WM_GETICON
        // 经常只返回 16/32 像素版本，直接放大到 Dock 尺寸会出现发糊。
        if (identity.Path is { } exePath && !exePath.StartsWith(@"\\", StringComparison.Ordinal)
            && SystemStartAppCatalog.GetIcon(exePath) is { } shellIcon)
            return AppIconFrames.Normalize(shellIcon);

        if (Matches(window))
        {
            var hwnd = window.Id.Handle;
            var icon = ReadWindowIcon(hwnd, NativeMethods.ICON_BIG);
            if (icon == IntPtr.Zero) icon = ReadWindowIcon(hwnd, NativeMethods.ICON_SMALL2);
            if (icon == IntPtr.Zero) icon = ReadClassIcon(hwnd, NativeMethods.GCLP_HICON);
            if (icon == IntPtr.Zero) icon = ReadClassIcon(hwnd, NativeMethods.GCLP_HICONSM);
            // 窗口和窗口类仍拥有 HICON，由 WPF 复制位图即可。
            if (AsBitmap(icon) is { } bitmap) return bitmap;
        }

        if (identity.Path is not { } path || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            return icon is null ? null : AsBitmap(icon.Handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or ExternalException or Win32Exception or SecurityException) { return null; }
    }

    private static BitmapSource? AsBitmap(IntPtr icon)
    {
        if (icon == IntPtr.Zero) return null;
        try
        {
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return AppIconPixels.Inspect(bitmap).Visible ? (BitmapSource?)AppIconFrames.Normalize(bitmap) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or ExternalException) { return null; }
    }

    private static bool Matches(RunningWindow window)
    {
        NativeMethods.GetWindowThreadProcessId(window.Id.Handle, out var pid);
        return pid != 0 && pid == window.Id.ProcessId;
    }

    internal static void Activate(RunningWindow window)
    {
        var hwnd = window.Id.Handle;
        if (!Matches(window) || !NativeMethods.IsWindowVisible(hwnd) || IsCloaked(hwnd)) return;
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SwRestore);
        else
        {
            var popup = GetLastActivePopup(hwnd);
            if (popup != IntPtr.Zero && popup != hwnd && NativeMethods.IsWindowVisible(popup)
                && !IsWindowEnabled(hwnd) && !IsCloaked(popup)) hwnd = popup;
        }
        if (NativeMethods.GetForegroundWindow() != hwnd && !SetForegroundWindow(hwnd))
            NotifyOnTaskbar(window.Id.Handle);
    }

    /// <summary>
    /// 请目标窗口按自己的方式退出（WM_SYSCOMMAND / SC_CLOSE），
    /// 和点任务栏预览缩略图右上角的 × 一样，不跨进程强杀。
    /// </summary>
    internal static void Close(RunningWindow window)
    {
        var hwnd = window.Id.Handle;
        if (!Matches(window) || !NativeMethods.IsWindowVisible(hwnd)) return;
        PostMessage(hwnd, WmSysCommand, new IntPtr(ScClose), IntPtr.Zero);
    }
}
