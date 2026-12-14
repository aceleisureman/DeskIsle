using System.Drawing;
using System.Runtime.InteropServices;
using DesktopOrganizer.Native;
using Interop.UIAutomationClient;

namespace DesktopOrganizer.Services;

/// <summary>托盘图标出现的区域。</summary>
public enum TrayIconZone
{
    /// <summary>任务栏托盘里直接可见的图标。</summary>
    Visible,

    /// <summary>“显示隐藏的图标”浮出层里的图标。</summary>
    Overflow,

    /// <summary>系统自带的托盘位：展开按钮、输入法、网络、音量、时钟、显示桌面。</summary>
    SystemChrome,
}

/// <summary>一枚托盘图标。坐标是屏幕物理像素，和 UIA、BitBlt 共用同一坐标系。</summary>
public sealed class TrayIconEntry
{
    /// <summary>图标提示文本（UIA Name），可能为空或随应用状态改变。</summary>
    public string Name { get; init; } = "";

    public TrayIconZone Zone { get; init; }

    /// <summary>按钮整体区域，通常 32x48（可见区）或 40x40（溢出层）。</summary>
    public Rectangle Bounds { get; init; }

    /// <summary>图标本体区域，按按钮实际尺寸自适应居中裁剪（兼容高分屏 20/24/32px 图标）。</summary>
    public Rectangle Glyph
    {
        get
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return Bounds;
            var side = Math.Clamp(Math.Min(Bounds.Width, Bounds.Height) - 8, 16, 32);
            var width = Math.Min(side, Bounds.Width);
            var height = Math.Min(side, Bounds.Height);
            return new Rectangle(Bounds.Left + (Bounds.Width - width) / 2, Bounds.Top + (Bounds.Height - height) / 2, width, height);
        }
    }

    public string AutomationId { get; init; } = "";

    public string ClassName { get; init; } = "";

    /// <summary>是否“显示隐藏的图标”那个展开箭头。</summary>
    public bool IsOverflowToggle => Zone == TrayIconZone.SystemChrome && ClassName == "SystemTray.NormalButton"
        && AutomationId == "SystemTrayIcon" && TrayIconCatalog.IsOverflowToggleName(Name);

    internal IUIAutomationElement? Element { get; init; }

    /// <summary>本次 Explorer 生命周期内的 UIA 运行时身份，无法读取或重复时为空。</summary>
    internal string RuntimeIdentity { get; init; } = "";

    /// <summary>提交给界面的值快照，避免把后台创建的 COM 元素传给界面线程。</summary>
    internal TrayIconEntry Snapshot(bool keepElement = false, string? runtimeIdentity = null) => new()
    {
        Name = Name,
        Zone = Zone,
        Bounds = Bounds,
        AutomationId = AutomationId,
        ClassName = ClassName,
        RuntimeIdentity = runtimeIdentity ?? RuntimeIdentity,
        Element = keepElement ? Element : null,
    };

    public override string ToString() => $"[{Zone}] {Name} {Bounds.Width}x{Bounds.Height}@{Bounds.Left},{Bounds.Top}";
}

/// <summary>Win11 托盘枚举：UIA 读任务栏 XAML 树，必要时展开溢出浮层。</summary>
public static class TrayIconCatalog
{
    private const string TrayWindowClass = "Shell_TrayWnd";
    private const string OverflowWindowClass = "TopLevelWindowForOverflowXamlIsland";
    private const string IconAutomationId = "NotifyItemIcon";
    private const string ChromeAutomationId = "SystemTrayIcon";

