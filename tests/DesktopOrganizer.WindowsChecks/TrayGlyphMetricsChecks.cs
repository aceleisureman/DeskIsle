using System.IO;
using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static readonly BindingFlags SizePriv = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// 托盘图标与 Dock 应用图标的尺寸对齐：量实际渲染尺寸，不靠肉眼。
    /// Dock 磁贴：TileFill 46×46 / 字形 36×36；托盘：Cell 40×40 / 字形 22×22。
    /// 判断标准是“字形占外框的比例不该差太远”，以及托盘字形不能小到看不清。
    /// </summary>
    private static async Task VerifyTrayGlyphMetrics(string output)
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
                    Title = title, Width = 300, Height = 200,
                    Left = area.Left + 60 + samples.Count * 40,
                    Top = area.Top + 100 + samples.Count * 40,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                    Background = new SolidColorBrush(Color.FromRgb(0x22, 0x2A, 0x38)),
                };
                sample.Show();
                samples.Add(sample);
                return new RunningWindow(new RunningWindowId(new WindowInteropHelper(sample).EnsureHandle(), pid), title);
            }

            var app = new RunningDockApp("exe:metrics", "被测程序", icon, true, new[] { MakeWindow("窗口一") });
            var tile = MakeTileForDock(app);
            var apps = (IList)typeof(RunningDockWindow).GetField("_apps", SizePriv)!.GetValue(dock)!;
            apps.Add(tile);

            dock.ApplyPalette(light: false, 1.0);
            typeof(RunningDockWindow).GetMethod("SetDockVisible", SizePriv)!.Invoke(dock, new object[] { true });
            await Drain();
            await Task.Delay(800);
            await Drain();
            typeof(RunningDockWindow).GetMethod("PositionDock", SizePriv)!.Invoke(dock, null);
            await Drain();

            var strip = (FrameworkElement)typeof(RunningDockWindow).GetField("DockTrayStrip", SizePriv)!.GetValue(dock)!;

            // Dock 应用磁贴的外框与字形
            var appItems = (ItemsControl)typeof(RunningDockWindow).GetField("AppItems", SizePriv)!.GetValue(dock)!;
            var tileFill = FindNamedDescendant(appItems, "TileFill") as FrameworkElement;
            var tileGlyph = FindNamedDescendant(appItems, "Glyph") as FrameworkElement;

            // 托盘条的外框与字形
            var cell = FindNamedDescendant(strip, "Cell") as FrameworkElement;
            var trayGlyph = FindNamedDescendant(strip, "Glyph") as FrameworkElement;

            Console.WriteLine($"Dock 磁贴：外框={(tileFill is null ? "缺失" : $"{tileFill.ActualWidth:0}×{tileFill.ActualHeight:0}")} " +
                              $"字形={(tileGlyph is null ? "缺失" : $"{tileGlyph.ActualWidth:0}×{tileGlyph.ActualHeight:0}")}");
            Console.WriteLine($"托盘图标：外框={(cell is null ? "缺失" : $"{cell.ActualWidth:0}×{cell.ActualHeight:0}")} " +
                              $"字形={(trayGlyph is null ? "缺失" : $"{trayGlyph.ActualWidth:0}×{trayGlyph.ActualHeight:0}")}");

            Check(tileFill is not null && tileGlyph is not null, "读到 Dock 磁贴的外框与字形");
            Check(cell is not null && trayGlyph is not null, "读到托盘图标的外框与字形");
            if (tileFill is null || tileGlyph is null || cell is null || trayGlyph is null) return;

            var tileRatio = tileGlyph.ActualWidth / tileFill.ActualWidth;
            var trayRatio = trayGlyph.ActualWidth / cell.ActualWidth;
            // 判据用「字形的绝对视觉尺寸比」，而不是「字形占外框的比例」：
            // Dock 的应用图标带透明内边距，托盘图标是满幅绘制，两者占框比例天生不同，
            // 拿比例对齐等于要求托盘图标也留出一圈无意义的空白。
            var glyphScale = trayGlyph.ActualWidth / tileGlyph.ActualWidth;
            Console.WriteLine($"字形占外框比例：Dock={tileRatio:P0} 托盘={trayRatio:P0}");
            Console.WriteLine($"字形绝对尺寸比：托盘/Dock = {glyphScale:P0}");

            Check(trayGlyph.ActualWidth >= 20,
                $"托盘字形不再偏小（{trayGlyph.ActualWidth:0} ≥ 20）");
            Check(glyphScale >= 0.65,
                $"托盘字形的视觉尺寸接近 Dock 图标（{glyphScale:P0} ≥ 65%）");
            Check(cell.ActualHeight <= tileFill.ActualHeight + 1,
                $"托盘外框不高于 Dock 磁贴（{cell.ActualHeight:0} ≤ {tileFill.ActualHeight:0}）");

            Directory.CreateDirectory(output);
            WriteJson(Path.Combine(output, "tray-glyph-metrics.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                DockFill = new { tileFill.ActualWidth, tileFill.ActualHeight },
                DockGlyph = new { tileGlyph.ActualWidth, tileGlyph.ActualHeight },
                TrayCell = new { cell.ActualWidth, cell.ActualHeight },
                TrayGlyph = new { trayGlyph.ActualWidth, trayGlyph.ActualHeight },
                DockRatio = Math.Round(tileRatio, 3),
                GlyphScale = Math.Round(glyphScale, 3),
                TrayRatio = Math.Round(trayRatio, 3),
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

    private static DependencyObject? FindNamedDescendant(DependencyObject? node, string name)
    {
        if (node is null) return null;
        if (node is FrameworkElement { Name: var elementName } && elementName == name) return node;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var hit = FindNamedDescendant(VisualTreeHelper.GetChild(node, i), name);
            if (hit is not null) return hit;
        }
        return null;
    }
}
