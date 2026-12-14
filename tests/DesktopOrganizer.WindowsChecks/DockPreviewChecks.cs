using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;
using Button = System.Windows.Controls.Button;
using Point = System.Windows.Point;

internal static partial class Program
{
    /// <summary>
    /// 多窗口预览：一个程序开了多个窗口时，Dock 图标弹出各窗口缩略图，点哪张切到哪个窗口。
    /// 用四个真实顶层窗口跑完整链路：抓图 → 卡片渲染 → 命中测试 → 点击激活 → 关闭单个窗口。
    /// </summary>
    private static async Task VerifyWindowPreview(string output)
    {
        var samples = new List<Window>();
        var dock = new RunningDockWindow();
        try
        {
            var pid = (uint)Environment.ProcessId;
            var icon = AppIconFrames.Normalize(SystemStartAppCatalog.GetIcon(@"C:\Windows\System32\notepad.exe"));

            RunningWindow MakeWindow(string title, Color color)
            {
                var area = SystemParameters.WorkArea;
                var sample = new Window
                {
                    Title = title,
                    Width = 380,
                    Height = 240,
                    // 必须落在虚拟屏幕内：屏幕外的窗口没有 DWM 重定向表面，PrintWindow 只会拿到空白帧。
                    Left = area.Left + 60 + samples.Count * 90,
                    Top = area.Top + 110 + samples.Count * 70,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Background = new SolidColorBrush(color),
                    Content = new TextBlock
                    {
                        Text = title,
                        FontSize = 30,
                        Margin = new Thickness(24),
                        Foreground = Brushes.White,
                    },
                };
                sample.Show();
                samples.Add(sample);
                return new RunningWindow(new RunningWindowId(new WindowInteropHelper(sample).EnsureHandle(), pid), title);
            }

            var first = MakeWindow("窗口一 · 编辑器", Color.FromRgb(0x1C, 0x2B, 0x45));
            var second = MakeWindow("窗口二 · 浏览器", Color.FromRgb(0x2F, 0x4A, 0x2A));
            var third = MakeWindow("窗口三 · 终端", Color.FromRgb(0x4A, 0x24, 0x2A));
            var fourth = MakeWindow("窗口四 · 待关闭", Color.FromRgb(0x35, 0x2E, 0x46));
            // 给 WPF 一点时间把首帧交给 DWM，否则 PrintWindow 可能抓到还没画完的窗口。
            await Task.Delay(400);
            await Drain();

            // —— 第一层：抓图 API 必须返回这个窗口的真实像素 ——
            foreach (var (window, color) in new[]
                     {
                         (first, Color.FromRgb(0x1C, 0x2B, 0x45)),
                         (second, Color.FromRgb(0x2F, 0x4A, 0x2A)),
                     })
            {
                var shot = WindowThumbnailService.Capture(window.Id.Handle).Bitmap;
                Check(shot is not null, $"A real top-level window can be captured ('{window.Title}')");
                if (shot is null) continue;
                Check(shot.PixelWidth > 16 && shot.PixelHeight > 16,
                    $"The capture keeps the window's pixel size ({shot.PixelWidth}x{shot.PixelHeight})");
                Check(shot.IsFrozen, "The captured bitmap is frozen so it can cross threads");
                Check(LumaRange(shot) > 12, "The capture contains real content instead of a blank frame");
                Check(ContainsColor(shot, color, 24),
                    "The capture carries the window's own background colour, not a white placeholder");
            }
            var small = WindowThumbnailService.Capture(first.Id.Handle, maxEdge: 120).Bitmap;
            Check(small is not null && Math.Max(small.PixelWidth, small.PixelHeight) <= 120,
                "Oversized captures are scaled down to the preview size");

            // 抓图缓冲在实现里按尺寸复用：确认拿到的 BitmapSource 不是那块内存的别名，
            // 否则下一次抓图会把已经显示在卡片里的缩略图改掉。
            var keep = WindowThumbnailService.Capture(first.Id.Handle).Bitmap!;
            var before = PixelHash(keep);
            _ = WindowThumbnailService.Capture(second.Id.Handle);
            _ = WindowThumbnailService.Capture(third.Id.Handle);
            Check(PixelHash(keep) == before,
                "A captured bitmap keeps its own pixels after later captures reuse the buffer");

            // —— 第二层：多窗口图标悬停后列出每个窗口的缩略图 ——
            dock.ApplyPalette(light: false, 1.0);
            var group = new RunningDockApp("exe:fixture-editor", "示例编辑器", icon, true,
                new[] { first, second, third, fourth });
            var tile = MakeTile(group);
            var apps = (System.Collections.IList)typeof(RunningDockWindow)
                .GetField("_apps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            apps.Add(tile);

            dock.Show();
            await Drain();
            typeof(RunningDockWindow).GetMethod("PositionDock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, null);
            await Drain();

            var appItems = (ItemsControl)typeof(RunningDockWindow)
                .GetField("AppItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            Button? anchor = null;
            void FindAnchor(DependencyObject node)
            {
                if (node is Button { DataContext: not null } button && ReferenceEquals(button.DataContext, tile))
                    anchor = button;
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    FindAnchor(VisualTreeHelper.GetChild(node, i));
            }
            FindAnchor(appItems);
            Check(anchor is not null, "The application tile is realised in the dock");

            var openPreview = typeof(RunningDockWindow)
                .GetMethod("OpenPreview", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var flyout = (System.Windows.Controls.Primitives.Popup)typeof(RunningDockWindow)
                .GetField("WindowPreviewFlyout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var previews = (ObservableCollection<WindowPreviewItem>)typeof(RunningDockWindow)
                .GetField("_previews", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;

            // 单窗口的组同样弹卡片：悬停就能先看到画面，不必只有多窗口才有资格。
            var single = MakeTile(new RunningDockApp("exe:fixture-single", "单窗口示例", icon, false, new[] { first }));
            if (anchor is not null) openPreview.Invoke(dock, new[] { single, anchor });
            await Drain();
            Check(flyout.IsOpen, "An app with a single window also opens the preview card");
            Check(previews.Count == 1, $"The single-window card lists exactly one window ({previews.Count})");
            ClosePreviewForTest(dock);
            await Drain();
            if (anchor is not null) openPreview.Invoke(dock, new[] { tile, anchor });
            await Drain();
            Check(flyout.IsOpen, "Hovering a multi-window application opens the preview card");
            Check(flyout.VerticalOffset < -40,
                $"The card sits above the dock instead of covering it (offset {flyout.VerticalOffset:F0})");
            Check(previews.Count == 4, $"The card lists all {previews.Count} windows of the application");
            Check(previews.Select(item => item.Title).SequenceEqual(
                    new[] { "窗口一 · 编辑器", "窗口二 · 浏览器", "窗口三 · 终端", "窗口四 · 待关闭" }),
                "Every window keeps its own title in the card: " + string.Join(" | ", previews.Select(i => i.Title)));
            Check(previews[0].IsActive && !previews[1].IsActive,
                "The window list marks the foreground window instead of treating all cards alike");

            // 缩略图异步到达：等它们全部就位，再截图。
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && previews.Any(item => !item.HasThumbnail)) await Task.Delay(80);
            Check(previews.All(item => item.HasThumbnail), "All windows deliver a thumbnail into the preview card");
            var card = (FrameworkElement)flyout.Child;
            card.UpdateLayout();
            CaptureDock(card, Math.Max(120, card.ActualWidth), Math.Max(80, card.ActualHeight),
                Path.Combine(output, "dock-window-preview.png"), Color.FromRgb(0x2B, 0x3A, 0x52));

            // 图片确实画进了卡片：按横向色块统计，四张缩略图应各自占一块彩色区域。
            var rendered = new RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth),
                (int)Math.Ceiling(card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            rendered.Render(card);
            Check(Math.Abs(card.Width - 958) < 8 && Math.Abs(card.Height - 206) < 8,
                $"The card sizes itself for one row of four windows ({card.Width:F0}x{card.Height:F0})");
            Check(ContainsColor(rendered, Color.FromRgb(0x1C, 0x2B, 0x45), 26)
                  && ContainsColor(rendered, Color.FromRgb(0x2F, 0x4A, 0x2A), 26)
                  && ContainsColor(rendered, Color.FromRgb(0x4A, 0x24, 0x2A), 26),
                "Every thumbnail paints its own window's content into the card");

            // —— 第三层：点缩略图必须切到那一个窗口，而不是这组里的第一个 ——
            Button? CardButton(string title)
            {
                Button? hit = null;
                void Walk(DependencyObject node)
                {
                    // 每张卡片有两个按钮：缩略图本体（自动化名 = 窗口标题）和右上角的关闭按钮。
                    if (node is Button { DataContext: WindowPreviewItem item } button
                        && item.Title == title
                        && System.Windows.Automation.AutomationProperties.GetName(button) == title)
                        hit = button;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                        Walk(VisualTreeHelper.GetChild(node, i));
                }
                Walk(card);
                return hit;
            }

            var thirdButton = CardButton("窗口三 · 终端");
            Check(thirdButton is not null, "Each preview card is a clickable button");
            // 四张卡片必须排在同一行：卡片尺寸算错时最后一张会掉到第二行（并被卡片高度裁掉）。
            var origins = previews
                .Select(item => CardButton(item.Title)?.TranslatePoint(new Point(0, 0), card))
                .ToArray();
            Check(origins.All(origin => origin is not null)
                  && origins.Select(origin => Math.Round(origin!.Value.Y)).Distinct().Count() == 1,
                "All four cards stay on one row: " + string.Join(" / ",
                    origins.Select(origin => origin is null ? "缺失" : $"({origin.Value.X:F0},{origin.Value.Y:F0})")));
            if (thirdButton is not null)
            {
                thirdButton.UpdateLayout();
                var center = thirdButton.TranslatePoint(
                    new Point(thirdButton.ActualWidth / 2, thirdButton.ActualHeight / 2), card);
                var hit = VisualTreeHelper.HitTest(card, center)?.VisualHit;
                var source = hit;
                while (hit is not null and not Button) hit = VisualTreeHelper.GetParent(hit);
                Check(hit is Button,
                    $"Clicking the middle of a thumbnail hits its button (hit: {source?.GetType().Name ?? "null"})");

                RunningWindow? activated = null;
                dock.WindowActivator = window => activated = window;
                ((IInvokeProvider)new ButtonAutomationPeer(thirdButton)
                    .GetPattern(PatternInterface.Invoke)!).Invoke();
                await Drain();
                Check(activated is not null, "Clicking a thumbnail requests activation of that window");
                Check(activated is not null && activated.Id.Handle == third.Id.Handle,
                    "The third thumbnail activates the third window, not the first one");
                Check(!flyout.IsOpen, "The card closes after switching windows");
            }

            // —— 第四层：缩略图上的 × 只关掉那一个窗口，卡片继续显示其余窗口 ——
            dock.WindowActivator = null;
            if (anchor is not null) openPreview.Invoke(dock, new[] { tile, anchor });
            await Drain();
            var closeItem = previews.First(item => item.Title == "窗口四 · 待关闭");
            typeof(RunningDockWindow).GetMethod("OnPreviewClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, new object[]
                {
                    new Button { DataContext = closeItem }, new RoutedEventArgs(Button.ClickEvent),
                });
            await Drain();
            Check(previews.Count == 3, "Closing one window removes only that card");
            Check(flyout.IsOpen, "The card stays open while other windows remain");
            var closeDeadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < closeDeadline && NativeMethods.IsWindow(fourth.Id.Handle)) await Task.Delay(50);
            Check(!NativeMethods.IsWindow(fourth.Id.Handle), "The closed window really received the close request");

            typeof(RunningDockWindow).GetMethod("ClosePreview", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, null);
            await Drain();
            Check(!flyout.IsOpen, "Leaving the dock closes the preview card again");
        }
        finally
        {
            try { dock.Close(); } catch (InvalidOperationException) { }
            foreach (var sample in samples)
            {
                try { sample.Close(); } catch (InvalidOperationException) { }
            }
        }
    }

    /// <summary>用反射造一个 Dock 磁贴（Tile 是私有嵌套类型，测试不复制它的逻辑）。</summary>
    private static object MakeTile(RunningDockApp app) => Activator.CreateInstance(
        typeof(RunningDockWindow).GetNestedType("Tile", BindingFlags.NonPublic)!,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.CreateInstance,
        null, new object[] { app }, null)!;

    /// <summary>整幅图亮度的极差，用来区分“真实画面”和空白帧。</summary>
    private static int LumaRange(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var min = 255;
        var max = 0;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var luma = (pixels[i] * 114 + pixels[i + 1] * 587 + pixels[i + 2] * 299) / 1000;
            if (luma < min) min = luma;
            if (luma > max) max = luma;
        }
        return max - min;
    }

    /// <summary>位图像素指纹，用来验证一张已经抓到的图不会被后续抓图改写。</summary>
    private static string PixelHash(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
    }

    /// <summary>位图里是否有接近目标色的像素，用来确认抓到的/画出来的是这张窗口而不是空白。</summary>
    private static bool ContainsColor(BitmapSource bitmap, Color color, int tolerance)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var hits = 0;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            if (Math.Abs(pixels[i] - color.B) > tolerance
                || Math.Abs(pixels[i + 1] - color.G) > tolerance
                || Math.Abs(pixels[i + 2] - color.R) > tolerance) continue;
            // 需要成片出现，单个抗锯齿像素不算。
            if (++hits > 400) return true;
        }
        return false;
    }

    /// <summary>收起预览卡片（ClosePreview 是私有方法，测试走反射）。</summary>
    private static void ClosePreviewForTest(RunningDockWindow dock) =>
        typeof(RunningDockWindow).GetMethod("ClosePreview", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(dock, null);
}
