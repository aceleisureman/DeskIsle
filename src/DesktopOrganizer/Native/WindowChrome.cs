using System.Windows;
using System.Windows.Interop;

namespace DesktopOrganizer.Native;

internal static class WindowChrome
{
    public static void ApplyToolWindow(Window window, bool noActivate = false)
    {
        var helper = new WindowInteropHelper(window);
        helper.EnsureHandle();
        var hwnd = helper.Handle;
        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        ex |= NativeMethods.WS_EX_TOOLWINDOW;
        ex &= ~NativeMethods.WS_EX_APPWINDOW;
        if (noActivate)
        {
            ex |= NativeMethods.WS_EX_NOACTIVATE;
        }

        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);

        // 透明窗口由 WPF 自绘圆角，避免系统在整个 HWND 外再生成一层轮廓。
        var preference = window.AllowsTransparency
            ? NativeMethods.DWMWCP_DONOTROUND
            : NativeMethods.DWMWCP_ROUND;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref preference,
            sizeof(int));
    }

    public static void ApplyHotZoneStyles(Window window)
    {
        var helper = new WindowInteropHelper(window);
        helper.EnsureHandle();
        var hwnd = helper.Handle;
        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        // 去掉 NOACTIVATE：部分环境会导致收不到 MouseEnter
        ex |= NativeMethods.WS_EX_TOOLWINDOW;
        // AllowsTransparency 依赖 WS_EX_LAYERED；清掉会变成不透明黑底
        if (!window.AllowsTransparency)
        {
            ex &= ~NativeMethods.WS_EX_LAYERED;
        }

        ex &= ~NativeMethods.WS_EX_APPWINDOW;
        ex &= ~NativeMethods.WS_EX_NOACTIVATE;
        // 不要加 WS_EX_TRANSPARENT，否则收不到 hover
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);
    }

    /// <summary>保留 WPF 可见状态，只在 Win32 层隐藏/显示（避免重新激活抢焦点）。</summary>
    public static void SetVisible(Window window, bool visible)
    {
        var helper = new WindowInteropHelper(window);
        helper.EnsureHandle();
        var hwnd = helper.Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var flags = NativeMethods.SWP_NOMOVE
            | NativeMethods.SWP_NOSIZE
            | NativeMethods.SWP_NOZORDER
            | NativeMethods.SWP_NOACTIVATE
            | (visible ? NativeMethods.SWP_SHOWWINDOW : NativeMethods.SWP_HIDEWINDOW);

        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, flags);
    }

    public static void MoveWindowPixels(Window window, int left, int top, int width, int height, bool topmost)    {
        var helper = new WindowInteropHelper(window);
        helper.EnsureHandle();
        var hwnd = helper.Handle;
        var flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW;
        var insertAfter = topmost ? new IntPtr(NativeMethods.HWND_TOPMOST) : IntPtr.Zero;
        NativeMethods.SetWindowPos(hwnd, insertAfter, left, top, width, height, flags);
    }

    /// <summary>无边框 + DWM Mica + 圆角 + 系统阴影（Win11）。</summary>
    public static void ApplyMicaShell(Window window, int backdrop = NativeMethods.DWMSBT_MAINWINDOW)
    {
        var helper = new WindowInteropHelper(window);
        helper.EnsureHandle();
        var hwnd = helper.Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // 按钮窗口走透明叠层，不应用 Mica；这里只针对面板窗口
        // DWM Mica 需要非 layered 窗口，WPF 的 AllowsTransparency=false 已满足。

        // 圆角
        var corner = NativeMethods.DWMWCP_ROUND;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        // Mica 背景
        var backdropValue = backdrop;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropValue, sizeof(int));

        // 系统阴影（无边框窗口默认无阴影，加 CS_DROPSHADOW）
        var cls = NativeMethods.GetClassLong32(hwnd, NativeMethods.GCL_STYLE);
        if ((cls & NativeMethods.CS_DROPSHADOW) == 0)
        {
            NativeMethods.SetClassLong32(hwnd, NativeMethods.GCL_STYLE, cls | NativeMethods.CS_DROPSHADOW);
        }
    }
}