    // SystemTrayIcon 和 NormalButton 也用于其他系统按钮，名称必须明确表示隐藏图标入口。
    internal static bool IsOverflowToggleName(string name)
    {
        var label = name.Trim().TrimEnd('。', '.');
        return label is "显示隐藏的图标" or "显示隐藏图标" or "隐藏图标菜单" or "隐藏的图标菜单" or "顯示隱藏的圖示" or "顯示隱藏的圖標"
            || label.Equals("Show hidden icons", StringComparison.OrdinalIgnoreCase)
            || label.Equals("Hidden icon menu", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>最近一次展开溢出浮层失败的原因，供诊断用。</summary>
    public static string? LastOverflowError { get; private set; }

    /// <summary>溢出浮层是走 UIA Invoke 打开的，还是退回物理点击打开的（invoke/click/null）。</summary>
    public static string? OverflowOpenPath { get; private set; }

    /// <summary>任务栏不可读时返回失败，调用方可以保留最后一次有效快照。</summary>
    internal static bool TryCaptureVisible(out IReadOnlyList<TrayIconEntry> icons)
    {
        icons = Array.Empty<TrayIconEntry>();
        if (!TryGetTrayRoot(out var automation, out var root)) return false;
        if (!TryReadIcons(automation!, root!, TrayIconZone.Visible, out var entries)) return false;
        icons = entries.Select(entry => entry.Snapshot()).ToArray();
        return true;
    }

    internal static bool IsOverflowVisible() => VisibleOverflowWindow() != IntPtr.Zero;

    /// <summary>已有浮层只读，只有 allowOpen 为真时才主动展开，成功后在浮层仍可见时回调。</summary>
    internal static bool TryCaptureOverflow(bool allowOpen, Action<IReadOnlyList<TrayIconEntry>> onOverflow,
        CancellationToken cancellation)
    {
        var window = VisibleOverflowWindow();
        var openedHere = false;
        if (cancellation.IsCancellationRequested || (window == IntPtr.Zero && !allowOpen)) return false;
        try
        {
            IUIAutomation automation;
            if (window == IntPtr.Zero)
            {
                if (!TryGetTrayRoot(out var trayAutomation, out var root)) return false;
                automation = trayAutomation!;
                window = OpenOverflow(automation, root!, 1500, out openedHere, cancellation);
                if (window == IntPtr.Zero || cancellation.IsCancellationRequested) return false;
            }
            else automation = (IUIAutomation)new CUIAutomationClass();
            var overflowRoot = automation.ElementFromHandle(window);
            if (overflowRoot is null || overflowRoot.CurrentIsOffscreen != 0
                || !TryReadIcons(automation, overflowRoot, TrayIconZone.Overflow, out var entries)) return false;
            if (!IsCurrentOverflowWindow(window)) return false;
            if (entries.Count == 0)
            {
                // 空列表也可能是浮层动画尚未完成。只在当前浮层内确认，避免关闭后再次物理展开。
                Thread.Sleep(80);
                if (cancellation.IsCancellationRequested || !IsCurrentOverflowWindow(window)
                    || overflowRoot.CurrentIsOffscreen != 0
                    || !TryReadIcons(automation, overflowRoot, TrayIconZone.Overflow, out var confirmed)
                    || confirmed.Count != 0) return false;
                entries = confirmed;
            }
            if (!IsCurrentOverflowWindow(window) || !AreIconsExposed(window, entries)) return false;
            onOverflow(entries.Select(entry => entry.Snapshot()).ToArray());
            if (cancellation.IsCancellationRequested || !IsCurrentOverflowWindow(window)
                || !TryReadIcons(automation, overflowRoot, TrayIconZone.Overflow, out var afterCapture)) return false;
            return IsCurrentOverflowWindow(window) && AreIconsExposed(window, afterCapture)
                && HaveSameButtons(entries, afterCapture);
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            if (openedHere && window != IntPtr.Zero) CloseOverflow(window);
        }
    }

    private static bool TryGetTrayRoot(out IUIAutomation? automation, out IUIAutomationElement? root)
    {
        automation = null;
        root = null;
        var window = NativeMethods.FindWindow(TrayWindowClass, null);
        if (!IsTaskbarReadable(window)) return false;
        try
        {
            automation = (IUIAutomation)new CUIAutomationClass();
            root = automation.ElementFromHandle(window);
            return root is not null && root.CurrentIsOffscreen == 0;
        }
        catch (COMException)
        {
            return false;
        }
    }

    internal static bool IsTaskbarReadable(IntPtr window)
    {
        if (window == IntPtr.Zero || !NativeMethods.IsWindowVisible(window)
            || !NativeMethods.GetWindowRect(window, out var bounds)) return false;
        var monitor = NativeMethods.MonitorFromWindow(window, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info)) return false;
        var visible = Rectangle.Intersect(new Rectangle(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
            new Rectangle(info.rcMonitor.Left, info.rcMonitor.Top,
                info.rcMonitor.Right - info.rcMonitor.Left, info.rcMonitor.Bottom - info.rcMonitor.Top));
        var horizontal = bounds.Right - bounds.Left >= bounds.Bottom - bounds.Top;
        return (horizontal ? visible.Height : visible.Width) >= Math.Max(3, (int)Math.Round(8 * NativeMethods.GetWindowScale(window)));
    }

    private static IntPtr VisibleOverflowWindow()
    {
        var window = NativeMethods.FindWindow(OverflowWindowClass, null);
        return window != IntPtr.Zero && NativeMethods.IsWindowVisible(window) ? window : IntPtr.Zero;
    }

    // 窗口的可见标记在被其它窗口覆盖时仍为真。确认中心点属于任务栏，避免将覆盖物存成托盘原图。
    internal static bool IsIconExposed(IntPtr host, Rectangle bounds)
    {
        if (host == IntPtr.Zero) return false;
        var point = new NativeMethods.POINT { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
        var window = Pointer.WindowFromPoint(point);
        return window != IntPtr.Zero && Pointer.GetAncestor(window, 2) == host;
    }

    private static bool IsCurrentOverflowWindow(IntPtr expectedWindow) =>
        expectedWindow != IntPtr.Zero && VisibleOverflowWindow() == expectedWindow
        && NativeMethods.IsWindowVisible(expectedWindow);

    private static bool AreIconsExposed(IntPtr host, IReadOnlyList<TrayIconEntry> icons)
    {
        foreach (var icon in icons)
            if (!IsIconExposed(host, icon.Bounds)) return false;
        return true;
    }

    private static bool HaveSameButtons(IReadOnlyList<TrayIconEntry> before, IReadOnlyList<TrayIconEntry> after)
    {
        if (before.Count != after.Count) return false;
        var byKey = new Dictionary<string, TrayIconEntry>(StringComparer.Ordinal);
        foreach (var icon in before)
            if (!byKey.TryAdd(Key(icon), icon)) return false;
        foreach (var icon in after)
        {
            if (!byKey.TryGetValue(Key(icon), out var previous)
                || previous.Bounds != icon.Bounds || previous.Name != icon.Name
                || previous.AutomationId != icon.AutomationId || previous.ClassName != icon.ClassName)
                return false;
        }
        return true;
    }

    /// <summary>枚举托盘图标。includeOverflow 会真的点开溢出浮层（会短暂抢焦点），读完立即关掉。</summary>
    /// <param name="onOverflow">浮层关掉之前回调一次，抓隐藏图标的位图必须在这个窗口里做。</param>
    public static IReadOnlyList<TrayIconEntry> Capture(
        bool includeOverflow = false,
        bool includeSystemChrome = false,
        int overflowTimeoutMs = 1500,
        Action<IReadOnlyList<TrayIconEntry>>? onOverflow = null)
    {
        var trayWindow = NativeMethods.FindWindow(TrayWindowClass, null);
        if (trayWindow == IntPtr.Zero) return Array.Empty<TrayIconEntry>();

        IUIAutomation automation;
        try
        {
            automation = (IUIAutomation)new CUIAutomationClass();
        }
        catch (COMException)
        {
            return Array.Empty<TrayIconEntry>();
        }

        IUIAutomationElement? root;
        try
        {
            // 只能从 Shell_TrayWnd 取：Win11 的 TrayNotifyWnd 只是承载 XAML 岛的壳窗口，
            // 从它 ElementFromHandle 出发拿不到任何托盘按钮（实测子树为空）。
            root = automation.ElementFromHandle(trayWindow);
        }
        catch (COMException)
        {
            return Array.Empty<TrayIconEntry>();
        }
        if (root is null) return Array.Empty<TrayIconEntry>();

        var icons = new List<TrayIconEntry>();
        icons.AddRange(ReadIcons(automation, root, TrayIconZone.Visible));
        if (includeSystemChrome) icons.AddRange(ReadSystemChrome(automation, root));

        if (includeOverflow)
        {
            var overflowWindow = OpenOverflow(automation, root, overflowTimeoutMs, out var openedHere);
            if (overflowWindow != IntPtr.Zero)
            {
                try
                {
                    var overflowRoot = automation.ElementFromHandle(overflowWindow);
                    if (overflowRoot is not null)
                    {
                        var overflowIcons = ReadIcons(automation, overflowRoot, TrayIconZone.Overflow).ToArray();
                        icons.AddRange(overflowIcons);
                        onOverflow?.Invoke(overflowIcons);
                    }
                }
                catch (COMException)
                {
                    // 浮层刚好被关掉时不值得让整个枚举失败。
                }
                finally
                {
                    if (openedHere) CloseOverflow(overflowWindow);
                }
            }
        }

        return icons;
    }

    /// <summary>左键点击：先走 UIA Invoke，不支持时退回物理点击。会改变前台窗口，只在用户明确操作时调用。</summary>
    public static bool Invoke(TrayIconEntry entry) => ActivateVerified(entry, false, Guid.Empty);

    /// <summary>右键菜单：托盘图标没有 UIA 右键模式，只能把光标挪过去点一下。</summary>
    public static bool ShowContextMenu(TrayIconEntry entry) => ActivateVerified(entry, true, Guid.Empty);

    /// <summary>
    /// 对隐藏图标执行一次点击，只接受唯一、非空名称；浮层中同名图标不会按枚举顺序选择。
    /// </summary>
    public static bool ActivateHidden(string name, bool rightButton) => ActivateHidden(
        new TrayIconEntry { Name = name, Zone = TrayIconZone.Overflow }, rightButton);

    private static bool ActivateHidden(TrayIconEntry entry, bool rightButton, CancellationToken cancellation = default,
        Action? onTargetMissing = null)
    {
        var stamp = TrayEventLog.Stamp();
        var trayWindow = NativeMethods.FindWindow(TrayWindowClass, null);
        if (trayWindow == IntPtr.Zero) return false;

        IUIAutomation automation;
        try
        {
            automation = (IUIAutomation)new CUIAutomationClass();
        }
        catch (COMException)
        {
            return false;
        }

        IUIAutomationElement? root;
        try
        {
            root = automation.ElementFromHandle(trayWindow);
        }
        catch (COMException)
        {
            return false;
        }
        if (root is null) return false;

        var window = OpenOverflow(automation, root, 1500, out var openedHere, cancellation);
        if (window == IntPtr.Zero) return false;

        var handled = false;
        try
        {
            if (cancellation.IsCancellationRequested) return false;
            var overflowRoot = automation.ElementFromHandle(window);
            if (overflowRoot is null) return false;
            if (!TryReadIcons(automation, overflowRoot, TrayIconZone.Overflow, out var entries)) return false;
            var target = FindUnique(entry, entries);
            if (target is null)
            {
                if (!cancellation.IsCancellationRequested && NativeMethods.IsWindowVisible(window)) onTargetMissing?.Invoke();
                return false;
            }

            if (rightButton)
            {
                // 右键会拉出上下文菜单接管这块区域，别再去按 Esc 关浮层（那会把菜单也关掉）。
                handled = ClickCurrent(target, true, cancellation);
            }
            else
            {
                handled = InvokeEntry(target, cancellation);
            }
        }
        catch (COMException)
        {
            handled = false;
        }
        finally
        {
            if (openedHere && (!handled || !rightButton)) CloseOverflow(window);
        }

        TrayEventLog.Event("click.hidden", TrayEventLog.Elapsed(stamp),
            $"ok={handled} kind={(rightButton ? "right" : "left")} name={entry.Name}");
        return handled;
    }

    /// <summary>UIA Invoke，失败时退回对给定区域（必须是刚读到的实时坐标）的物理点击。</summary>
    private static bool InvokeEntry(TrayIconEntry entry, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return false;
        if (entry.Element is not null)
        {
            try
            {
                var pattern = entry.Element.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) as IUIAutomationInvokePattern;
                if (pattern is not null)
                {
                    if (cancellation.IsCancellationRequested) return false;
                    pattern.Invoke();
                    return true;
                }
            }
            catch (COMException)
            {
                // 元素已经失效，不能退回之前记录的位置。
                return false;
            }
        }
        return ClickCurrent(entry, false, cancellation);
    }

    internal static bool ActivateVerified(TrayIconEntry entry, bool rightButton, Guid iconId,
        CancellationToken cancellation = default, Action? onHiddenTargetMissing = null)
    {
        if (cancellation.IsCancellationRequested) return false;
        if (entry.Zone == TrayIconZone.Overflow) return ActivateHidden(entry, rightButton, cancellation, onHiddenTargetMissing);
        var stamp = TrayEventLog.Stamp();
        var target = iconId == Guid.Empty ? FindCurrentVisible(entry) : FindByGuid(entry, iconId);
        var ok = target is not null && (rightButton ? ClickCurrent(target, true, cancellation) : InvokeEntry(target, cancellation));
        TrayEventLog.Event(rightButton ? "click.right" : "click.left", TrayEventLog.Elapsed(stamp), $"ok={ok} via=verified name={entry.Name}");
        return ok;
    }

    private static TrayIconEntry? FindByGuid(TrayIconEntry entry, Guid iconId)
    {
        // 先前通过 GUID 确认过的图标必须仍然指向当前托盘按钮。位置变化后等待下一次刷新。
        if (!TryGetTrayRoot(out var automation, out var root)
            || !TryReadIcons(automation!, root!, TrayIconZone.Visible, out var visible)
            || TrayAppIconResolver.GetIconCenter(iconId) is not { } center) return null;
        var matches = visible.Where(icon => icon.Bounds.Contains(center)).Take(2).ToArray();
        if (matches.Length != 1 || !entry.Bounds.Contains(center)) return null;
        var target = matches[0];
        return entry.RuntimeIdentity.Length == 0 || entry.RuntimeIdentity == target.RuntimeIdentity ? target : null;
    }

    private static TrayIconEntry? FindCurrentVisible(TrayIconEntry entry)
    {
        if (!TryGetTrayRoot(out var automation, out var root)) return null;
        try
        {
            IReadOnlyList<TrayIconEntry>? entries = entry.Zone == TrayIconZone.SystemChrome
                ? ReadSystemChrome(automation!, root!).ToArray()
                : TryReadIcons(automation!, root!, TrayIconZone.Visible, out var visible) ? visible : null;
            return entries is null ? null : FindUnique(entry, entries);
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static TrayIconEntry? FindUnique(TrayIconEntry entry, IReadOnlyList<TrayIconEntry> entries)
    {
        if (entry.RuntimeIdentity.Length > 0)
        {
            var sameRuntime = entries.Where(candidate => candidate.RuntimeIdentity == entry.RuntimeIdentity).Take(2).ToArray();
            // UIA 运行时 ID 可在元素销毁后重用，不能单独作为应用身份。
            if (sameRuntime.Length == 1)
                return !string.IsNullOrWhiteSpace(entry.Name) && SameIdentity(entry, sameRuntime[0]) ? sameRuntime[0] : null;
            if (sameRuntime.Length > 1 || entry.Zone != TrayIconZone.Overflow) return null;
        }
        // 浮层重开可能创建新元素，只有非空且唯一的完整名称可以安全降级。
        if (string.IsNullOrWhiteSpace(entry.Name)) return null;
        var named = entries.Where(candidate => candidate.Name == entry.Name
            && candidate.AutomationId == entry.AutomationId && candidate.ClassName == entry.ClassName).Take(2).ToArray();
        // 兼容只传名称的公开 ActivateHidden API。
        if (entry.AutomationId.Length == 0 && entry.ClassName.Length == 0)
            named = entries.Where(candidate => candidate.Name == entry.Name).Take(2).ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    private static bool SameIdentity(TrayIconEntry previous, TrayIconEntry current) =>
        previous.Zone == current.Zone && previous.Name == current.Name
        && previous.AutomationId == current.AutomationId && previous.ClassName == current.ClassName
        && (previous.RuntimeIdentity.Length == 0 || previous.RuntimeIdentity == current.RuntimeIdentity);

    /// <summary>物理点击前重新读取该元素，确认仍可见且宿主窗口没有变化。</summary>
    private static bool ClickCurrent(TrayIconEntry entry, bool rightButton, CancellationToken cancellation)
    {
        if (entry.Element is null || cancellation.IsCancellationRequested) return false;
        try
        {
            if (entry.Element.CurrentIsOffscreen != 0) return false;
            var current = Describe(entry.Element, entry.Zone);
            if (current is null || !SameIdentity(entry, current)) return false;
            var host = entry.Zone == TrayIconZone.Overflow ? VisibleOverflowWindow()
                : NativeMethods.FindWindow(TrayWindowClass, null);
            if (host == IntPtr.Zero || !NativeMethods.IsWindowVisible(host)
                || !NativeMethods.GetWindowRect(host, out var hostBounds)) return false;
            var center = new Point(current.Bounds.Left + current.Bounds.Width / 2, current.Bounds.Top + current.Bounds.Height / 2);
            if (!Rectangle.FromLTRB(hostBounds.Left, hostBounds.Top, hostBounds.Right, hostBounds.Bottom).Contains(center)) return false;
            return ClickCenter(current.Bounds, rightButton, host, cancellation);
        }
        catch (COMException)
        {
            return false;
        }
    }

    /// <summary>把光标挪到指定区域中心点一下，结束后尽量把光标放回原处。</summary>
    public static bool ClickCenter(Rectangle target, bool rightButton)
        => ClickCenter(target, rightButton, IntPtr.Zero);

    private static bool ClickCenter(Rectangle target, bool rightButton, IntPtr expectedHost, CancellationToken cancellation = default)
    {
        if (target.Width <= 0 || target.Height <= 0 || cancellation.IsCancellationRequested) return false;
        const uint leftDown = 0x0002, leftUp = 0x0004, rightDown = 0x0008, rightUp = 0x0010;
        var hadCursor = NativeMethods.GetCursorPos(out var previous);
        var x = target.Left + target.Width / 2;
        var y = target.Top + target.Height / 2;
        if (!Pointer.SetCursorPos(x, y)) return false;
        Thread.Sleep(15);
        if (expectedHost != IntPtr.Zero)
        {
            if (!NativeMethods.GetCursorPos(out var current) || current.X != x || current.Y != y) return false;
            var underPointer = Pointer.WindowFromPoint(current);
            if (underPointer == IntPtr.Zero || Pointer.GetAncestor(underPointer, 2) != expectedHost
                || cancellation.IsCancellationRequested)
            {
                if (hadCursor) Pointer.SetCursorPos(previous.X, previous.Y);
                return false;
            }
        }
        var down = rightButton ? rightDown : leftDown;
        var up = rightButton ? rightUp : leftUp;
        Pointer.mouse_event(down, 0, 0, 0, IntPtr.Zero);
        Thread.Sleep(15);
        Pointer.mouse_event(up, 0, 0, 0, IntPtr.Zero);
        if (hadCursor && NativeMethods.GetCursorPos(out var after) && after.X == x && after.Y == y)
            Pointer.SetCursorPos(previous.X, previous.Y);
        return true;
    }

    private static IEnumerable<TrayIconEntry> ReadIcons(IUIAutomation automation, IUIAutomationElement root, TrayIconZone zone)
        => TryReadIcons(automation, root, zone, out var icons) ? icons : Array.Empty<TrayIconEntry>();

    private static bool TryReadIcons(IUIAutomation automation, IUIAutomationElement root, TrayIconZone zone,
        out IReadOnlyList<TrayIconEntry> icons)
    {
        icons = Array.Empty<TrayIconEntry>();
        try
        {
            var condition = automation.CreatePropertyCondition(UIA_PropertyIds.UIA_AutomationIdPropertyId, IconAutomationId);
            IUIAutomationElementArray? found = null;
            var cachedProperties = false;
            try
            {
                var request = automation.CreateCacheRequest();
                request.TreeScope = TreeScope.TreeScope_Element;
                request.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full; // 保留实时 GetRuntimeId。
                request.AddProperty(UIA_PropertyIds.UIA_IsOffscreenPropertyId);
                request.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);
                request.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
                request.AddProperty(UIA_PropertyIds.UIA_AutomationIdPropertyId);
                request.AddProperty(UIA_PropertyIds.UIA_ClassNamePropertyId);
                request.AddProperty(UIA_PropertyIds.UIA_ProcessIdPropertyId);
                found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, condition, request);
                cachedProperties = found is not null;
            }
            catch (COMException)
            {
                // 部分 UIA Provider 不接受缓存请求时，退回原来的实时读取路径。
            }
            found ??= root.FindAll(TreeScope.TreeScope_Descendants, condition);
            if (found is null) return false;
            var count = found.Length;
            var entries = new List<TrayIconEntry>(count);
            for (var index = 0; index < count; index++)
            {
                var element = found.GetElement(index);
                if (element is null) return false;
                // UIA 树可以保留已移出可见区的按钮，不能让它阻止其余有效图标更新。
                if (cachedProperties ? element.CachedIsOffscreen != 0 : element.CurrentIsOffscreen != 0) continue;
                var entry = cachedProperties ? DescribeCached(element, zone) : Describe(element, zone);
                // 子树正在重排时不能提交只读到一部分的结果。
                if (entry is null) return false;
                entries.Add(entry);
            }
            // 全组都不可见通常发生在任务栏收起或切换桌面期间，不是确认图标为空。
            if (count > 0 && entries.Count == 0) return false;
            var repeated = entries.Where(entry => entry.RuntimeIdentity.Length > 0)
                .GroupBy(entry => entry.RuntimeIdentity, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            icons = entries.Select(entry => repeated.Contains(entry.RuntimeIdentity)
                ? entry.Snapshot(keepElement: true, runtimeIdentity: "") : entry).ToArray();
            return true;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private static IEnumerable<TrayIconEntry> ReadSystemChrome(IUIAutomation automation, IUIAutomationElement root)
    {
        var results = new List<TrayIconEntry>();
        IUIAutomationCondition? condition = null;
        try
        {
            condition = automation.CreatePropertyCondition(UIA_PropertyIds.UIA_AutomationIdPropertyId, ChromeAutomationId);
        }
        catch (COMException)
        {
            return Array.Empty<TrayIconEntry>();
        }

        IUIAutomationElementArray? found;
        try
        {
            found = root.FindAll(TreeScope.TreeScope_Descendants, condition);
        }
        catch (COMException)
        {
            return Array.Empty<TrayIconEntry>();
        }
        if (found is null) return Array.Empty<TrayIconEntry>();

        int count;
        try
        {
            count = found.Length;
        }
        catch (COMException)
        {
            return Array.Empty<TrayIconEntry>();
        }

        for (var index = 0; index < count; index++)
        {
            try
            {
                var element = found.GetElement(index);
                if (element is null || element.CurrentIsOffscreen != 0) continue;
                if (Describe(element, TrayIconZone.SystemChrome) is { } entry) results.Add(entry);
            }
            catch (COMException)
            {
                // 跳过已在销毁的元素。
            }
        }

        return results;
    }

    private static TrayIconEntry? Describe(IUIAutomationElement element, TrayIconZone zone)
    {
        try
        {
            var bounds = ToRectangle(element.CurrentBoundingRectangle);
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            var name = (element.CurrentName ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            return new TrayIconEntry
            {
                Name = name,
                Zone = zone,
                Bounds = bounds,
                AutomationId = element.CurrentAutomationId ?? string.Empty,
                ClassName = element.CurrentClassName ?? string.Empty,
                Element = element,
                RuntimeIdentity = ReadRuntimeIdentity(element),
            };
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static TrayIconEntry? DescribeCached(IUIAutomationElement element, TrayIconZone zone)
    {
        try
        {
            var bounds = ToRectangle(element.CachedBoundingRectangle);
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            var name = (element.CachedName ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            return new TrayIconEntry
            {
                Name = name,
                Zone = zone,
                Bounds = bounds,
                AutomationId = element.CachedAutomationId ?? string.Empty,
                ClassName = element.CachedClassName ?? string.Empty,
                Element = element,
                RuntimeIdentity = ReadRuntimeIdentity(element, element.CachedProcessId),
            };
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static string ReadRuntimeIdentity(IUIAutomationElement element)
    {
        try
        {
            var runtime = element.GetRuntimeId();
            return runtime is { Length: > 0 } ? $"{element.CurrentProcessId}|{string.Join(",", runtime)}" : "";
        }
        catch (COMException)
        {
            return "";
        }
    }

    private static string ReadRuntimeIdentity(IUIAutomationElement element, int processId)
    {
        try
        {
            var runtime = element.GetRuntimeId();
            return runtime is { Length: > 0 } ? $"{processId}|{string.Join(",", runtime)}" : "";
        }
        catch (COMException)
        {
            return "";
        }
    }

    private static IUIAutomationElement? FindOverflowToggle(IUIAutomation automation, IUIAutomationElement root)
    {
        IUIAutomationCondition condition;
        try
        {
            condition = automation.CreatePropertyCondition(UIA_PropertyIds.UIA_AutomationIdPropertyId, ChromeAutomationId);
        }
        catch (COMException)
        {
            return null;
        }

        IUIAutomationElementArray? found;
        try
        {
            found = root.FindAll(TreeScope.TreeScope_Descendants, condition);
        }
        catch (COMException)
        {
            return null;
        }
        if (found is null) return null;

        IUIAutomationElement? toggle = null;
        int count;
        try
        {
            count = found.Length;
        }
        catch (COMException)
        {
            return null;
        }
        for (var index = 0; index < count; index++)
        {
            try
            {
                var element = found.GetElement(index);
                if (element.CurrentClassName != "SystemTray.NormalButton" || element.CurrentIsOffscreen != 0
                    || !IsOverflowToggleName(element.CurrentName ?? "")) continue;
                var bounds = ToRectangle(element.CurrentBoundingRectangle);
                if (bounds.Width <= 0 || bounds.Height <= 0) continue;
                if (toggle is not null) return null;
                toggle = element;
            }
            catch (COMException)
            {
                // 继续找下一个。
            }
        }
        return toggle;
    }

    private static IntPtr OpenOverflow(IUIAutomation automation, IUIAutomationElement root, int timeoutMs,
        out bool openedHere, CancellationToken cancellation = default)
    {
        openedHere = false;
        if (cancellation.IsCancellationRequested) return IntPtr.Zero;
        var existing = VisibleOverflowWindow();
        if (existing != IntPtr.Zero) return existing;
        LastOverflowError = null;
        OverflowOpenPath = null;
        var toggle = FindOverflowToggle(automation, root);
        if (toggle is null)
        {
            LastOverflowError = "托盘里找不到展开箭头";
            return IntPtr.Zero;
        }

        // 先试 UIA Invoke；XAML 版托盘的按钮在部分 build 上对 Invoke 不响应，退回物理点击。
        try
        {
            var pattern = toggle.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) as IUIAutomationInvokePattern;
            if (pattern is not null)
            {
                existing = VisibleOverflowWindow();
                if (existing != IntPtr.Zero || cancellation.IsCancellationRequested) return existing;
                pattern.Invoke();
                openedHere = true;
            }
        }
        catch (COMException ex)
        {
            LastOverflowError = "invoke 抛异常：" + ex.Message;
        }

        var window = openedHere ? WaitForOverflow(600) : VisibleOverflowWindow();
        if (window != IntPtr.Zero)
        {
            if (openedHere) OverflowOpenPath = "invoke";
            return window;
        }

        var toggleEntry = Describe(toggle, TrayIconZone.SystemChrome);
        existing = VisibleOverflowWindow();
        if (existing != IntPtr.Zero || cancellation.IsCancellationRequested) return existing;
        if (toggleEntry?.IsOverflowToggle != true || !ClickCurrent(toggleEntry, false, cancellation))
        {
            LastOverflowError = "点击展开箭头失败";
            return IntPtr.Zero;
        }

        openedHere = true;
        window = WaitForOverflow(timeoutMs);
        OverflowOpenPath = window != IntPtr.Zero ? "click" : null;
        if (window == IntPtr.Zero) LastOverflowError ??= "浮层没有出现";
        return window;
    }

    private static IntPtr WaitForOverflow(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(120, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            var window = NativeMethods.FindWindow(OverflowWindowClass, null);
            if (window != IntPtr.Zero && NativeMethods.IsWindowVisible(window))
            {
                // 浮层有展开动画，立刻读会拿到被裁到 8px 高的按钮矩形。
                Thread.Sleep(220);
                return window;
            }
            Thread.Sleep(40);
        }
        return IntPtr.Zero;
    }

    private static void CloseOverflow(IntPtr expectedWindow)
    {
        var window = NativeMethods.FindWindow(OverflowWindowClass, null);
        if (window == IntPtr.Zero || window != expectedWindow || !NativeMethods.IsWindowVisible(window)) return;
        // 先关闭刚打开的系统浮层，避免向用户已切换到的窗口发送全局 Escape。
        if (TryGetTrayRoot(out var automation, out var root))
        {
            try
            {
                var toggle = FindOverflowToggle(automation!, root!);
                var pattern = toggle?.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) as IUIAutomationInvokePattern;
                if (pattern is not null && NativeMethods.IsWindowVisible(expectedWindow))
                {
                    pattern.Invoke();
                    Thread.Sleep(80);
                }
            }
            catch (COMException)
            {
                // 浮层仍是前台窗口时才允许以下键盘降级。
            }
        }
        for (var attempt = 0; attempt < 3 && NativeMethods.IsWindowVisible(window); attempt++)
        {
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground != window && Pointer.GetAncestor(foreground, 2) != window) return;
            Pointer.keybd_event(0x1B, 0, 0, IntPtr.Zero);
            Pointer.keybd_event(0x1B, 0, 2, IntPtr.Zero);
            Thread.Sleep(80);
        }
    }

    private static Rectangle ToRectangle(tagRECT rect) => Rectangle.FromLTRB(rect.left, rect.top, rect.right, rect.bottom);

    /// <summary>
    /// 优先使用本次 Explorer 生命周期内的 UIA 运行时身份，无可靠身份时按区域和位置匹配。
    /// 提示文字会实时变化，不用于集合键；点击仍会重新核对目标身份。
    /// </summary>
    public static string Key(TrayIconEntry icon) =>
        icon.RuntimeIdentity.Length > 0 ? $"{(int)icon.Zone}|rid|{icon.RuntimeIdentity}"
            : $"{(int)icon.Zone}|{icon.Bounds.Left}|{icon.Bounds.Top}";

    private static class Pointer
    {
        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(NativeMethods.POINT point);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extraInfo);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, IntPtr extraInfo);
    }
}
