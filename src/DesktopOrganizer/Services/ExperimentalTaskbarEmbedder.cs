using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DesktopOrganizer.Core;
using DesktopOrganizer.Native;

namespace DesktopOrganizer.Services;

/// <summary>在支持子窗口的任务栏上嵌入本进程入口；合成任务栏及 DPI 上下文不匹配时使用兼容叠层。</summary>
internal sealed class ExperimentalTaskbarEmbedder
{
    private readonly Func<(IntPtr Handle, string Kind)> _findHost;
    private IntPtr _buttonHwnd;
    private IntPtr _hostHwnd;
    private uint _buttonProcessId, _buttonThreadId, _hostProcessId, _hostThreadId;
    private IntPtr _originalParent;
    private uint _originalParentProcessId, _originalParentThreadId;
    private int _originalStyle;
    private int _originalExStyle;
    private NativeMethods.RECT _originalRect;
    private bool _savedState;
    private bool _attached;

    public ExperimentalTaskbarEmbedder() : this(FindTaskbarHost) { }
    internal ExperimentalTaskbarEmbedder(Func<(IntPtr Handle, string Kind)> findHost) => _findHost = findHost;
    public bool IsButtonAlive => MatchesIdentity(_buttonHwnd, _buttonProcessId, _buttonThreadId);
    public bool IsAttached => _attached && IsButtonAlive
        && MatchesIdentity(_hostHwnd, _hostProcessId, _hostThreadId)
        && NativeMethods.GetParent(_buttonHwnd) == _hostHwnd;
    public string? LastError { get; private set; }
    public string HostKind { get; private set; } = "none";
    public bool HasPendingRestore => _savedState && !_attached;
    public bool RequiresEnvironmentChange { get; private set; }

