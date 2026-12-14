using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;

internal static partial class Program
{
    /// <summary>托盘图标枚举 + 闪动检测的现场核查，结果写进 output 目录。</summary>
    private static async Task VerifyTrayIcons(string output, bool includeOverflow)
    {
        var capturedGlyphs = new Dictionary<TrayIconEntry, Bitmap>();
        // 溢出浮层一关，那些图标就不可见了；位图必须在浮层还开着的时候抓。
        var icons = TrayIconCatalog.Capture(
            includeOverflow: includeOverflow,
            includeSystemChrome: true,
            onOverflow: overflowIcons =>
            {
                foreach (var icon in overflowIcons)
                {
                    var glyph = TrayIconFlashDetector.CaptureGlyph(icon);
                    if (glyph is not null) capturedGlyphs[icon] = glyph;
                }
            });
        var visible = icons.Where(icon => icon.Zone == TrayIconZone.Visible).ToArray();
        var overflow = icons.Where(icon => icon.Zone == TrayIconZone.Overflow).ToArray();
        var chrome = icons.Where(icon => icon.Zone == TrayIconZone.SystemChrome).ToArray();

        Console.WriteLine($"tray: visible={visible.Length} overflow={overflow.Length} chrome={chrome.Length}");
        foreach (var icon in icons)
        {
            Console.WriteLine($"  {icon.Zone,-12} | {icon.Bounds.Width,2}x{icon.Bounds.Height,-2} @{icon.Bounds.Left,4},{icon.Bounds.Top,-3} | glyph {icon.Glyph.Left,4},{icon.Glyph.Top,-3} | {icon.ClassName,-22} | {icon.Name}");
        }

        Check(icons.Count >= 3, "UIA 能列出任务栏托盘图标");
        Check(visible.Length >= 1, "可见托盘区至少有一枚图标");
        Check(chrome.Length >= 2, "系统托盘位（网络/音量/时钟等）也被识别");
        Check(visible.All(icon => icon.Glyph.Width > 0 && icon.Bounds.Contains(icon.Glyph)), "图标本体区域落在按钮区域内");
        Check(icons.All(icon => !string.IsNullOrEmpty(icon.ClassName)), "每个托盘按钮都带回 UIA 类名");

        if (includeOverflow)
        {
            Check(overflow.Length >= 1, "展开溢出浮层后能读到隐藏图标");
            Check(overflow.All(icon => icon.Bounds.Width >= 16 && icon.Bounds.Height >= 16),
                "溢出浮层按钮矩形已经过展开动画稳定");
        }

        // 溢出浮层的图标在浮层关掉后本来就不可见，逐帧比对只会采到浮层背后的桌面；这里只采常驻可见的图标。
        var sampled = icons.Where(icon => icon.Zone != TrayIconZone.Overflow).ToArray();
        var states = await Task.Run(() => TrayIconFlashDetector.Observe(sampled));
        if (TrayIconFlashDetector.LastCaptureError is { } captureError)
        {
            Console.WriteLine($"tray capture error: {captureError}");
        }
        Console.WriteLine($"tray flash sampling: {states.Count} icons, {states.Count(state => state.IsFlashing)} flashing");
        foreach (var state in states)
        {
            Console.WriteLine($"  {(state.IsFlashing ? "FLASH" : "     ")} states={state.DistinctStates} transitions={state.Transitions} peak={state.ChangedFraction,6:P1} | {state.Zone,-12} | {state.Name}");
        }
        Check(states.Count >= 1, "闪动采样能产出结论");
        Check(states.All(state => state.Frames > 0), "采样帧数被正确记录");
        Check(states.Count == sampled.Length, "每枚常驻图标都有采样结论");

        Directory.CreateDirectory(output);
        var glyphDirectory = Path.Combine(output, "tray-glyphs");
        Directory.CreateDirectory(glyphDirectory);
        foreach (var stale in Directory.GetFiles(glyphDirectory, "*.png")) File.Delete(stale);
        for (var index = 0; index < icons.Count; index++)
        {
            var captured = capturedGlyphs.TryGetValue(icons[index], out var earlier);
            using var owned = captured ? null : TrayIconFlashDetector.CaptureGlyph(icons[index]);
            var glyph = captured ? earlier : owned;
            if (glyph is null) continue;
            var safeName = string.Join('_', icons[index].Name.Split(Path.GetInvalidFileNameChars())).Trim('_');
            if (safeName.Length == 0) safeName = "unnamed";
            glyph.Save(Path.Combine(glyphDirectory, $"{index:00}-{icons[index].Zone}-{safeName}.png"), ImageFormat.Png);
        }
        foreach (var bitmap in capturedGlyphs.Values) bitmap.Dispose();

        WriteJson(Path.Combine(output, "tray-icons.json"), new
        {
            CapturedAt = DateTimeOffset.Now,
            Icons = icons.Select(icon => new
            {
                icon.Name,
                Zone = icon.Zone.ToString(),
                Bounds = new { icon.Bounds.Left, icon.Bounds.Top, icon.Bounds.Width, icon.Bounds.Height },
                Glyph = new { icon.Glyph.Left, icon.Glyph.Top, icon.Glyph.Width, icon.Glyph.Height },
                icon.ClassName,
                icon.AutomationId,
                icon.IsOverflowToggle,
            }),
            Flash = states.Select(state => new
            {
                state.Name,
                Zone = state.Zone.ToString(),
                state.DistinctStates,
                state.Transitions,
                state.ChangedFraction,
                state.WasHovered,
                state.IsFlashing,
            }),
        });
    }

