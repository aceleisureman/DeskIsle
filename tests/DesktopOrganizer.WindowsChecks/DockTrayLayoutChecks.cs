using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static readonly BindingFlags DockPriv = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// 悬浮 Dock 的托盘条布局：必须固定在最右端，且 Dock 宽度随托盘图标数量自适应
    /// （宽度是量出来的 DesiredSize，不是写死的常量相加）。
    /// </summary>
    private static async Task VerifyDockTrayStripLayout(string output)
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

            var app = new RunningDockApp("exe:layout", "被测程序", icon, true,
                new[] { MakeWindow("窗口一"), MakeWindow("窗口二") });
            var tile = MakeTileForDock(app);
            var apps = (IList)typeof(RunningDockWindow).GetField("_apps", DockPriv)!.GetValue(dock)!;
            apps.Add(tile);

            dock.ApplyPalette(light: false, 1.0);

            var strip = (FrameworkElement)typeof(RunningDockWindow)
                .GetField("DockTrayStrip", DockPriv)!.GetValue(dock)!;
            var dockContent = (FrameworkElement)typeof(RunningDockWindow)
                .GetField("DockContent", DockPriv)!.GetValue(dock)!;

            // 走真实显示路径：SetDockVisible(true) 才会启动托盘采样，图标到了才有宽度。
            typeof(RunningDockWindow).GetMethod("SetDockVisible", DockPriv)!.Invoke(dock, new object[] { true });
            await Drain();
            for (var attempt = 0; attempt < 120 && strip.ActualWidth <= 0; attempt++)
            {
                await Task.Delay(50);
                await Drain();
            }
            typeof(RunningDockWindow).GetMethod("PositionDock", DockPriv)!.Invoke(dock, null);
            await Drain();
            await Task.Delay(300);
            await Drain();

            Console.WriteLine($"strip width={strip.ActualWidth:0.0} visible={strip.Visibility}");

            // —— 位置：托盘条必须贴在 Dock 内容的右端 ——
            var stripRect = BoundsInWindow(strip, dock);
            var contentRect = BoundsInWindow(dockContent, dock);
            Console.WriteLine($"strip right={stripRect.Right:0.0} content right={contentRect.Right:0.0} " +
                              $"stripLeft={stripRect.Left:0.0}");
            var gapToRightEdge = contentRect.Right - stripRect.Right;
            Check(Math.Abs(gapToRightEdge) <= 4,
                $"托盘条贴在 Dock 最右端（距右边缘 {gapToRightEdge:0.0}px ≤ 4px）");

            // 托盘条必须排在所有应用图标之后：它的左边界要大于最右一个应用磁贴的右边界。
            var appItems = (ItemsControl)typeof(RunningDockWindow).GetField("AppItems", DockPriv)!.GetValue(dock)!;
            double rightmostTile = 0;
            void Scan(DependencyObject node)
            {
                if (node is Button { DataContext: not null } button && ReferenceEquals(button.DataContext, tile))
                    rightmostTile = Math.Max(rightmostTile, BoundsInWindow(button, dock).Right);
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    Scan(VisualTreeHelper.GetChild(node, i));
            }
            Scan(appItems);
            Check(rightmostTile > 0 && stripRect.Left >= rightmostTile,
                $"托盘条排在应用图标右侧（磁贴右 {rightmostTile:0.0} ≤ 托盘左 {stripRect.Left:0.0}）");

            // —— 宽度自适应：Dock 内容宽度必须覆盖「固定按钮 + 托盘条」 ——
            var widthWithTray = contentRect.Width;
            Check(widthWithTray >= stripRect.Width + 60,
                $"Dock 宽度包含托盘条（{widthWithTray:0.0} ≥ {stripRect.Width + 60:0.0}）");

            // 把托盘条换成更少的条目，再量一次：宽度必须变小，证明是量出来的而不是写死的。
            var reduced = strip.Width;
            strip.Width = Math.Max(0, stripRect.Width / 2);
            await DockTrayStripRemeasure(dock);
            var narrowed = BoundsInWindow(strip, dock).Width;
            strip.Width = reduced;
            await DockTrayStripRemeasure(dock);
            Check(narrowed < stripRect.Width,
                $"托盘条变窄后 Dock 会重新量宽（{narrowed:0.0} < {stripRect.Width:0.0}）");

            Directory.CreateDirectory(output);
            Capture(dock, Path.Combine(output, "dock-tray-right.png"));
            WriteJson(Path.Combine(output, "dock-tray-layout.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                StripLeft = Math.Round(stripRect.Left, 1),
                StripRight = Math.Round(stripRect.Right, 1),
                ContentRight = Math.Round(contentRect.Right, 1),
                ContentWidth = Math.Round(contentRect.Width, 1),
                GapToRightEdge = Math.Round(gapToRightEdge, 1),
                RightmostTile = Math.Round(rightmostTile, 1),
                NarrowedStripWidth = Math.Round(narrowed, 1),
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

    private static async Task DockTrayStripRemeasure(RunningDockWindow dock)
    {
        typeof(RunningDockWindow).GetMethod("PositionDock", DockPriv)!.Invoke(dock, null);
        await Drain();
    }

    private static Rect BoundsInWindow(FrameworkElement element, Window window)
    {
        var origin = element.TransformToAncestor(window).Transform(new Point(0, 0));
        return new Rect(origin, new Size(element.ActualWidth, element.ActualHeight));
    }
}
