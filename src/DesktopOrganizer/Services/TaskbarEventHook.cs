using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using DesktopOrganizer.Native;

namespace DesktopOrganizer.Services;

/// <summary>
/// 进程外监听前台、任务栏层级及 Shell 可见状态变化；合并到下一次 UI 调度，
/// 不等待恢复轮询，也不向 explorer.exe 注入代码。
/// </summary>
internal sealed class TaskbarEventHook : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action _onTaskbarChanged;
    private readonly Action? _onShellEnvironmentChanged;
    private readonly NativeMethods.WinEventDelegate _callback;
    private HwndSource? _notificationWindow;
    private bool _environmentChangePending;
    internal int TaskbarCreatedMessage { get; private set; }
    internal IntPtr NotificationWindowHandle => _notificationWindow?.Handle ?? IntPtr.Zero;
    private readonly List<IntPtr> _hooks = new();
    private DispatcherOperation? _refreshOperation;
    private IntPtr _lastTaskbar;
    private IntPtr _lastForeground;
    private bool _disposed;

    public TaskbarEventHook(Dispatcher dispatcher, Action onTaskbarChanged, Action? onShellEnvironmentChanged = null)
    {
        _dispatcher = dispatcher;
        _onTaskbarChanged = onTaskbarChanged;
        _onShellEnvironmentChanged = onShellEnvironmentChanged;
        _callback = OnWinEvent;
    }

    public bool Start()
    {
        if (_disposed) return false;
        StartShellNotifications();
        if (_hooks.Count != 0) return true;

        _lastTaskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        _lastForeground = NativeMethods.GetForegroundWindow();
        // 前台切到本进程也要刷新；对象事件跳过自身，避免 SetWindowPos 形成反馈循环。
        if (AddHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND, skipOwnProcess: false)
            && AddHook(NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH, NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH, skipOwnProcess: false)
            && AddHook(NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, skipOwnProcess: true)
            && AddHook(NativeMethods.EVENT_OBJECT_CLOAKED, NativeMethods.EVENT_OBJECT_UNCLOAKED, skipOwnProcess: true))
        {
            return true;
        }

        ReleaseHooks();
        return false;
    }

    private bool AddHook(uint first, uint last, bool skipOwnProcess)
    {
        var hook = NativeMethods.SetWinEventHook(first, last, IntPtr.Zero, _callback, 0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | (skipOwnProcess ? NativeMethods.WINEVENT_SKIPOWNPROCESS : 0));
        if (hook == IntPtr.Zero) return false;
        _hooks.Add(hook);
        return true;
    }

    private void OnWinEvent(
        IntPtr hook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint eventThread,
        uint eventTime)
    {
        if (_disposed) return;
        if (eventType is NativeMethods.EVENT_SYSTEM_FOREGROUND or NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH)
        {
            _lastForeground = NativeMethods.GetForegroundWindow();
            QueueRefresh();
            return;
        }

        if (hwnd == IntPtr.Zero || idChild != 0
            || (idObject != NativeMethods.OBJID_WINDOW
                && !(eventType == NativeMethods.EVENT_OBJECT_REORDER && idObject == NativeMethods.OBJID_CLIENT))) return;
        if (eventType is not (NativeMethods.EVENT_OBJECT_CREATE or NativeMethods.EVENT_OBJECT_DESTROY
            or NativeMethods.EVENT_OBJECT_SHOW or NativeMethods.EVENT_OBJECT_HIDE
            or NativeMethods.EVENT_OBJECT_REORDER or NativeMethods.EVENT_OBJECT_LOCATIONCHANGE
            or NativeMethods.EVENT_OBJECT_CLOAKED or NativeMethods.EVENT_OBJECT_UNCLOAKED)) return;

        // SKIPOWNPROCESS 按事件的产生进程过滤；跨进程父窗口也可能为本进程窗口产生事件。
        NativeMethods.GetWindowThreadProcessId(hwnd, out var ownerProcess);
        if (ownerProcess == Environment.ProcessId) return;

        // 顶层窗口的创建、销毁、显示、隐藏和 DWM Cloak 状态变化，
        // 直接影响 Dock 中的运行应用列表。这里不等前台窗口变化，
        // 让新打开或关闭的程序能在下一次合并调度时立即反映出来。
        if (idObject == NativeMethods.OBJID_WINDOW
            && eventType is NativeMethods.EVENT_OBJECT_CREATE or NativeMethods.EVENT_OBJECT_DESTROY
                or NativeMethods.EVENT_OBJECT_SHOW or NativeMethods.EVENT_OBJECT_HIDE
                or NativeMethods.EVENT_OBJECT_CLOAKED or NativeMethods.EVENT_OBJECT_UNCLOAKED)
        {
            QueueRefresh();
            return;
        }

        var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        var relevant = hwnd == taskbar || hwnd == _lastTaskbar || hwnd == _lastForeground
            || hwnd == NativeMethods.GetForegroundWindow()
            || (taskbar != IntPtr.Zero && NativeMethods.IsChild(taskbar, hwnd));
        _lastTaskbar = taskbar;
        if (!relevant)
        {
            var name = new StringBuilder(128);
            NativeMethods.GetClassName(hwnd, name, name.Capacity);
            relevant = name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd"
                or "Windows.UI.Core.CoreWindow";
        }
        if (relevant) QueueRefresh();
    }

    private void StartShellNotifications()
    {
        if (_notificationWindow is not null) return;
        try
        {
            _dispatcher.VerifyAccess();
            TaskbarCreatedMessage = unchecked((int)RegisterWindowMessage("TaskbarCreated"));
            // 广播只发送到顶层窗口。此窗口保持隐藏且没有 WS_CHILD，不能使用 HWND_MESSAGE。
            _notificationWindow = new HwndSource(new HwndSourceParameters("DesktopOrganizer.ShellNotifications")
            {
                WindowStyle = NativeMethods.WS_POPUP,
                ExtendedWindowStyle = NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE,
                Width = 0,
                Height = 0,
                ParentWindow = IntPtr.Zero,
                HwndSourceHook = OnShellMessage,
            });
            // 工具以提升权限运行时，仍接收普通权限 Explorer 的这一条注册消息。
            if (TaskbarCreatedMessage != 0)
                ChangeWindowMessageFilterEx(_notificationWindow.Handle, (uint)TaskbarCreatedMessage, 1, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or ExternalException or EntryPointNotFoundException)
        {
            _notificationWindow?.Dispose();
            _notificationWindow = null;
        }
    }

    private IntPtr OnShellMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        var shellCreated = TaskbarCreatedMessage != 0 && message == TaskbarCreatedMessage;
        var resumed = message == 0x0218 /* WM_POWERBROADCAST */ && wParam.ToInt64() is 7 or 18;
        if (shellCreated || resumed || message is NativeMethods.WM_DISPLAYCHANGE or NativeMethods.WM_DPICHANGED
            or NativeMethods.WM_SETTINGCHANGE or 0x031A /* WM_THEMECHANGED */ or 0x031E /* WM_DWMCOMPOSITIONCHANGED */)
            QueueRefresh(environmentChanged: true);
        return IntPtr.Zero;
    }

    private void QueueRefresh(bool environmentChanged = false)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        _environmentChangePending |= environmentChanged;
        if (_refreshOperation is { Status: DispatcherOperationStatus.Pending }) return;

        _refreshOperation = _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            _refreshOperation = null;
            if (_disposed) return;
            var changed = _environmentChangePending;
            _environmentChangePending = false;
            if (changed) _onShellEnvironmentChanged?.Invoke();
            _onTaskbarChanged();
        }));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr changeFilter);

    private void ReleaseHooks()
    {
        foreach (var hook in _hooks) NativeMethods.UnhookWinEvent(hook);
        _hooks.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshOperation?.Abort();
        _refreshOperation = null;
        _environmentChangePending = false;
        ReleaseHooks();
        _notificationWindow?.Dispose();
        _notificationWindow = null;
    }
}
