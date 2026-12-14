using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Xml.Linq;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static readonly BindingFlags DockPrivate = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// 预览卡片关闭按钮的悬停显示：
    /// × 叠在卡片上层，"显示条件"若只看下面那张卡的 IsMouseOver，鼠标移到 × 上就会把它自己隐藏，
    /// 隐藏后鼠标又落回卡片上把它显示出来——无限自我触发，表现为按钮一直闪。
    /// 这里用两条确定性证据锁住它：
    /// 1) 命中测试证明 × 确实覆盖在卡片按钮之上（所以按钮自身的 IsMouseOver 不能用作显示条件）；
    /// 2) XAML 里显示条件的绑定源必须是包住两个按钮的容器。
    /// 真实鼠标无法在无人值守下可靠驱动（依赖前台窗口与遮挡关系），故不依赖它。
    /// </summary>
    private static async Task VerifyPreviewCloseStability(string output)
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
                    Width = 320,
                    Height = 220,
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

            var first = MakeWindow("窗口一");
            var second = MakeWindow("窗口二");
            await Task.Delay(400);
            await Drain();

            dock.ApplyPalette(light: false, 1.0);
            var group = new RunningDockApp("exe:stability", "示例程序", icon, true, new[] { first, second });
            var tile = MakeTileForDock(group);
            var apps = (IList)typeof(RunningDockWindow).GetField("_apps", DockPrivate)!.GetValue(dock)!;
            apps.Add(tile);

            dock.Show();
            await Drain();
            typeof(RunningDockWindow).GetMethod("PositionDock", DockPrivate)!.Invoke(dock, null);
            await Drain();

            var appItems = (ItemsControl)typeof(RunningDockWindow).GetField("AppItems", DockPrivate)!.GetValue(dock)!;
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

            var flyout = (Popup)typeof(RunningDockWindow).GetField("WindowPreviewFlyout", DockPrivate)!.GetValue(dock)!;
            typeof(RunningDockWindow).GetMethod("OpenPreview", DockPrivate)!.Invoke(dock, new[] { tile, anchor });
            await Drain();
            await Task.Delay(400);
            await Drain();
            Check(flyout.IsOpen, "预览卡片已打开");
            if (!flyout.IsOpen) return;

            var close = FindByName(flyout.Child, "PreviewCloseButton") as Button;
            var tileButton = FindByName(flyout.Child, "PreviewButton") as Button;
            var container = close?.Parent as FrameworkElement;
            Check(close is not null && tileButton is not null, "预览卡片里有关闭按钮和缩略图按钮");
            if (close is null || tileButton is null || container is null) return;
            Check(container.Name == "PreviewTile", $"× 和缩略图同属一个容器（{container.Name}）");

            // —— 证据一：× 显示出来时，它盖在缩略图按钮上方 ——
            // 先把 × 显式显示，否则 Collapsed 元素不参与命中测试。
            close.Visibility = Visibility.Visible;
            await Drain();
            var closeCenter = new Point(close.ActualWidth / 2, close.ActualHeight / 2);
            var hit = VisualTreeHelper.HitTest(close, closeCenter);
            var hitIsClose = hit?.VisualHit is DependencyObject hitVisual && IsDescendantOrSelf(close, hitVisual);
            Console.WriteLine($"hit test at close centre → {(hitIsClose ? "PreviewCloseButton" : "something else")}");
            Check(hitIsClose, "命中测试证明 × 覆盖在缩略图按钮之上");
            close.ClearValue(UIElement.VisibilityProperty);
            await Drain();

            // —— 证据二：XAML 里的显示条件必须挂在容器上 ——
            var xamlPath = FindRepoFile(Path.Combine("src", "DesktopOrganizer", "Views", "RunningDockWindow.xaml"));
            Check(xamlPath is not null, "找到 RunningDockWindow.xaml");
            if (xamlPath is null) return;

            XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var document = XDocument.Load(xamlPath);

            var closeElement = document.Descendants()
                .FirstOrDefault(element => (string?)element.Attribute(x + "Name") == "PreviewCloseButton");
            Check(closeElement is not null, "XAML 里有 PreviewCloseButton");

            var parentName = (string?)closeElement?.Parent?.Attribute(x + "Name");
            Check(parentName == "PreviewTile", $"XAML 里 × 的父容器是 PreviewTile（实际 {parentName}）");

            var triggers = document.Descendants(presentation + "DataTrigger")
                .Select(trigger => (string?)trigger.Attribute("Binding"))
                .Where(binding => binding is not null)
                .ToArray();
            var closeTrigger = triggers
                .FirstOrDefault(binding => binding!.Contains("PreviewTile", StringComparison.Ordinal)
                                           && binding.Contains("IsMouseOver", StringComparison.Ordinal));
            var usesTileBinding = closeTrigger is not null
                                  && closeTrigger.Contains("ElementName=PreviewTile", StringComparison.Ordinal);
            Check(usesTileBinding, $"× 的显示条件绑定到容器 PreviewTile（{closeTrigger ?? "未找到"}）");

            var selfTriggered = triggers.Any(binding =>
                binding!.Contains("ElementName=PreviewButton", StringComparison.Ordinal)
                && binding.Contains("IsMouseOver", StringComparison.Ordinal));
            Check(!selfTriggered, "显示条件没有再引用被覆盖的 PreviewButton（否则会自我隐藏后再显示，形成闪烁）");

            Directory.CreateDirectory(output);
            WriteJson(Path.Combine(output, "preview-close-stability.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                CloseParent = parentName,
                TriggerBinding = closeTrigger,
                SelfTriggeredBinding = selfTriggered,
                HitTestHitsClose = hitIsClose,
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

    private static bool IsDescendantOrSelf(DependencyObject ancestor, DependencyObject node)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private static DependencyObject? FindByName(DependencyObject? node, string name)
    {
        if (node is null) return null;
        if (node is FrameworkElement { Name: var elementName } && elementName == name) return node;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var hit = FindByName(VisualTreeHelper.GetChild(node, i), name);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>从程序目录往上找仓库内的文件（测试跑在 bin\Release\net8.0-windows 下）。</summary>
    private static string? FindRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 10 && directory is not null; depth++)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return null;
    }

    /// <summary>用反射造一个 Dock 磁贴（Tile 是私有嵌套类型，测试不复制它的逻辑）。</summary>
    private static object MakeTileForDock(RunningDockApp app) => Activator.CreateInstance(
        typeof(RunningDockWindow).GetNestedType("Tile", BindingFlags.NonPublic)!,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.CreateInstance,
        null, new object[] { app }, null)!;
}
