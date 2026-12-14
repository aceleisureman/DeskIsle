using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    /// <summary>
    /// 最小化窗口的缩略图缓存：抓不到实时画面时回退到上一次成功的截图，
    /// 并如实标记“这是缓存”，而不是给用户一张废图或一直转圈。
    /// </summary>
    private static async Task VerifyThumbnailCache(string output)
    {
        var samples = new List<Window>();
        try
        {
            var pid = (uint)Environment.ProcessId;
            Window MakeWindow(string title, Color color)
            {
                var area = SystemParameters.WorkArea;
                var sample = new Window
                {
                    Title = title,
                    Width = 380,
                    Height = 240,
                    Left = area.Left + 80 + samples.Count * 60,
                    Top = area.Top + 120 + samples.Count * 50,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Background = new SolidColorBrush(color),
                    Content = new TextBlock { Text = title, FontSize = 28, Margin = new Thickness(20), Foreground = Brushes.White },
                };
                sample.Show();
                samples.Add(sample);
                return sample;
            }

            var cached = MakeWindow("缓存用例 · 编辑器", Color.FromRgb(0x1B, 0x3A, 0x5C));
            var neverSeen = MakeWindow("未抓过 · 终端", Color.FromRgb(0x5C, 0x24, 0x2A));
            await Task.Delay(400);
            await Drain();

            var cachedHandle = new WindowInteropHelper(cached).Handle;
            var neverSeenHandle = new WindowInteropHelper(neverSeen).Handle;

            // —— 正常窗口：抓得到实时画面，不进缓存分支 ——
            var live = WindowThumbnailService.Capture(cachedHandle);
            Check(live.Bitmap is not null, "正常窗口能抓到实时画面");
            Check(!live.IsStale, "实时画面不会被标记为缓存");
            var liveWidth = live.Bitmap!.PixelWidth;

            // —— 最小化后：回退到刚才那张缓存，而不是返回空 ——
            cached.WindowState = WindowState.Minimized;
            await Task.Delay(350);
            await Drain();

            var stale = WindowThumbnailService.Capture(cachedHandle);
            Check(stale.Bitmap is not null, "最小化窗口回退到缓存画面，不再显示“无法预览”");
            Check(stale.IsStale, "回退的画面被标记为缓存");
            Check(stale.Reason is not null && stale.Reason!.Contains("最小化", StringComparison.Ordinal),
                $"缓存原因说清了是窗口最小化（{stale.Reason}）");
            Check(stale.Bitmap!.PixelWidth == liveWidth, "缓存画面尺寸和原画面一致");
            // 命中缓存时拿到的就是上一次那张冻结位图，证明没有重新抓（重新抓会得到新实例）。
            Check(ReferenceEquals(stale.Bitmap, live.Bitmap), "缓存复用的正是上一次那张画面，没有重新抓");

            // —— 从没抓到过就最小化：只能如实说没有缓存，不能编一张图 ——
            neverSeen.WindowState = WindowState.Minimized;
            await Task.Delay(350);
            await Drain();

            var missing = WindowThumbnailService.Capture(neverSeenHandle);
            Check(missing.Bitmap is null, "没有缓存的窗口不会返回假图");
            Check(missing.Reason is not null && missing.Reason!.Contains("最小化", StringComparison.Ordinal),
                $"占位文案说明了最小化（{missing.Reason}）");

            // —— 恢复窗口：重新回到实时画面，缓存标记消失 ——
            cached.WindowState = WindowState.Normal;
            await Task.Delay(400);
            await Drain();
            var restored = WindowThumbnailService.Capture(cachedHandle);
            Check(restored.Bitmap is not null && !restored.IsStale, "窗口恢复后重新抓实时画面");

            // —— 预览卡片：拿到缓存画面时压暗并挂角标 ——
            var dock = new RunningDockWindow();
            try
            {
                dock.ApplyPalette(light: false, 1.0);
                var icon = AppIconFrames.Normalize(SystemStartAppCatalog.GetIcon(@"C:\Windows\System32\notepad.exe"));
                var window = new RunningWindow(new RunningWindowId(cachedHandle, pid), "缓存用例 · 编辑器");
                var item = new WindowPreviewItem(window, icon, isActive: false);
                item.Apply(stale);
                Check(item.HasThumbnail && item.IsStale, "预览项接受了缓存画面并标记为陈旧");
                Check(item.HasStaleHint, $"预览项给出了缓存角标文案（{item.StaleHint}）");

                var missingItem = new WindowPreviewItem(
                    new RunningWindow(new RunningWindowId(neverSeenHandle, pid), "未抓过 · 终端"), icon, isActive: false);
                missingItem.Apply(missing);
                Check(!missingItem.HasThumbnail, "没有画面时预览项保持占位");
                Check(missingItem.Placeholder.Contains("最小化", StringComparison.Ordinal),
                    $"占位文案带上了真实原因（{missingItem.Placeholder.Replace('\n', ' ')}）");

                Directory.CreateDirectory(output);
                WriteJson(Path.Combine(output, "thumbnail-cache.json"), new
                {
                    Live = new { Stale = live.IsStale, Size = $"{live.Bitmap!.PixelWidth}x{live.Bitmap.PixelHeight}" },
                    Cached = new { Stale = stale.IsStale, Reason = stale.Reason, Size = $"{stale.Bitmap!.PixelWidth}x{stale.Bitmap.PixelHeight}" },
                    Missing = new { Bitmap = missing.Bitmap is null, Reason = missing.Reason },
                    Stats = new { WindowThumbnailService.CacheStats.Hits, WindowThumbnailService.CacheStats.Misses },
                });
            }
            finally
            {
                dock.Close();
            }

            Check(WindowThumbnailService.CacheStats.Hits > 0, "缓存命中计数有增长");
        }
        finally
        {
            foreach (var sample in samples)
            {
                try { sample.Close(); } catch (InvalidOperationException) { }
            }
        }
    }

    /// <summary>
    /// 预览卡片的透明度必须跟随“背景透明度”设置：之前 alpha 恒在 96% 以上，拖动滑块看不出变化。
    /// </summary>
    private static Task VerifyPreviewOpacity()
    {
        var dock = new RunningDockWindow();
        try
        {
            dock.ApplyPalette(light: false, 1.0);
            var opaqueAlpha = SurfaceAlpha(dock);
            dock.ApplyPalette(light: false, 0.3);
            var clearAlpha = SurfaceAlpha(dock);

            Console.WriteLine($"preview card alpha: opacity1.0={opaqueAlpha} opacity0.3={clearAlpha}");
            Check(opaqueAlpha >= 240, $"不透明档位接近实心（{opaqueAlpha}/255）");
            Check(clearAlpha <= 225, $"最透明档位明显更通透（{clearAlpha}/255）");
            Check(opaqueAlpha - clearAlpha >= 25, $"两档之间差异够大（差 {opaqueAlpha - clearAlpha}）");
            return Task.CompletedTask;
        }
        finally
        {
            dock.Close();
        }
    }

    private static byte SurfaceAlpha(RunningDockWindow dock)
    {
        var brush = (Brush)dock.Resources["RunningDockCardSurface"];
        var gradient = (LinearGradientBrush)brush;
        return gradient.GradientStops[0].Color.A;
    }
}
