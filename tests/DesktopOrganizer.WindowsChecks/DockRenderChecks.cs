using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    /// <summary>渲染 Dock 条：玻璃白底 + 尺寸归一的图标 + 工作目录按钮。</summary>
    private static async Task VerifyRunningDockRender(string output)
    {
        var dock = new RunningDockWindow();
        try
        {
            dock.ApplyPalette(light: false, 1.0);
            // 注入一组真实图标，避免依赖当前是否有可见窗口。
            var samples = new[]
            {
                @"C:\Windows\System32\notepad.exe",
                @"C:\Windows\System32\calc.exe",
                @"C:\Windows\System32\mspaint.exe",
                @"C:\Windows\System32\cmd.exe",
                @"C:\Windows\System32\control.exe",
                @"C:\Windows\explorer.exe",
            };
            var apps = (System.Collections.IList)typeof(RunningDockWindow)
                .GetField("_apps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var tileType = typeof(RunningDockWindow).GetNestedType("Tile", BindingFlags.NonPublic)!;
            var appType = typeof(RunningWindowCatalog).Assembly.GetType("DesktopOrganizer.Services.RunningDockApp")!;
            foreach (var exe in samples.Where(File.Exists))
            {
                var icon = AppIconFrames.Normalize(SystemStartAppCatalog.GetIcon(exe));
                if (icon is null) continue;
                var name = Path.GetFileNameWithoutExtension(exe);
                var record = Activator.CreateInstance(appType, BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.CreateInstance, null,
                    new object[] { $"exe:{exe}", name, icon, false, Array.CreateInstance(typeof(RunningWindow), 0) },
                    null)!;
                apps.Add(Activator.CreateInstance(tileType, BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.CreateInstance, null, new[] { record }, null)!);
            }
            Console.WriteLine($"  注入图标数：{apps.Count}");

            // 工作目录卡片：注入带子目录的示例树，验证下钻与返回。
            var root = Path.Combine(Path.GetTempPath(), "dock-folders-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var folders = new List<DockFolder>();
            foreach (var name in new[] { "PCB", "STM32", "ESP32", "Tools", "java", "Many" })
            {
                var path = Path.Combine(root, name);
                Directory.CreateDirectory(path);
                // 刻意不传 hasChildren：真实调用方（App）就是这样构造的，
                // 卡片必须自己探测，否则点进去会直接打开资源管理器而进不了二级。
                folders.Add(new DockFolder(name, path));
            }
            // 给 STM32 放两级子目录，用来验证多级浏览。
            Directory.CreateDirectory(Path.Combine(root, "STM32", "src"));
            Directory.CreateDirectory(Path.Combine(root, "STM32", "docs"));
            Directory.CreateDirectory(Path.Combine(root, "STM32", "src", "hal"));
            // 一个子目录很多的目录，用来证明卡片不会因为条目多而被撑大。
            for (var i = 0; i < 30; i++)
                Directory.CreateDirectory(Path.Combine(root, "Many", $"子项目-{i:00}"));
            // 拉开两个子目录的修改时间，才能验证“按时间倒序”而不是按名称排序。
            Directory.SetLastWriteTime(Path.Combine(root, "STM32", "src"), DateTime.Now.AddDays(-3));
            Directory.SetLastWriteTime(Path.Combine(root, "STM32", "docs"), DateTime.Now.AddMinutes(-5));
            dock.FolderProvider = () => folders;

            dock.Show();
            await Drain();
            typeof(RunningDockWindow).GetMethod("PositionDock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, null);
            await Drain();

            var host = (FrameworkElement)dock.Content;
            host.UpdateLayout();
            var width = Math.Max(120, host.ActualWidth);
            var height = Math.Max(88, host.ActualHeight);
            // 深色与浅色壁纸各截一张：Dock 必须近乎透明，两种底色下都能看清图标。
            CaptureDock(host, width, height, Path.Combine(output, "running-dock.png"),
                Color.FromRgb(0x2B, 0x3A, 0x52));
            CaptureDock(host, width, height, Path.Combine(output, "running-dock-light.png"),
                Color.FromRgb(0xE8, 0xED, 0xF4));

            var tiles = new List<Image>();
            void Walk(DependencyObject node)
            {
                if (node is Image { Source: not null } image) tiles.Add(image);
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Walk(VisualTreeHelper.GetChild(node, i));
            }
            Walk(host);
            Check(tiles.Count >= 3, $"Dock renders {tiles.Count} app icons");

            // —— 右键菜单：固定窗口 / 打开设置 / 最小化所有窗口 / 退出程序 ——
            var dockRoot = (Grid)typeof(RunningDockWindow)
                .GetField("DockRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var menu = dockRoot.ContextMenu;
            Check(menu is not null, "The dock bar has a context menu");
            if (menu is not null)
            {
                var headers = menu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray();
                Console.WriteLine("  右键菜单：" + string.Join(" | ", headers));
                foreach (var expected in new[] { "固定窗口", "最小化所有窗口", "退出程序" })
                    Check(headers.Contains(expected), $"Context menu has '{expected}'");
                var pin = menu.Items.OfType<MenuItem>().First(item => item.Header?.ToString() == "固定窗口");
                Check(pin.IsCheckable, "'固定窗口' is a checkable toggle");
            }

            // 固定状态：勾选后置顶，取消后不再置顶。
            dock.SetPinned(true);
            Check(dock.Topmost && dock.IsPinned, "Pinned dock stays always-on-top");
            dock.SetPinned(false);
            Check(!dock.Topmost && !dock.IsPinned, "Unpinning releases always-on-top");
            dock.SetPinned(true);
            var widths = tiles.Select(tile => InkSpanWidth((BitmapSource)tile.Source)).ToArray();
            Console.WriteLine("  各图标可见宽度：" + string.Join(" / ", widths.Select(w => w.ToString("0.00"))));
            Check(widths.Max() - widths.Min() < 0.06,
                $"All dock icons span the same visible width ({tiles.Count} icons)");

            // 展开工作目录卡片并截图
            var flyout = (System.Windows.Controls.Primitives.Popup)typeof(RunningDockWindow)
                .GetField("FoldersFlyout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            typeof(RunningDockWindow).GetMethod("OpenFoldersFlyout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, null);
            await Drain();
            Check(flyout.IsOpen, "Hover opens the working-directory card");
            var items = (ItemsControl)typeof(RunningDockWindow)
                .GetField("FolderItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var rootListEarly = (ListBox)typeof(RunningDockWindow)
                .GetField("RootList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            Check(rootListEarly.Items.Count == folders.Count,
                $"Card lists {rootListEarly.Items.Count} working directories in the left column");
            // 底部入口必须真的渲染出文字：套错样式时会静默变成空白行。
            var texts = new List<string>();
            void CollectText(DependencyObject node)
            {
                if (node is TextBlock { Text.Length: > 0 } block) texts.Add(block.Text);
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    CollectText(VisualTreeHelper.GetChild(node, i));
            }
            CollectText(flyout.Child);
            // 打开时会自动选中第一个一级目录，底部入口随之切换。
            var footerLabel = (TextBlock)typeof(RunningDockWindow)
                .GetField("FolderFooterText", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            Check(footerLabel.Text is "打开工作目录页面" or "在资源管理器中打开",
                $"Card footer shows its label ('{footerLabel.Text}')");
            Check(texts.Contains("工作目录"), "Card header shows its title");
            foreach (var folder in folders)
                Check(texts.Contains(folder.Name), $"Card row shows the folder name '{folder.Name}'");

            var card = (FrameworkElement)flyout.Child;
            card.UpdateLayout();
            // 深色与浅色壁纸各截一张：浅磨砂底在两种背景下都必须读得清。
            CaptureDock(card, Math.Max(120, card.ActualWidth), Math.Max(80, card.ActualHeight),
                Path.Combine(output, "dock-card-dark.png"), Color.FromRgb(0x2B, 0x3A, 0x52));
            CaptureDock(card, Math.Max(120, card.ActualWidth), Math.Max(80, card.ActualHeight),
                Path.Combine(output, "dock-card-light.png"), Color.FromRgb(0xDC, 0xE4, 0xEE));

            // —— 左右分栏：左栏一级目录，右栏是该目录的子目录（按修改时间倒序）——
            var open = typeof(RunningDockWindow).GetMethod("OnFolderOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var rootList = (ListBox)typeof(RunningDockWindow)
                .GetField("RootList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var footerText = (TextBlock)typeof(RunningDockWindow)
                .GetField("FolderFooterText", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var emptyText = (TextBlock)typeof(RunningDockWindow)
                .GetField("FolderEmpty", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;

            // 等右栏加载完成：ItemsSource 非空或空状态可见。
            async Task<IReadOnlyList<DockFolder>> Tiles()
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (items.ItemsSource is IEnumerable<DockFolder> list)
                    {
                        var snapshot = list.ToArray();
                        if (snapshot.Length > 0) return snapshot;
                    }
                    if (emptyText.Visibility == Visibility.Visible) return Array.Empty<DockFolder>();
                    await Task.Delay(50);
                }
                return Array.Empty<DockFolder>();
            }

            Check(rootList.Items.Count == folders.Count, $"Left column lists {rootList.Items.Count} working directories");
            // 统计切换一级目录期间发生的“打开目录”次数，应当为 0。
            var openDuringSwitch = 0;
            dock.FolderOpenRequested += _ => openDuringSwitch++;
            // 选中 STM32，右栏应列出它的两个子目录，且最近修改的排前面。
            var stm = ((IEnumerable<DockFolder>)rootList.ItemsSource!).First(folder => folder.Name == "STM32");
            rootList.SelectedItem = stm;
            await Drain();
            var level2 = await Tiles();
            Check(level2.Count == 2, $"Right column lists {level2.Count} subfolders of the selected folder");
            // 测试数据里 docs 比 src 新，倒序应把 docs 排第一。
            Check(level2[0].Name == "docs" && level2[1].Name == "src",
                $"Subfolders are sorted by modification time (newest first): {string.Join(", ", level2.Select(f => f.Name))}");
            Check(footerText.Text == "在资源管理器中打开", "Footer opens the selected directory");
            // 网格标题必须点名当前一级目录，否则条目少时看起来像没加载。
            var caption = (TextBlock)typeof(RunningDockWindow)
                .GetField("SecondLevelCaption", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var captionCount = (TextBlock)typeof(RunningDockWindow)
                .GetField("SecondLevelCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            Check(caption.Text.Contains("STM32"), $"The grid caption names its folder ('{caption.Text}')");
            Check(captionCount.Text == "2 个", $"The grid caption shows the count ('{captionCount.Text}')");
            card.UpdateLayout();

            Button? FindTileButton(string name)
            {
                Button? hit = null;
                void WalkButtons(DependencyObject node)
                {
                    if (node is Button { DataContext: DockFolder folder } button && folder.Name == name)
                        hit = button;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                        WalkButtons(VisualTreeHelper.GetChild(node, i));
                }
                WalkButtons(card);
                return hit;
            }

            // 条目少时网格应居中：第一个磁贴的左边距明显大于 0。
            var secondPaneHost = (Grid)typeof(RunningDockWindow)
                .GetField("SecondPane", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var firstTile = FindTileButton("docs");
            Check(firstTile is not null, "The first tile is realised for layout checks");
            if (firstTile is not null)
            {
                var offset = firstTile.TranslatePoint(new Point(0, 0), secondPaneHost).X;
                Check(offset > 40, $"A short grid is centered instead of hugging the left edge (offset {offset:F0}px)");
            }
            CaptureDock(card, Math.Max(120, card.ActualWidth), Math.Max(80, card.ActualHeight),
                Path.Combine(output, "dock-folders-level2.png"), Color.FromRgb(0x2B, 0x3A, 0x52));

            // 真正验证“点得到”：把鼠标坐标喂给命中测试，看落点是不是磁贴按钮本身。
            // 若命中的是上层装饰或空白，说明点击永远到不了按钮。
            var docsButton = FindTileButton("docs");
            Check(docsButton is not null, "The subfolder tile exists in the visual tree");
            // 切换一级目录期间不应触发任何“打开目录”——只在下方切换。
            Check(openDuringSwitch == 0,
                $"Switching first-level folders never opens anything (opens: {openDuringSwitch})");
            if (docsButton is not null)
            {
                docsButton.UpdateLayout();
                var center = docsButton.TranslatePoint(
                    new Point(docsButton.ActualWidth / 2, docsButton.ActualHeight / 2), card);
                var hitResult = card.InputHitTest(center) as DependencyObject;
                var hitButton = hitResult;
                while (hitButton is not null and not Button)
                    hitButton = VisualTreeHelper.GetParent(hitButton);
                Check(hitButton is Button,
                    $"Clicking the middle of a tile hits the tile button (hit: {hitResult?.GetType().Name ?? "null"})");
                // 用自动化 Invoke 走真实点击通道，而不是直接反射调方法。
                var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(docsButton);
                var invoke = (System.Windows.Automation.Provider.IInvokeProvider)
                    peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!;
                string? autoOpened = null;
                dock.FolderOpenRequested += path => autoOpened = path;
                invoke.Invoke();
                await Drain();
                Check(autoOpened == Path.Combine(root, "STM32", "docs"),
                    "An automation click on a tile really opens that subfolder");
            }

            // 点右栏空白处应打开左栏选中的一级目录（用户以为“没反应”的地方）。
            var secondPane = (Grid)typeof(RunningDockWindow)
                .GetField("SecondPane", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dock)!;
            var paneClick = typeof(RunningDockWindow)
                .GetMethod("OnSecondPaneClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            string? paneOpened = null;
            dock.FolderOpenRequested += path => paneOpened = path;
            paneClick.Invoke(dock, new object[] { secondPane, new MouseButtonEventArgs(
                Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            } });
            Check(paneOpened == Path.Combine(root, "STM32"),
                "Clicking the blank area of the right pane opens the selected first-level folder");

            // 切到没有子目录的 Tools：右栏应显示空状态而不是残留内容。
            // 先重新打开卡片（前面的点击会把卡片关掉），与用户实际操作一致。
            typeof(RunningDockWindow).GetMethod("OpenFoldersFlyout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, null);
            await Drain();
            var tools = ((IEnumerable<DockFolder>)rootList.ItemsSource!).First(folder => folder.Name == "Tools");
            var sizeWithItems = (card.ActualWidth, card.ActualHeight);
            rootList.SelectedItem = tools;
            await Drain();
            var emptyLevel = await Tiles();
            Check(emptyLevel.Count == 0 && emptyText.Visibility == Visibility.Visible,
                "Selecting a folder without subfolders shows the empty state");
            Check(caption.Text.Contains("Tools") && captionCount.Text == "空",
                $"Switching to an empty folder updates the caption ('{caption.Text}' / '{captionCount.Text}')");
            card.UpdateLayout();
            Check(Math.Abs(card.ActualHeight - sizeWithItems.ActualHeight) < 1
                  && Math.Abs(card.ActualWidth - sizeWithItems.ActualWidth) < 1,
                $"The card keeps one size whether the folder has many or no subfolders "
                + $"({sizeWithItems.Item2:F0}x{sizeWithItems.Item1:F0} vs {card.ActualHeight:F0}x{card.ActualWidth:F0})");
            CaptureDock(card, Math.Max(120, card.ActualWidth), Math.Max(80, card.ActualHeight),
                Path.Combine(output, "dock-folders-empty.png"), Color.FromRgb(0x2B, 0x3A, 0x52));

            // 30 个子目录：卡片尺寸必须与 2 个、0 个时完全一致，不能被子目录数量撑大。
            var many = ((IEnumerable<DockFolder>)rootList.ItemsSource!).First(folder => folder.Name == "Many");
            rootList.SelectedItem = many;
            await Drain();
            var manyTiles = await Tiles();
            Check(manyTiles.Count == 30, $"The busy folder lists {manyTiles.Count} subfolders");
            // 真实图标：等后台读取完成后，磁贴必须拿到 shell 图标而不是一直用兜底线条。
            var iconDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < iconDeadline && manyTiles.All(folder => folder.Icon is null))
                await Task.Delay(100);
            Check(manyTiles.Count(folder => folder.Icon is not null) > 0,
                $"Subfolder tiles load real shell icons ({manyTiles.Count(folder => folder.Icon is not null)}/{manyTiles.Count})");
            card.UpdateLayout();
            Check(Math.Abs(card.ActualHeight - sizeWithItems.ActualHeight) < 1
                  && Math.Abs(card.ActualWidth - sizeWithItems.ActualWidth) < 1,
                $"A folder with 30 subfolders keeps exactly the same card size "
                + $"({card.ActualHeight:F0}x{card.ActualWidth:F0})");
            CaptureDock(card, Math.Max(120, card.ActualWidth), Math.Max(80, card.ActualHeight),
                Path.Combine(output, "dock-folders-many.png"), Color.FromRgb(0x2B, 0x3A, 0x52));

            // 回 STM32 并点击一个二级磁贴：直接打开该子目录，不再下钻。
            rootList.SelectedItem = stm;
            await Drain();
            level2 = await Tiles();
            string? opened = null;
            dock.FolderOpenRequested += path => opened = path;
            var docs = level2.First(folder => folder.Name == "docs");
            open.Invoke(dock, new object[] { new Button { DataContext = docs }, new RoutedEventArgs() });
            Check(opened == docs.Path, "Clicking a subfolder opens it in Explorer");
            Check(ReferenceEquals(rootList.SelectedItem, stm), "Opening a subfolder keeps the first-level selection");

            typeof(RunningDockWindow).GetMethod("CloseFoldersFlyout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dock, null);
            await Drain();
            Check(!flyout.IsOpen, "Leaving the card closes it again");

            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        finally { dock.Close(); }
    }

    private static void CaptureDock(FrameworkElement element, double width, double height, string path, Color backdropColor)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height),
            96, 96, PixelFormats.Pbgra32);
        // 用给定底色当壁纸，才能看出 Dock 的透明度。
        var backdrop = new DrawingVisual();
        using (var ctx = backdrop.RenderOpen())
            ctx.DrawRectangle(new SolidColorBrush(backdropColor), null, new Rect(0, 0, width, height));
        bitmap.Render(backdrop);
        bitmap.Render(element);
        var scaled = new TransformedBitmap(bitmap, new ScaleTransform(2, 2));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(scaled));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"  已保存 {path}");
    }

    /// <summary>可见像素的宽度占整幅位图的比例，用来判断各图标视觉宽度是否一致。</summary>
    private static double InkSpanWidth(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var left = converted.PixelWidth;
        var right = -1;
        for (var y = 0; y < converted.PixelHeight; y++)
        for (var x = 0; x < converted.PixelWidth; x++)
        {
            if (pixels[y * stride + x * 4 + 3] < 24) continue;
            if (x < left) left = x;
            if (x > right) right = x;
        }
        return right < left ? 0 : (right - left + 1) / (double)converted.PixelWidth;
    }
}
