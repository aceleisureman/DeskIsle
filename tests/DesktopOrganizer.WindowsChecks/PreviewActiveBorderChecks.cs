using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static readonly BindingFlags PreviewPriv = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// 预览卡片选中（当前活动窗口）时不画描边。
    /// 断言方式：把首张卡片（IsActive=true）的 ThumbFrame<->BorderBrush 与第二张（IsActive=false）比对，
    /// 两张必须一致——只要活动那张被塞了高亮色，这条就红。
    /// </summary>
    private static async Task VerifyPreviewActiveBorder(string output)
    {
        var samples = new List<Window>();
        var dock = new RunningDockWindow();
        try
        {
            var pid = (uint)Environment.ProcessId;
            var icon = AppIconFrames.Normalize(SystemStartAppCatalog.GetIcon(@"C:\Windows\System32\notepad.exe"));
            var area = SystemParameters.WorkArea;

            RunningWindow MakeWindow(string title)
            {
                var sample = new Window
                {
                    Title = title,
                    Width = 300,
                    Height = 200,
                    Left = area.Left + 60 + samples.Count * 40,
                    Top = area.Top + 100 + samples.Count * 40,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Background = new SolidColorBrush(Color.FromRgb(0x22, 0x2A, 0x38)),
                };
                sample.Show();
                samples.Add(sample);
                return new RunningWindow(new RunningWindowId(new WindowInteropHelper(sample).EnsureHandle(), pid), title);
            }

            // 第一项是活动窗口（OpenPreview 用 tile.IsActive && i == 0 判定）。
            var app = new RunningDockApp("exe:active-border", "被测程序", icon, true,
                new[] { MakeWindow("窗口一"), MakeWindow("窗口二") });
            var tile = MakeTileForDock(app);
            var apps = (IList)typeof(RunningDockWindow).GetField("_apps", PreviewPriv)!.GetValue(dock)!;
            apps.Add(tile);

            dock.ApplyPalette(light: false, 1.0);
            dock.Show();
            await Drain();

            var appItems = (ItemsControl)typeof(RunningDockWindow).GetField("AppItems", PreviewPriv)!.GetValue(dock)!;
            Button? anchor = null;
            void FindAnchor(DependencyObject node)
            {
                if (node is Button { DataContext: not null } button && ReferenceEquals(button.DataContext, tile))
                    anchor = button;
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    FindAnchor(VisualTreeHelper.GetChild(node, i));
            }
            FindAnchor(appItems);
            Check(anchor is not null, "Dock 里出现了被测图标");
            if (anchor is null) return;

            var flyout = (Popup)typeof(RunningDockWindow).GetField("WindowPreviewFlyout", PreviewPriv)!.GetValue(dock)!;
            typeof(RunningDockWindow).GetMethod("OpenPreview", PreviewPriv)!.Invoke(dock, new[] { tile, anchor });
            await Drain();
            await Task.Delay(400);
            await Drain();
            Check(flyout.IsOpen, "预览卡片已打开");
            if (!flyout.IsOpen) return;

            var frames = new List<Border>();
            CollectBorders(flyout.Child, "ThumbFrame", frames);
            Console.WriteLine($"预览卡片数量={frames.Count}");
            Check(frames.Count >= 2, $"卡片里有两个缩略图框（实际 {frames.Count}）");
            if (frames.Count < 2) return;

            // 先确认第一张确实是“活动窗口”，否则下面比对两张空边框毫无意义。
            var previews = (IList)typeof(RunningDockWindow).GetField("_previews", PreviewPriv)!.GetValue(dock)!;
            var firstActive = previews.Count > 1
                && (bool)previews[0]!.GetType().GetProperty("IsActive")!.GetValue(previews[0])!;
            var secondActive = previews.Count > 1
                && (bool)previews[1]!.GetType().GetProperty("IsActive")!.GetValue(previews[1])!;
            Check(firstActive && !secondActive, "首张是活动窗口、第二张不是（比对前提成立）");

            var active = frames[0].BorderBrush;
            var normal = frames[1].BorderBrush;
            Console.WriteLine($"活动卡片边框={Describe(active)} 普通卡片边框={Describe(normal)}");

            Check(SameBrush(active, normal),
                $"选中（活动）卡片不再描边：两张卡片边框一致（活动={Describe(active)}）");

            // 明确否定高亮资源被套到活动卡片上。
            var highlight = dock.Resources["RunningDockPreviewActiveStroke"] as Brush;
            Check(highlight is null || !SameBrush(active, highlight),
                "活动卡片没有套用高亮描边画刷");

            Directory.CreateDirectory(output);
            // Popup 是独立 HWND，Capture(dock) 截不到；直接渲染 Popup 的内容。
            if (flyout.Child is FrameworkElement card && card.ActualWidth > 0 && card.ActualHeight > 0)
            {
                var width = (int)Math.Ceiling(card.ActualWidth);
                var height = (int)Math.Ceiling(card.ActualHeight);
                var visual = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    width, height, 96, 96, PixelFormats.Pbgra32);
                visual.Render(card);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(visual));
                using var stream = File.Create(Path.Combine(output, "preview-cards.png"));
                encoder.Save(stream);
                Console.WriteLine($"预览卡片渲染：{width}x{height}");
            }

            WriteJson(Path.Combine(output, "preview-active-border.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                Cards = frames.Count,
                FirstIsActive = firstActive,
                ActiveBorder = Describe(active),
                NormalBorder = Describe(normal),
                Same = SameBrush(active, normal),
            });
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

    private static void CollectBorders(DependencyObject? node, string name, List<Border> found)
    {
        if (node is null) return;
        if (node is Border { Name: var elementName } border && elementName == name) found.Add(border);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            CollectBorders(VisualTreeHelper.GetChild(node, i), name, found);
    }

    private static bool SameBrush(Brush a, Brush b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is SolidColorBrush sa && b is SolidColorBrush sb) return sa.Color == sb.Color;
        return false;
    }

    private static string Describe(Brush? brush) => brush switch
    {
        null => "null",
        SolidColorBrush solid => solid.Color.ToString(),
        _ => brush.GetType().Name,
    };
}
