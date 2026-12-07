using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using DesktopOrganizer.Core;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    [DllImport("user32.dll")]
    private static extern void NotifyWinEvent(uint eventType, IntPtr hwnd, int idObject, int idChild);

    private static int EmitWinEvent(string[] args)
    {
        var eventType = uint.Parse(args[1], CultureInfo.InvariantCulture);
        var hwnd = new IntPtr(long.Parse(args[2], CultureInfo.InvariantCulture));
        var idObject = int.Parse(args[3], CultureInfo.InvariantCulture);
        var count = int.Parse(args[4], CultureInfo.InvariantCulture);
        File.WriteAllText(args[5], Environment.TickCount64.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < count; i++) NotifyWinEvent(eventType, hwnd, idObject, 0);
        return 0;
    }

    private static Process StartEventEmitter(uint eventType, IntPtr hwnd, int idObject, int count, string marker)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DesktopOrganizer.WindowsChecks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "--emit-win-event", eventType.ToString(CultureInfo.InvariantCulture),
                     hwnd.ToInt64().ToString(CultureInfo.InvariantCulture), idObject.ToString(CultureInfo.InvariantCulture),
                     count.ToString(CultureInfo.InvariantCulture), marker }) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start WinEvent fixture");
    }

    private static async Task VerifyTaskbarHooks(DesktopOrganizer.App application, string output)
    {
        var snapshot = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(-20000, -20048, -17440, -20000),
            StartButton = new ScreenRect(-19109, -20048, -19064, -20000),
            WorkArea = new ScreenRect(-20000, -20000, -17440, -18560),
            Edge = TaskbarEdge.Top, DpiScale = 1, IsVisible = true,
        };
        var panel = new ShellPanelWindow { Left = -22000, Top = -22000, ShowActivated = false, Topmost = false };
        var entry = new HotZoneWindow { Left = -22000, Top = -22000, ShowActivated = false, Topmost = false };
        var appType = typeof(DesktopOrganizer.App);
        var replacements = new Dictionary<string, object?>
        {
            ["_anchor"] = new TaskbarAnchor(), ["_provider"] = new SnapshotProvider(snapshot),
            ["_panel"] = panel, ["_fakeButton"] = entry, ["_settings"] = Settings(),
            ["_usingEmbed"] = false, ["_shellSuppressed"] = false, ["_overlayWatcher"] = null,
        };
        var original = replacements.Keys.ToDictionary(name => name,
            name => appType.GetField(name, PrivateInstance)!.GetValue(application));
        TaskbarEventHook? hook = null;
        var timings = new List<object>();
        try
        {
            entry.Show();
            foreach (var (name, value) in replacements) appType.GetField(name, PrivateInstance)!.SetValue(application, value);
            var refresh = appType.GetMethod("RefreshShellWindows", PrivateInstance)!;
            refresh.Invoke(application, null);
            await Drain();
            var hwnd = new WindowInteropHelper(entry).Handle;
            var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
            Check(taskbar != IntPtr.Zero, "Live taskbar is available for cross-process WinEvent notifications");
            var foreground = NativeMethods.GetForegroundWindow();
            var callbacks = 0;
            string? markerPath = null;
            TaskCompletionSource<long>? received = null;
            hook = new TaskbarEventHook(application.Dispatcher, () =>
            {
                callbacks++;
                refresh.Invoke(application, null);
                if (markerPath is not null && File.Exists(markerPath))
                {
                    try
                    {
                        if (long.TryParse(File.ReadAllText(markerPath), CultureInfo.InvariantCulture, out var sentAt))
                            received?.TrySetResult(Environment.TickCount64 - sentAt);
                    }
                    catch (IOException) { }
                }
            });
            Check(hook.Start() && hook.Start(), "WinEvent hook registration succeeds and repeated Start does not duplicate registrations");
            var cases = new (string Name, uint Event, IntPtr Window, int Object)[]
            {
                ("foreground", NativeMethods.EVENT_SYSTEM_FOREGROUND, taskbar, NativeMethods.OBJID_WINDOW),
                ("taskbar-reorder", NativeMethods.EVENT_OBJECT_REORDER, taskbar, NativeMethods.OBJID_CLIENT),
                ("taskbar-location", NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, taskbar, NativeMethods.OBJID_WINDOW),
                ("taskbar-hide", NativeMethods.EVENT_OBJECT_HIDE, taskbar, NativeMethods.OBJID_WINDOW),
                ("desktop-switch", NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH, taskbar, NativeMethods.OBJID_WINDOW),
                ("taskbar-uncloak", NativeMethods.EVENT_OBJECT_UNCLOAKED, taskbar, NativeMethods.OBJID_WINDOW),
            };
            foreach (var item in cases)
            {
                markerPath = Path.Combine(output, $"hook-{item.Name}-{Guid.NewGuid():N}.sent");
                received = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                WindowChrome.SetVisible(entry, false);
                Check(!NativeMethods.IsWindowVisible(hwnd), $"{item.Name}: fixture entry begins hidden");
                using var emitter = StartEventEmitter(item.Event, item.Window, item.Object, 20, markerPath);
                try
                {
                    var delay = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    await emitter.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    Check(emitter.ExitCode == 0, $"{item.Name}: independent WinEvent emitter exits successfully");
                    Check(delay < 750 && NativeMethods.IsWindowVisible(hwnd),
                        $"{item.Name}: production refresh restores entry without the 1.5s recovery timer ({delay}ms)");
                    timings.Add(new { item.Name, DelayMs = delay });
                }
                finally
                {
                    if (!emitter.HasExited) emitter.Kill(entireProcessTree: true);
                }
                markerPath = null;
                received = null;
                await Drain();
            }
            Check(NativeMethods.GetForegroundWindow() == foreground, "Hook recovery preserves the foreground window");
            Check((NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) != 0,
                "Recovered overlay entry retains its topmost window style");
            var expected = new TaskbarAnchor().Compute(snapshot).HotZone;
            NativeMethods.GetWindowRect(hwnd, out var actual);
            Check(new ScreenRect(actual.Left, actual.Top, actual.Right, actual.Bottom) == expected,
                "Hook recovery retains the exact native entry rectangle");

            var ownCallbacks = 0;
            using (var ownFilter = new TaskbarEventHook(application.Dispatcher, () => ownCallbacks++))
            {
                // 独立检查目标窗口归属过滤，桌面上的真实外部事件仍由上面的注册钩子接收。
                typeof(TaskbarEventHook).GetMethod("OnWinEvent", PrivateInstance)!.Invoke(ownFilter,
                    new object[] { IntPtr.Zero, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, hwnd,
                        NativeMethods.OBJID_WINDOW, 0, 0u, 0u });
                await Drain();
                Check(ownCallbacks == 0, "Own object notifications do not feed window positioning back into the hook");
            }

            received = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            markerPath = Path.Combine(output, $"hook-own-foreground-{Guid.NewGuid():N}.sent");
            File.WriteAllText(markerPath, Environment.TickCount64.ToString(CultureInfo.InvariantCulture));
            WindowChrome.SetVisible(entry, false);
            NotifyWinEvent(NativeMethods.EVENT_SYSTEM_FOREGROUND, hwnd, NativeMethods.OBJID_WINDOW, 0);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(NativeMethods.IsWindowVisible(hwnd), "Foreground events from this process also restore the entry");
            markerPath = null;
            received = null;
            await Task.Delay(100);

            hook.Dispose();
            hook.Dispose();
            Check(!hook.Start(), "Disposed hooks remain stopped and disposal is idempotent");
            var beforeDispose = callbacks;
            WindowChrome.SetVisible(entry, false);
            var disposedMarker = Path.Combine(output, $"hook-disposed-{Guid.NewGuid():N}.sent");
            using (var emitter = StartEventEmitter(NativeMethods.EVENT_SYSTEM_FOREGROUND, taskbar,
                       NativeMethods.OBJID_WINDOW, 20, disposedMarker))
            {
                try { await emitter.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { if (!emitter.HasExited) emitter.Kill(entireProcessTree: true); }
            }
            await Task.Delay(100);
            Check(callbacks == beforeDispose && !NativeMethods.IsWindowVisible(hwnd),
                "Disposed hook receives no callbacks and does not recreate or show the entry");
            WriteJson(Path.Combine(output, "hook-timings.json"), new { RecordedAt = DateTimeOffset.Now, Timings = timings });
        }
        finally
        {
            hook?.Dispose();
            foreach (var (name, value) in original) appType.GetField(name, PrivateInstance)!.SetValue(application, value);
            panel.Close();
            entry.Close();
        }
    }
}