    public bool TryAttach(Window button)
    {
        try
        {
            var handle = new WindowInteropHelper(button).EnsureHandle();
            if (IsAttached && handle == _buttonHwnd) return true;
            if (_savedState)
            {
                Detach();
                // 上次恢复未完成时保留原快照，下一次重试，不用新状态覆盖它。
                if (_savedState) return false;
            }
            LastError = null;
            RequiresEnvironmentChange = false;
            _buttonHwnd = handle;
            _buttonThreadId = NativeMethods.GetWindowThreadProcessId(handle, out _buttonProcessId);
            var host = _findHost();
            HostKind = host.Kind;
            _hostHwnd = host.Handle;
            _hostThreadId = NativeMethods.GetWindowThreadProcessId(_hostHwnd, out _hostProcessId);
            if (_hostHwnd == IntPtr.Zero)
            {
                RequiresEnvironmentChange = HostKind == "composition-bridge";
                LastError = HostKind == "composition-bridge"
                    ? "当前任务栏使用合成内容桥，已使用兼容叠层。" : "任务栏宿主暂未就绪。";
                return false;
            }
            if (!IsButtonAlive || !MatchesIdentity(_hostHwnd, _hostProcessId, _hostThreadId)
                || _hostHwnd == _buttonHwnd || NativeMethods.IsChild(_buttonHwnd, _hostHwnd))
            {
                LastError = "入口或任务栏宿主窗口已失效。";
                return false;
            }
            try
            {
                var buttonDpi = NativeMethods.GetWindowDpiAwarenessContext(_buttonHwnd);
                var hostDpi = NativeMethods.GetWindowDpiAwarenessContext(_hostHwnd);
                if (buttonDpi == IntPtr.Zero || hostDpi == IntPtr.Zero
                    || !NativeMethods.AreDpiAwarenessContextsEqual(buttonDpi, hostDpi))
                {
                    RequiresEnvironmentChange = true;
                    LastError = "入口与任务栏的 DPI 上下文不同，已使用兼容叠层。";
                    return false;
                }
            }
            catch (EntryPointNotFoundException)
            {
                RequiresEnvironmentChange = true;
                LastError = "当前系统缺少 DPI 上下文查询，已使用兼容叠层。";
                return false;
            }
            _originalParent = NativeMethods.GetParent(_buttonHwnd);
            _originalParentThreadId = NativeMethods.GetWindowThreadProcessId(_originalParent, out _originalParentProcessId);
            if (!TryReadStyle(NativeMethods.GWL_STYLE, out _originalStyle)
                || !TryReadStyle(NativeMethods.GWL_EXSTYLE, out _originalExStyle)) return Fail("GetWindowLong");
            if (!NativeMethods.GetWindowRect(_buttonHwnd, out _originalRect)) return Fail("GetWindowRect");
            _savedState = true;
            var style = (_originalStyle | NativeMethods.WS_CHILD | NativeMethods.WS_CLIPSIBLINGS) & ~NativeMethods.WS_POPUP;
            var exStyle = (_originalExStyle | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
            if (!SetStyle(NativeMethods.GWL_STYLE, style) || !SetStyle(NativeMethods.GWL_EXSTYLE, exStyle))
                return Fail("SetWindowLong");
            if (!TrySetParent(_hostHwnd)) return Fail("SetParent");
            if (!IsButtonAlive || !MatchesIdentity(_hostHwnd, _hostProcessId, _hostThreadId))
                return Fail("嵌入窗口身份复核");
            if (!NativeMethods.SetWindowPos(_buttonHwnd, new IntPtr(NativeMethods.HWND_TOP), 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE
                | NativeMethods.SWP_FRAMECHANGED)) return Fail("SetWindowPos");
            SynchronizeUiState(_hostHwnd);
            _attached = true;
            return true;
        }
        catch (Exception ex)
        {
            var reason = ex.Message;
            Detach();
            LastError = _savedState ? reason + "；恢复待重试：" + LastError : reason;
            return false;
        }
    }

    public bool TryMoveInHost(ScreenRect screenButton)
    {
        if (!IsAttached) { LastError = "任务栏宿主、窗口身份或父子关系已失效。"; return false; }
        var width = (long)screenButton.Right - screenButton.Left;
        var height = (long)screenButton.Bottom - screenButton.Top;
        if (width <= 0 || width > int.MaxValue || height <= 0 || height > int.MaxValue)
        {
            LastError = "入口目标矩形尺寸无效。";
            return false;
        }
        var target = new NativeMethods.RECT
        {
            Left = screenButton.Left, Top = screenButton.Top, Right = screenButton.Right, Bottom = screenButton.Bottom
        };
        // 两个点作为 RECT 一起转换，Windows 会处理 RTL 宿主的左右镜像。
        if (!MapRect(IntPtr.Zero, _hostHwnd, ref target)
            || !NativeMethods.GetClientRect(_hostHwnd, out var client)) return MoveFailure("MapWindowPoints/GetClientRect");
        if (target.Left < client.Left || target.Top < client.Top || target.Right > client.Right || target.Bottom > client.Bottom)
        {
            LastError = "入口矩形超出任务栏宿主客户区。";
            return false;
        }
        if (!NativeMethods.GetWindowRect(_buttonHwnd, out var actual)) return MoveFailure("GetWindowRect");
        if (SameRect(actual, screenButton) && NativeMethods.IsWindowVisible(_buttonHwnd))
        {
            LastError = null;
            return true;
        }
        if (!IsAttached) { LastError = "移动前窗口身份或父子关系已变化。"; return false; }
        if (!NativeMethods.SetWindowPos(_buttonHwnd, new IntPtr(NativeMethods.HWND_TOP), target.Left, target.Top,
            target.Right - target.Left, target.Bottom - target.Top,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW)) return MoveFailure("SetWindowPos");
        if (!IsAttached || !NativeMethods.GetWindowRect(_buttonHwnd, out actual)) return MoveFailure("移动后窗口复核");
        if (!SameRect(actual, screenButton))
        {
            LastError = "嵌入后的物理位置与目标不一致。";
            return false;
        }
        LastError = null;
        return true;
    }

    public void Detach()
    {
        _attached = false;
        if (!_savedState || !IsButtonAlive)
        {
            // 原入口已销毁或句柄已复用时，绝不在另一个窗口上写入快照。
            ClearSavedState();
            return;
        }
        var parent = MatchesIdentity(_originalParent, _originalParentProcessId, _originalParentThreadId)
            ? _originalParent : IntPtr.Zero;
        var style = _originalStyle;
        if (_originalParent != IntPtr.Zero && parent == IntPtr.Zero && (style & NativeMethods.WS_CHILD) != 0)
            style = (style & ~NativeMethods.WS_CHILD) | NativeMethods.WS_POPUP;
        if (!TrySetParent(parent)) { LastError = ErrorText("恢复 SetParent"); return; }
        if (!SetStyle(NativeMethods.GWL_STYLE, style) || !SetStyle(NativeMethods.GWL_EXSTYLE, _originalExStyle))
        { LastError = ErrorText("恢复窗口样式"); return; }
        var rect = _originalRect;
        if ((style & NativeMethods.WS_CHILD) != 0 && parent != IntPtr.Zero && !MapRect(IntPtr.Zero, parent, ref rect))
        { LastError = ErrorText("恢复 MapWindowPoints"); return; }
        if (!NativeMethods.SetWindowPos(_buttonHwnd,
            new IntPtr((_originalExStyle & NativeMethods.WS_EX_TOPMOST) != 0 ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST),
            rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED))
        { LastError = ErrorText("恢复 SetWindowPos"); return; }
        if (!IsButtonAlive || NativeMethods.GetParent(_buttonHwnd) != parent
            || NativeMethods.GetWindowLong(_buttonHwnd, NativeMethods.GWL_STYLE) != style
            || NativeMethods.GetWindowLong(_buttonHwnd, NativeMethods.GWL_EXSTYLE) != _originalExStyle
            || !NativeMethods.GetWindowRect(_buttonHwnd, out var actual) || !EqualRect(actual, _originalRect))
        {
            LastError = "入口恢复结果未通过原生状态核对，保留快照待重试。";
            return;
        }
        SynchronizeUiState(parent);
        ClearSavedState();
    }

    private void ClearSavedState()
    {
        _savedState = false;
        _hostHwnd = IntPtr.Zero;
        _hostProcessId = _hostThreadId = 0;
        HostKind = "none";
    }

    private bool TryReadStyle(int index, out int value)
    {
        Marshal.SetLastPInvokeError(0);
        value = NativeMethods.GetWindowLong(_buttonHwnd, index);
        return value != 0 || Marshal.GetLastPInvokeError() == 0;
    }

    private bool SetStyle(int index, int value)
    {
        if (!IsButtonAlive) return false;
        Marshal.SetLastPInvokeError(0);
        var previous = NativeMethods.SetWindowLong(_buttonHwnd, index, value);
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) return false;
        return NativeMethods.GetWindowLong(_buttonHwnd, index) == value;
    }

