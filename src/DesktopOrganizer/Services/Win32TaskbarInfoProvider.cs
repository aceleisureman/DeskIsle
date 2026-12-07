using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using DesktopOrganizer.Core;
using DesktopOrganizer.Native;

namespace DesktopOrganizer.Services;

internal sealed class Win32TaskbarInfoProvider : ITaskbarInfoProvider
{
    private sealed record StartLookup(IntPtr Tray, ScreenRect Bar, double Scale, ScreenRect? Button, long CompletedAt, int Generation);
    private Task<StartLookup>? _startLookup;
    private StartLookup? _cachedStart;
    private long _nextStartLookup;
    private int _shellGeneration;

    internal void InvalidateShellCache()
    {
        _shellGeneration++;
        _cachedStart = null;
        _nextStartLookup = 0;
        // 保留尚未结束的单次后台查询；消费结果时按 generation 丢弃旧宿主数据。
    }

    /// <summary>后台 UIA 查询完成；订阅方应切回 UI Dispatcher 消费最新快照。</summary>
    public event Action? SnapshotReady;

    public TaskbarSnapshot? TryGetSnapshot()
    {
        var tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !NativeMethods.GetWindowRect(tray, out var actual)) return null;
        var monitor = NativeMethods.MonitorFromWindow(tray, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info)) return null;
        var work = ToScreenRect(info.rcWork);
        var screen = ToScreenRect(info.rcMonitor);
        var bar = ToScreenRect(actual);
        if (bar.Width <= 0 || bar.Height <= 0 || work.Width <= 0 || work.Height <= 0) return null;
        var horizontal = bar.Width >= bar.Height;
        // 仅沿任务栏长边裁到所在显示器；保留自动隐藏时移出屏幕的短边位置。
        bar = horizontal
            ? new ScreenRect(Math.Max(screen.Left, bar.Left), bar.Top, Math.Min(screen.Right, bar.Right), bar.Bottom)
            : new ScreenRect(bar.Left, Math.Max(screen.Top, bar.Top), bar.Right, Math.Min(screen.Bottom, bar.Bottom));
        if (bar.Width <= 0 || bar.Height <= 0) return null;
        var edge = horizontal
            ? bar.CenterY < screen.CenterY ? TaskbarEdge.Top : TaskbarEdge.Bottom
            : bar.CenterX < screen.CenterX ? TaskbarEdge.Left : TaskbarEdge.Right;
        var scale = NativeMethods.GetWindowScale(tray);
        var visibleThickness = horizontal
            ? Math.Min(bar.Bottom, screen.Bottom) - Math.Max(bar.Top, screen.Top)
            : Math.Min(bar.Right, screen.Right) - Math.Max(bar.Left, screen.Left);
        var visible = NativeMethods.IsWindowVisible(tray) && visibleThickness >= Math.Max(3, (int)Math.Round(8 * scale));
        var start = TryFindRealStartButton(tray, bar, scale);
        var source = "native-window";
        if (start is null)
        {
            start = TryGetAccessibleStartButton(tray, bar, scale);
            source = "accessibility";
        }
        // 居中任务栏的开始按钮随应用数量移动，不能用屏幕中心加固定偏移推算。
        // 查询尚未完成或没有可靠坐标时暂时隐藏；后台完成通知与恢复轮询负责重新定位。
        if (start is null) return null;
        return new TaskbarSnapshot
        {
            Taskbar = bar,
            StartButton = start.Value,
            WorkArea = work,
            Edge = edge,
            DpiScale = scale,
            IsVisible = visible,
            StartButtonSource = source,
        };
    }

    private ScreenRect? TryGetAccessibleStartButton(IntPtr tray, ScreenRect bar, double scale)
    {
        var now = Environment.TickCount64;
        bool Matches(StartLookup lookup) => lookup.Tray == tray && lookup.Bar == bar && lookup.Scale == scale
            && lookup.Generation == _shellGeneration;
        if (_startLookup is { IsCompleted: true } completed)
        {
            var result = completed.IsCompletedSuccessfully ? completed.Result : null;
            // 一次短暂失败不清掉相同布局下仍在有效期内的成功坐标。
            if (result?.Generation == _shellGeneration
                && (result.Button is not null || _cachedStart is null || !Matches(_cachedStart)))
                _cachedStart = result;
            _ = completed.Exception; // 观察后台异常，不让 Explorer 的失败中断主界面。
            _startLookup = null;
            _nextStartLookup = result is not null && !Matches(result) ? 0 : now + 1500;
        }
        if (_cachedStart is not null && !Matches(_cachedStart))
        {
            _cachedStart = null;
            _nextStartLookup = 0;
        }
        if (_startLookup is null && now >= _nextStartLookup)
        {
            // UI Automation 跨进程调用放在 MTA 后台线程，最多一个查询，避免阻塞鼠标交互。
            var generation = _shellGeneration;
            _startLookup = Task.Run(() => new StartLookup(tray, bar, scale,
                TryFindAccessibleStartButton(tray, bar, scale), Environment.TickCount64, generation));
            _ = _startLookup.ContinueWith(_ => SnapshotReady?.Invoke(), TaskScheduler.Default);
        }
        return _cachedStart is { } cached && Matches(cached) && now - cached.CompletedAt < 5000
            ? cached.Button : null;
    }

    private static ScreenRect? TryFindAccessibleStartButton(IntPtr tray, ScreenRect bar, double scale)
    {
        try
        {
            // 合成任务栏的开始按钮没有独立 HWND，改在任务栏自身的辅助功能树中查找。
            var root = AutomationElement.FromHandle(tray);
            if (root is null) return null;
            var identity = new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "Start"),
                new PropertyCondition(AutomationElement.ClassNameProperty, "Start"),
                new PropertyCondition(AutomationElement.NameProperty, "开始"),
                new PropertyCondition(AutomationElement.NameProperty, "Start"));
            var condition = new AndCondition(identity,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
            var button = root.FindFirst(TreeScope.Descendants, condition);
            if (button is null) return null;
            var bounds = button.Current.BoundingRectangle;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top)
                || !double.IsFinite(bounds.Right) || !double.IsFinite(bounds.Bottom)) return null;
            var candidate = new ScreenRect((int)Math.Round(bounds.Left), (int)Math.Round(bounds.Top),
                (int)Math.Round(bounds.Right), (int)Math.Round(bounds.Bottom));
            return IsValidStartButton(candidate, bar, scale) ? candidate : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException
            or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            // Explorer 重建任务栏期间元素可能失效，下一次轮询重新获取。
            return null;
        }
    }

    private static ScreenRect? TryFindRealStartButton(IntPtr tray, ScreenRect bar, double scale)
    {
        ScreenRect? result = null;
        // EnumChildWindows 已遍历全部后代，无需递归，覆盖 Win10/Win11 的容器层级差异。
        NativeMethods.EnumChildWindows(tray, (hwnd, _) =>
        {
            var name = new StringBuilder(128);
            NativeMethods.GetClassName(hwnd, name, name.Capacity);
            if (!name.ToString().Equals("Start", StringComparison.OrdinalIgnoreCase)
                && !name.ToString().Equals("StartButton", StringComparison.OrdinalIgnoreCase)) return true;
            // Win11 的合成任务栏会隐藏原生 Start 代理，但仍维护它的真实布局矩形。
            // 接受任务栏窗口树中的有效矩形，避免跳过它后把入口放到应用图标区域。
            if (!NativeMethods.GetWindowRect(hwnd, out var rect)) return true;
            var candidate = ToScreenRect(rect);
            if (!IsValidStartButton(candidate, bar, scale)) return true;
            result = candidate;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static bool IsValidStartButton(ScreenRect candidate, ScreenRect bar, double scale) =>
        candidate.Width > 0 && candidate.Height > 0 && candidate.Width <= 160 * scale
        && candidate.Height <= 160 * scale && candidate.Left >= bar.Left && candidate.Right <= bar.Right
        && candidate.Top >= bar.Top && candidate.Bottom <= bar.Bottom;

    private static ScreenRect ToScreenRect(NativeMethods.RECT rect) =>
        new(rect.Left, rect.Top, rect.Right, rect.Bottom);
}
