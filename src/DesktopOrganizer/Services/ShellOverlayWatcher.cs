using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using DesktopOrganizer.Native;

namespace DesktopOrganizer.Services;

/// <summary>当前遮挡任务栏的 shell 覆盖层类型。</summary>
internal enum ShellOverlayKind
{
    None,
    StartMenu,
    Search,
    Fullscreen,
}

/// <summary>
/// 探测开始菜单 / 搜索面板 / 全屏应用是否正占据屏幕。
/// <para>
/// 仿造入口按钮是常驻 TopMost 的叠层窗口，如果不管，它会一直压在
/// 开始菜单、全屏游戏之上。由 WinEvent Hook 立即触发检查，3s 轮询只负责兜底。
/// </para>
/// </summary>
internal sealed class ShellOverlayWatcher : IDisposable
{
    private static readonly string[] StartMenuProcesses = { "StartMenuExperienceHost", "ShellExperienceHost" };
    private static readonly string[] SearchProcesses = { "SearchHost", "SearchApp", "SearchUI" };

    private readonly DispatcherTimer? _timer;
    private readonly Dictionary<uint, string> _processNames = new();

    public ShellOverlayKind Current { get; private set; }

    public event Action<ShellOverlayKind>? Changed;

    public ShellOverlayWatcher(Dispatcher dispatcher, bool enablePolling = true)
    {
        // App 已由 Shell 事件和恢复计时器调用 Refresh，无需再叠加一轮窗口枚举。
        if (!enablePolling) return;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    public void Refresh()
    {
        var probe = System.Diagnostics.Stopwatch.StartNew();
        var kind = Detect();
        DesktopOrganizer.App.LogPerf("overlay.poll", probe.Elapsed.TotalMilliseconds);

        if (kind == Current)
        {
            return;
        }

        Current = kind;
        Changed?.Invoke(kind);
    }

    private ShellOverlayKind Detect()
    {
        try
        {
            var shell = DetectShellFlyout();
            if (shell != ShellOverlayKind.None)
            {
                return shell;
            }

            return DetectFullscreen();
        }
        catch
        {
            return ShellOverlayKind.None;
        }
    }

    /// <summary>枚举可见的 CoreWindow，按宿主进程名判定开始菜单 / 搜索。</summary>
    private ShellOverlayKind DetectShellFlyout()
    {
        var result = ShellOverlayKind.None;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!IsVisibleOnDesktop(hwnd))
            {
                return true;
            }

            var className = new StringBuilder(256);
            if (NativeMethods.GetClassName(hwnd, className, className.Capacity) <= 0)
            {
                return true;
            }

            if (!className.ToString().Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
            {
                return true;
            }

            var name = GetProcessName(hwnd);
            if (name is null)
            {
                return true;
            }

            if (StartMenuProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                result = ShellOverlayKind.StartMenu;
                return false;
            }

            if (SearchProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                result = ShellOverlayKind.Search;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>前台窗口铺满整个显示器且不是桌面/任务栏/自身时，视为全屏应用。</summary>
    private ShellOverlayKind DetectFullscreen()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero || !IsVisibleOnDesktop(foreground))
        {
            return ShellOverlayKind.None;
        }

        NativeMethods.GetWindowThreadProcessId(foreground, out var pid);
        if (pid == Environment.ProcessId) return ShellOverlayKind.None;
        var name = GetProcessName(foreground);
        if (name is null || name.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            return ShellOverlayKind.None;
        }

        // GetWindowRect 包含不可见的调整大小边框，可能把普通最大化窗口误判为全屏。
        if (NativeMethods.DwmGetWindowAttribute(foreground, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT rect, Marshal.SizeOf<NativeMethods.RECT>()) != 0
            && !NativeMethods.GetWindowRect(foreground, out rect))
        {
            return ShellOverlayKind.None;
        }

        var monitor = NativeMethods.MonitorFromWindow(foreground, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (monitor == IntPtr.Zero || (taskbar != IntPtr.Zero
            && monitor != NativeMethods.MonitorFromWindow(taskbar, NativeMethods.MONITOR_DEFAULTTONEAREST)))
        {
            return ShellOverlayKind.None;
        }

        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return ShellOverlayKind.None;
        }

        var coversMonitor = rect.Left <= info.rcMonitor.Left
            && rect.Top <= info.rcMonitor.Top
            && rect.Right >= info.rcMonitor.Right
            && rect.Bottom >= info.rcMonitor.Bottom;

        return coversMonitor ? ShellOverlayKind.Fullscreen : ShellOverlayKind.None;
    }

    private static bool IsVisibleOnDesktop(IntPtr hwnd) => NativeMethods.IsWindowVisible(hwnd)
        && (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) != 0
            || cloaked == 0);

    private string? GetProcessName(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
        {
            return null;
        }

        if (_processNames.TryGetValue(pid, out var cached))
        {
            return cached;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            var name = process.ProcessName;
            _processNames[pid] = name;
            return name;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _timer?.Stop();
        Changed = null;
        _processNames.Clear();
    }
}