    private bool TrySetParent(IntPtr parent)
    {
        if (!IsButtonAlive) return false;
        if (NativeMethods.GetParent(_buttonHwnd) == parent) return true;
        Marshal.SetLastPInvokeError(0);
        var previous = NativeMethods.SetParent(_buttonHwnd, parent);
        if (previous == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0) return false;
        return NativeMethods.GetParent(_buttonHwnd) == parent;
    }

    private static bool MatchesIdentity(IntPtr hwnd, uint processId, uint threadId)
    {
        if (hwnd == IntPtr.Zero || processId == 0 || threadId == 0 || !NativeMethods.IsWindow(hwnd)) return false;
        var currentThread = NativeMethods.GetWindowThreadProcessId(hwnd, out var currentProcess);
        return currentThread == threadId && currentProcess == processId;
    }

    private static bool MapRect(IntPtr from, IntPtr to, ref NativeMethods.RECT rect)
    {
        Marshal.SetLastPInvokeError(0);
        return MapWindowPoints(from, to, ref rect, 2) != 0 || Marshal.GetLastPInvokeError() == 0;
    }

    private static bool EqualRect(NativeMethods.RECT first, NativeMethods.RECT second)
        => first.Left == second.Left && first.Top == second.Top && first.Right == second.Right && first.Bottom == second.Bottom;
    private static bool SameRect(NativeMethods.RECT actual, ScreenRect expected)
        => actual.Left == expected.Left && actual.Top == expected.Top && actual.Right == expected.Right && actual.Bottom == expected.Bottom;

    private void SynchronizeUiState(IntPtr parent)
    {
        const uint flags = 0x0003; // SMTO_BLOCK | SMTO_ABORTIFHUNG
        const int changeUiState = 0x0127, queryUiState = 0x0129;
        const uint knownUiFlags = 0x0007;
        if (parent != IntPtr.Zero && SendMessageTimeout(parent, queryUiState, IntPtr.Zero, IntPtr.Zero,
                flags, 50, out var state) != IntPtr.Zero)
        {
            var bits = unchecked((uint)state.ToInt64()) & knownUiFlags;
            // 仅向本入口发送状态更改，宿主查询最多等待 50ms。
            SendMessageTimeout(_buttonHwnd, changeUiState, new IntPtr(1 | (bits << 16)), IntPtr.Zero, flags, 50, out _);
            SendMessageTimeout(_buttonHwnd, changeUiState, new IntPtr(2 | ((knownUiFlags & ~bits) << 16)), IntPtr.Zero, flags, 50, out _);
        }
        else
        {
            SendMessageTimeout(_buttonHwnd, changeUiState, new IntPtr(3 /* UIS_INITIALIZE */), IntPtr.Zero, flags, 50, out _);
        }
    }

    private static string ErrorText(string operation)
    {
        var error = Marshal.GetLastPInvokeError();
        return error == 0 ? operation + " 未达到目标状态。" : $"{operation} 失败 ({error}: {new Win32Exception(error).Message})";
    }
    private bool Fail(string operation)
    {
        var reason = ErrorText(operation);
        Detach();
        LastError = _savedState ? reason + "；恢复待重试：" + LastError : reason;
        return false;
    }
    private bool MoveFailure(string operation) { LastError = ErrorText(operation); return false; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref NativeMethods.RECT points, uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    private static (IntPtr Handle, string Kind) FindTaskbarHost()
    {
        var tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return (IntPtr.Zero, "none");
        var composition = false;
        NativeMethods.EnumChildWindows(tray, (hwnd, _) =>
        {
            var name = new System.Text.StringBuilder(128);
            NativeMethods.GetClassName(hwnd, name, name.Capacity);
            if (name.ToString().Equals("Windows.UI.Composition.DesktopWindowContentBridge", StringComparison.Ordinal)
                && NativeMethods.IsWindowVisible(hwnd)) composition = true;
            return !composition;
        }, IntPtr.Zero);
        return composition ? (IntPtr.Zero, "composition-bridge") : (tray, "shell-tray");
    }
}
