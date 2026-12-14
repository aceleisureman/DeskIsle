using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DesktopOrganizer.Services;

internal static partial class Program
{
    /// <summary>微信探针专用的 P/Invoke。独立成类，避免和 Program 里其它检查的声明撞签名。</summary>
    private static class WeChatNative
    {
        public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int m);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int m);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);

        public const int SwHide = 0, SwShowNormal = 1, SwMinimize = 6, SwRestore = 9;
    }

    /// <summary>找到微信主窗口（Qt 的无主窗口，类名含 QWindowIcon，标题含「微信」）。</summary>
    private static (IntPtr Handle, bool Visible) FindWeChatMainWindow()
    {
        var found = (IntPtr.Zero, false);
        WeChatNative.EnumWindows((hwnd, _) =>
        {
            var title = new StringBuilder(256);
            WeChatNative.GetWindowTextW(hwnd, title, title.Capacity);
            if (!title.ToString().Contains("微信", StringComparison.Ordinal)) return true;
            var cls = new StringBuilder(128);
            WeChatNative.GetClassNameW(hwnd, cls, cls.Capacity);
            if (!cls.ToString().Contains("QWindowIcon", StringComparison.Ordinal)) return true;
            found = (hwnd, WeChatNative.IsWindowVisible(hwnd));
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 一次性诊断：Dock 托盘条上的微信图标，点击后能否唤起微信主窗口。
    /// 不进常驻回归——它会真的显示/隐藏用户的微信窗口。
    /// </summary>
    private static async Task ProbeWeChatFromDock(string output)
    {
        var icons = TrayIconCatalog.Capture();
        var wechat = icons.FirstOrDefault(icon => icon.Name.Contains("微信", StringComparison.Ordinal));
        Console.WriteLine($"托盘图标共 {icons.Count} 枚；微信条目：{(wechat is null ? "未找到" : wechat.Name)}");
        Check(wechat is not null, "托盘里能定位到微信图标");
        if (wechat is null) return;

        Console.WriteLine($"微信图标区域：{wechat.Glyph.Left},{wechat.Glyph.Top} {wechat.Glyph.Width}x{wechat.Glyph.Height}");

        var before = FindWeChatMainWindow();
        Console.WriteLine($"点击前：主窗口={(before.Handle == IntPtr.Zero ? "未找到" : $"0x{before.Handle.ToInt64():X8}")} 可见={before.Visible}");
        Check(before.Handle != IntPtr.Zero, "能找到微信主窗口句柄（Qt51514QWindowIcon / 微信）");

        // 走 Dock 图标条用的同一条通路：UIA Invoke，失败才退回物理点击。
        var invoked = TrayIconCatalog.Invoke(wechat);
        Console.WriteLine($"TrayIconCatalog.Invoke 返回：{invoked}");
        await Task.Delay(900);
        await Drain();

        var after = FindWeChatMainWindow();
        Console.WriteLine($"点击后：主窗口={(after.Handle == IntPtr.Zero ? "未找到" : $"0x{after.Handle.ToInt64():X8}")} 可见={after.Visible}");

        // 不假设「切换」语义：微信托盘左键是「显示/置前」，窗口已可见时点它不会隐藏。
        // 这里只断言链路本身通了（UIA Invoke 编排成功、窗口句柄始终可达）。
        Check(invoked, "托盘图标能被成功点击（UIA Invoke 或物理点击）");
        Check(after.Handle != IntPtr.Zero, "点击后微信主窗口仍然存在（没有被误关）");
        Check(!before.Visible || after.Visible,
            $"窗口原本可见时点击不会把它弄没（{before.Visible} → {after.Visible}）");

        Console.WriteLine(before.Visible
            ? "说明：窗口点击前就可见，左键为「置前」语义，本次无法验证「隐藏→显示」"
            : "说明：窗口点击前不可见，已由本次点击唤起");

        // 复原：不假设点击语义，只在确实改变了可见性时才补一次点击。
        if (after.Visible != before.Visible)
        {
            TrayIconCatalog.Invoke(wechat);
            await Task.Delay(700);
            await Drain();
        }
        var restored = FindWeChatMainWindow();
        Console.WriteLine($"复原后：可见={restored.Visible}（诊断前为 {before.Visible}）");

        Directory.CreateDirectory(output);
        WriteJson(Path.Combine(output, "wechat-dock-probe.json"), new
        {
            CapturedAt = DateTimeOffset.Now,
            IconName = wechat.Name,
            GlyphRect = new { wechat.Glyph.Left, wechat.Glyph.Top, wechat.Glyph.Width, wechat.Glyph.Height },
            MainWindowFound = before.Handle != IntPtr.Zero,
            VisibleBefore = before.Visible,
            VisibleAfter = after.Visible,
            VisibleRestored = restored.Visible,
            Invoked = invoked,
        });
    }

    /// <summary>
    /// 受控实验：把微信主窗口最小化，再从托盘图标点击，看能不能把它唤回来。
    /// 上一次探针没测到这一段——窗口全程可见，点一下只是置前，什么也证明不了。
    /// 全程可逆：无论成败都会把窗口还原成实验前的状态。
    /// </summary>
    private static async Task VerifyWeChatRestoreFromTray(string output)
    {
        var icons = TrayIconCatalog.Capture();
        var wechat = icons.FirstOrDefault(icon => icon.Name.Contains("微信", StringComparison.Ordinal));
        Check(wechat is not null, "托盘里能定位到微信图标");
        if (wechat is null) return;

        var start = FindWeChatMainWindow();
        Check(start.Handle != IntPtr.Zero, "能找到微信主窗口");
        if (start.Handle == IntPtr.Zero) return;

        var wasVisible = start.Visible;
        var wasMinimized = WeChatNative.IsIconic(start.Handle);
        Console.WriteLine($"实验前：可见={wasVisible} 最小化={wasMinimized}");

        try
        {
            // 制造「不在屏幕上」的状态：能最小化就最小化，否则直接隐藏。
            if (!wasMinimized && wasVisible)
            {
                WeChatNative.ShowWindow(start.Handle, WeChatNative.SwMinimize);
            }
            else
            {
                WeChatNative.ShowWindow(start.Handle, WeChatNative.SwHide);
            }
            await Task.Delay(600);
            await Drain();

            var hidden = FindWeChatMainWindow();
            var hiddenMinimized = WeChatNative.IsIconic(start.Handle);
            Console.WriteLine($"收起后：可见={hidden.Visible} 最小化={hiddenMinimized}");
            Check(!hidden.Visible || hiddenMinimized, "已经把微信主窗口收起（不可见或最小化）");

            // 走 Dock 图标条用的同一条通路。
            var invoked = TrayIconCatalog.Invoke(wechat);
            Console.WriteLine($"点击托盘图标：{invoked}");
            await Task.Delay(1100);
            await Drain();

            var restored = FindWeChatMainWindow();
            var restoredMinimized = WeChatNative.IsIconic(start.Handle);
            Console.WriteLine($"点击后：可见={restored.Visible} 最小化={restoredMinimized}");

            Check(restored.Visible && !restoredMinimized,
                $"点 Dock 上的微信图标把窗口唤回前台（可见={restored.Visible} 最小化={restoredMinimized}）");

            Directory.CreateDirectory(output);
            WriteJson(Path.Combine(output, "wechat-restore.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                WasVisible = wasVisible,
                WasMinimized = wasMinimized,
                RestoredVisible = restored.Visible,
                RestoredMinimized = restoredMinimized,
                Invoked = invoked,
            });
        }
        finally
        {
            // 还原成实验前的样子。
            if (wasMinimized)
                WeChatNative.ShowWindow(start.Handle, WeChatNative.SwMinimize);
            else if (wasVisible)
                WeChatNative.ShowWindow(start.Handle, WeChatNative.SwRestore);
            else
                WeChatNative.ShowWindow(start.Handle, WeChatNative.SwHide);
            await Task.Delay(400);
        }
    }
}