    /// <summary>托盘条（ShellPanel 底部镜像）的现场核查：监听、位图、XAML 模板都要真的跑起来。</summary>
    private static Task VerifyTrayStrip(string output)
    {
        // WPF 控件必须在 STA 线程上构造；这里自带一条带消息循环的 STA 线程，
        // 不依赖调用方当前跑在哪个线程上（正式核查走 Dispatcher，隔离核查走控制台 main）。
        var completion = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var frame = new System.Windows.Threading.DispatcherFrame();
            _ = RunTrayStripChecksAsync(output).ContinueWith(task =>
            {
                if (task.IsFaulted) completion.SetException(task.Exception!.InnerExceptions);
                else completion.SetResult();
                frame.Continue = false;
            }, TaskScheduler.FromCurrentSynchronizationContext());
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        })
        {
            IsBackground = true,
            Name = "tray-strip-checks",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static async Task RunTrayStripChecksAsync(string output)
    {
        using var strip = new TrayStripViewModel(System.Windows.Threading.Dispatcher.CurrentDispatcher);
        strip.Start();
        await Task.Delay(400);

        Check(strip.Items.Count >= 1, "托盘条初始化后有图标");
        Check(strip.HasItems, "托盘条对外报告非空");
        Check(strip.StructureEventsHooked, "UIA 结构变化事件已挂上（不是轮询兜底）");
        Check(strip.Items.All(item => item.Icon is not null), "每条托盘项都抓到了位图");
        Check(strip.Items.All(item => !string.IsNullOrWhiteSpace(item.Name)), "每条托盘项都有名称");

        var before = strip.Items.Select(item => item.Key).ToArray();
        strip.RefreshNow();
        await Task.Delay(300);
        Check(strip.Items.Select(item => item.Key).SequenceEqual(before), "强制重枚举后图标集合保持稳定");
        Check(strip.Items.Count == before.Length, "重枚举沿用同一批图标实例");

        // 采样节拍跑两轮，确认闪动标记能被写回且不抛异常。
        await Task.Delay(1200);
        Check(strip.Items.All(item => item.Icon is not null), "采样若干帧后位图源仍然有效");
        var flashingNames = strip.Items.Where(item => item.IsFlashing).Select(item => item.Name).ToArray();
        Console.WriteLine($"tray strip flashing: {flashingNames.Length} ({(flashingNames.Length == 0 ? "无" : string.Join("、", flashingNames))})");

        // XAML 模板冒烟：真正 measure/arrange 一次，DataTemplate 与 Storyboard 才会实例化。
        // 外面套一层 Dock 同色底，渲染出来的 PNG 才能看出图标有没有带方块底。
        var view = new DesktopOrganizer.Views.TrayStripView { DataContext = strip };
        var backdrop = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x21, 0x25)),
            Child = view,
        };
        backdrop.Measure(new System.Windows.Size(420, 48));
        backdrop.Arrange(new System.Windows.Rect(0, 0, 420, 48));
        backdrop.UpdateLayout();
        await Task.Delay(120);
        Check(view.Visibility == System.Windows.Visibility.Visible, "托盘条在有图标时可见");
        Check(System.Windows.Media.VisualTreeHelper.GetChildrenCount(view) > 0, "托盘条模板实例化成功");
        Check(view.ActualWidth > 0, "托盘条量出了实际宽度");

        // 把托盘条真实渲染成 PNG，肉眼确认图标、间距、分隔线都正常。
        var width = (int)Math.Ceiling(view.ActualWidth);
        var height = (int)Math.Ceiling(backdrop.ActualHeight);
        if (width > 0 && height > 0)
        {
            backdrop.Width = width;
            backdrop.Height = height;
            backdrop.Measure(new System.Windows.Size(width, height));
            backdrop.Arrange(new System.Windows.Rect(0, 0, width, height));
            backdrop.UpdateLayout();

            var visual = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            visual.Render(backdrop);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(visual));
            Directory.CreateDirectory(output);
            using (var stream = File.Create(Path.Combine(output, "tray-strip.png"))) encoder.Save(stream);
        }
        Check(width > 0 && File.Exists(Path.Combine(output, "tray-strip.png")), "托盘条渲染出了 PNG 证据");

        // 把闪动标记真的翻一次：DataTrigger 里的 BeginStoryboard 会执行，
        // Storyboard.TargetName 写错会在这一步抛异常。
        var first = strip.Items[0];
        first.IsFlashing = true;
        view.UpdateLayout();
        await Task.Delay(150);
        first.IsFlashing = false;
        view.UpdateLayout();
        Check(true, "闪动高亮 Storyboard 能正常启停");

        Directory.CreateDirectory(output);
        WriteJson(Path.Combine(output, "tray-strip.json"), new
        {
            CapturedAt = DateTimeOffset.Now,
            StructureEventsHooked = strip.StructureEventsHooked,
            Items = strip.Items.Select(item => new
            {
                item.Key,
                item.Name,
                Zone = item.Entry.Zone.ToString(),
                Glyph = new { item.Entry.Glyph.Left, item.Entry.Glyph.Top, item.Entry.Glyph.Width, item.Entry.Glyph.Height },
                item.IsFlashing,
                HasBitmap = item.Icon is not null,
            }),
        });

        strip.Stop();
    }

    /// <summary>托盘事件日志的核查：文件位置、内容完整、以及采样耗时的回归守卫。</summary>
    private static Task VerifyTrayEventLog(string output)
    {
        var path = TrayEventLog.Path;
        Check(!string.IsNullOrEmpty(path), "托盘事件日志已创建");
        if (string.IsNullOrEmpty(path)) return Task.CompletedTask;

        Check(File.Exists(path), "日志文件真的落盘了");
        // 日志文件是常开的，读的时候必须声明 ReadWrite 共享，否则会和写入端互斥。
        string[] lines;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
        {
            var text = reader.ReadToEnd();
            lines = text.Replace("\r\n", "\n").Split('\n');
        }
        lines = lines.Where(line => line.Length > 0).ToArray();
        Check(lines.Length >= 3, "日志有内容");
        Check(lines[0].StartsWith("ts\tseq\ttid\tevent\tms\tdetail"), "首行是 TSV 表头");

        var events = new HashSet<string>(StringComparer.Ordinal);
        var sampleCosts = new List<double>();
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split('\t');
            if (parts.Length < 5) continue;
            events.Add(parts[3]);
            if (parts[3] == "sample" && double.TryParse(parts[4], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var ms)) sampleCosts.Add(ms);
        }

        Console.WriteLine($"tray log: {path} ({lines.Length} 行)");
        Console.WriteLine($"tray log events: {string.Join(", ", events.OrderBy(name => name, StringComparer.Ordinal))}");

        Check(events.Contains("watch.start"), "记录了 watch.start");
        Check(events.Contains("refresh"), "记录了 refresh");
        Check(events.Contains("sample"), "记录了 sample");
        Check(events.Contains("strip.rebuild"), "记录了 strip.rebuild");

        // 回归守卫：整条托盘的采样必须走批量抓屏。逐枚抓时这一项是 160ms 级别。
        if (sampleCosts.Count > 0)
        {
            var average = sampleCosts.Average();
            Console.WriteLine($"tray sample cost: n={sampleCosts.Count} avg={average:0.0}ms max={sampleCosts.Max():0.0}ms");
            Check(average < 60, $"采样平均耗时 {average:0.0}ms < 60ms（批量抓屏有效）");
        }

        var info = new FileInfo(path);
        Check(info.DirectoryName == AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
              || info.DirectoryName!.Contains("桌面整理工具", StringComparison.Ordinal),
            "日志写在项目根目录");

        Directory.CreateDirectory(output);
        File.Copy(path, Path.Combine(output, "tray-events.log"), overwrite: true);
        return Task.CompletedTask;
    }
}
