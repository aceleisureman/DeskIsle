using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DesktopOrganizer.Core;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static async Task VerifyTaskbarEmbedding(string output)
    {
        var host = new Window
        {
            Width = 500, Height = 160, Left = -19000, Top = -19000,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, Topmost = false
        };
        var button = new HotZoneWindow { Left = -18500, Top = -19000, ShowActivated = false, Topmost = false };
        ExperimentalTaskbarEmbedder? embedder = null;
        HwndSource? source = null;
        var countPositionMessages = false;
        var positionMessages = 0;
        var disturbRestore = false;
        IntPtr Observe(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x0046 /* WM_WINDOWPOSCHANGING */)
            {
                if (countPositionMessages) positionMessages++;
                if (disturbRestore)
                {
                    var position = Marshal.PtrToStructure<EmbeddingWindowPos>(lParam);
                    if ((position.Flags & NativeMethods.SWP_NOMOVE) == 0)
                    {
                        position.X += 7;
                        Marshal.StructureToPtr(position, lParam, false);
                    }
                }
            }
            return IntPtr.Zero;
        }
        try
        {
            host.Show();
            button.Show();
            await Drain();
            var hostHwnd = new WindowInteropHelper(host).Handle;
            var hwnd = new WindowInteropHelper(button).Handle;
            source = HwndSource.FromHwnd(hwnd)!;
            source.AddHook(Observe);
            NativeMethods.GetWindowRect(hostHwnd, out var hostRect);
            var target = new ScreenRect(hostRect.Left + 24, hostRect.Top + 24, hostRect.Left + 88, hostRect.Top + 72);
            button.MoveTo(target);
            var originalParent = NativeMethods.GetParent(hwnd);
            var originalStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
            var originalExStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.GetWindowRect(hwnd, out var originalRect);
            embedder = new ExperimentalTaskbarEmbedder(() => (hostHwnd, "fixture"));
            Check(embedder.TryAttach(button) && embedder.IsAttached && embedder.IsButtonAlive,
                "Native embedding captures a live host/entry identity and establishes the expected parent");
            Check(NativeMethods.GetParent(hwnd) == hostHwnd
                && (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & NativeMethods.WS_CHILD) != 0
                && (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & NativeMethods.WS_POPUP) == 0,
                "Native embedding explicitly applies child style and clears popup style");
            Check(embedder.TryMoveInHost(target) && EmbeddingRect(hwnd) == target,
                "MapWindowPoints places the embedded entry at exact negative screen coordinates");
            Check(embedder.TryAttach(button) && embedder.IsAttached, "Attaching the same live entry is idempotent");
            countPositionMessages = true;
            positionMessages = 0;
            Check(embedder.TryMoveInHost(target) && positionMessages == 0,
                "An unchanged visible entry skips SetWindowPos and its position-change messages");
            countPositionMessages = false;
            var outside = target with { Right = target.Left + 10000 };
            Check(!embedder.TryMoveInHost(outside) && EmbeddingRect(hwnd) == target,
                "An out-of-client target fails without moving the embedded entry");
            Check(!embedder.TryMoveInHost(target with { Right = target.Left }) && EmbeddingRect(hwnd) == target,
                "An empty target fails without modifying the native window");
            var processField = typeof(ExperimentalTaskbarEmbedder).GetField("_hostProcessId", PrivateInstance)!;
            var process = (uint)processField.GetValue(embedder)!;
            processField.SetValue(embedder, process + 1);
            Check(!embedder.IsAttached && !embedder.TryMoveInHost(target with { Left = target.Left + 2 })
                && EmbeddingRect(hwnd) == target, "Host identity mismatch prevents writes to a reused or replaced handle");
            processField.SetValue(embedder, process);
            var threadField = typeof(ExperimentalTaskbarEmbedder).GetField("_buttonThreadId", PrivateInstance)!;
            var thread = (uint)threadField.GetValue(embedder)!;
            threadField.SetValue(embedder, thread + 1);
            Check(!embedder.IsButtonAlive && !embedder.IsAttached,
                "Entry thread identity mismatch marks the original native window as unavailable");
            threadField.SetValue(embedder, thread);
            embedder.Detach();
            Check(!embedder.IsAttached && !embedder.HasPendingRestore && NativeMethods.GetParent(hwnd) == originalParent
                && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) == originalStyle
                && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) == originalExStyle
                && EmbeddingRect(hwnd) == new ScreenRect(originalRect.Left, originalRect.Top, originalRect.Right, originalRect.Bottom),
                "Detach restores exact parent, style, extended style and original screen rectangle");

            Check(embedder.TryAttach(button) && embedder.TryMoveInHost(target), "Restored entry can attach again");
            disturbRestore = true;
            embedder.Detach();
            Check(!embedder.IsAttached && embedder.HasPendingRestore && !string.IsNullOrWhiteSpace(embedder.LastError),
                "A native position-change fault retains the original restoration snapshot and reports the pending restore");
            disturbRestore = false;
            embedder.Detach();
            Check(!embedder.HasPendingRestore && NativeMethods.GetParent(hwnd) == originalParent
                && EmbeddingRect(hwnd) == new ScreenRect(originalRect.Left, originalRect.Top, originalRect.Right, originalRect.Bottom),
                "Retrying detach after a transient native fault completes the exact original restoration");

            var invalid = new ExperimentalTaskbarEmbedder(() => (new IntPtr(0x12345), "invalid"));
            Check(!invalid.TryAttach(button) && !invalid.HasPendingRestore
                && NativeMethods.GetParent(hwnd) == originalParent
                && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) == originalStyle,
                "A missing native host leaves the entry's original parent and style untouched");
            var composition = new ExperimentalTaskbarEmbedder(() => (IntPtr.Zero, "composition-bridge"));
            Check(!composition.TryAttach(button) && composition.RequiresEnvironmentChange
                && composition.HostKind == "composition-bridge" && NativeMethods.GetParent(hwnd) == originalParent,
                "A composition bridge remains a structured compatibility fallback without reparenting");

            // 只修改独立测试宿主的镜像样式；原生矩形必须仍与屏幕坐标一致。
            var hostExStyle = NativeMethods.GetWindowLong(hostHwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(hostHwnd, NativeMethods.GWL_EXSTYLE, hostExStyle | 0x00400000 /* WS_EX_LAYOUTRTL */);
            NativeMethods.SetWindowPos(hostHwnd, IntPtr.Zero, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
            Check(embedder.TryAttach(button) && embedder.TryMoveInHost(target) && EmbeddingRect(hwnd) == target,
                "RECT mapping preserves exact screen placement inside a mirrored RTL host");
            embedder.Detach();
            NativeMethods.SetWindowLong(hostHwnd, NativeMethods.GWL_EXSTYLE, hostExStyle);
            NativeMethods.SetWindowPos(hostHwnd, IntPtr.Zero, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);

            var dpiHost = IntPtr.Zero;
            var ready = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            Exception? dpiError = null;
            var dpiThread = new Thread(() =>
            {
                IntPtr previous = IntPtr.Zero;
                try
                {
                    previous = EmbeddingSetThreadDpiAwarenessContext(new IntPtr(-1 /* UNAWARE */));
                    if (previous == IntPtr.Zero) throw new InvalidOperationException("SetThreadDpiAwarenessContext fixture failed");
                    dpiHost = EmbeddingCreateWindowEx(0, "STATIC", "DPI fixture", unchecked((uint)NativeMethods.WS_POPUP),
                        -23000, -23000, 400, 100, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (dpiHost == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx DPI fixture failed");
                    EmbeddingSetThreadDpiAwarenessContext(previous);
                    previous = IntPtr.Zero;
                    ready.Set();
                    release.Wait();
                }
                catch (Exception ex) { dpiError = ex; ready.Set(); }
                finally
                {
                    if (dpiHost != IntPtr.Zero) EmbeddingDestroyWindow(dpiHost);
                    if (previous != IntPtr.Zero) EmbeddingSetThreadDpiAwarenessContext(previous);
                }
            }) { IsBackground = true, Name = "Taskbar DPI fixture" };
            dpiThread.SetApartmentState(ApartmentState.STA);
            dpiThread.Start();
            try
            {
                Check(ready.Wait(TimeSpan.FromSeconds(5)) && dpiError is null && dpiHost != IntPtr.Zero,
                    "A separate native host is created under thread-local DPI awareness without changing process DPI");
                var dpiGuard = new ExperimentalTaskbarEmbedder(() => (dpiHost, "dpi-fixture"));
                Check(!dpiGuard.TryAttach(button) && dpiGuard.RequiresEnvironmentChange
                    && !dpiGuard.HasPendingRestore && NativeMethods.GetParent(hwnd) == originalParent
                    && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) == originalStyle
                    && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) == originalExStyle,
                    "Mismatched native DPI awareness falls back before changing the entry parent or styles");
            }
            finally
            {
                release.Set();
                Check(dpiThread.Join(TimeSpan.FromSeconds(5)), "The DPI fixture destroys its native window and exits its owner thread");
                ready.Dispose();
                release.Dispose();
            }

            Check(embedder.TryAttach(button), "Native entry attaches before testing host destruction");
            source.RemoveHook(Observe);
            source = null;
            host.Close();
            await Drain();
            Check(!embedder.IsAttached, "Native embedding detects host destruction without restarting Explorer");
            embedder.Detach();
            Check(!embedder.HasPendingRestore, "Host/entry destruction clears obsolete state without writing another window");
            WriteJson(Path.Combine(output, "native-embedding-summary.json"), new
            {
                NegativeCoordinates = true, RtlCoordinates = true, DuplicateMovesSuppressed = true,
                IdentityGuard = true, DpiMismatchPreserved = true, RestoreRetried = true,
                ProcessDpiChanged = false, ExplorerModified = false
            });
        }
        finally
        {
            disturbRestore = false;
            if (source is not null) source.RemoveHook(Observe);
            embedder?.Detach();
            try { button.Close(); } catch (InvalidOperationException) { }
            try { host.Close(); } catch (InvalidOperationException) { }
        }
    }

    private static ScreenRect EmbeddingRect(IntPtr hwnd)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var rect)) throw new InvalidOperationException("GetWindowRect fixture failed");
        return new ScreenRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EmbeddingWindowPos
    {
        public IntPtr Hwnd, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "SetThreadDpiAwarenessContext", SetLastError = true)]
    private static extern IntPtr EmbeddingSetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EmbeddingCreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmbeddingDestroyWindow(IntPtr hwnd);
}
