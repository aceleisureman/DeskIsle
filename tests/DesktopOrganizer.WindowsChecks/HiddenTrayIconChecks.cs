using System.IO;
using System.Windows;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;

internal static partial class Program
{
    /// <summary>
    /// 隐藏（溢出）托盘图标：能读到、能进 Dock 图标条、但不参与闪动采样。
    /// 最后一条是关键——溢层收起后隐藏图标的坐标指向背后的桌面，
    /// 采到的像素和图标无关，参与采样只会误报“闪动”。
    /// </summary>
    private static async Task VerifyHiddenTrayIcons(string output)
    {
        using var strip = new TrayStripViewModel(System.Windows.Threading.Dispatcher.CurrentDispatcher);
        strip.Start();

        // 首次启动带 includeOverflow，等采集完成（要展开原生浮层，比平时慢）。
        for (var attempt = 0; attempt < 60 && strip.Items.Count == 0; attempt++)
        {
            await Task.Delay(100);
            await Drain();
        }
        await Task.Delay(600);
        await Drain();

        var all = strip.Items.ToArray();
        var hidden = all.Where(item => item.IsHidden).ToArray();
        var visible = all.Where(item => !item.IsHidden && !item.IsSystemChrome).ToArray();

        Console.WriteLine($"图标条：合计={all.Length} 常驻={visible.Length} 隐藏={hidden.Length}");
        foreach (var item in hidden.Take(12))
            Console.WriteLine($"  隐藏：{item.Name}");

        Check(all.Length > 0, "图标条有内容");
        Check(visible.Length > 0, $"常驻图标被读到（{visible.Length} 个）");
        Check(hidden.Length > 0, $"隐藏图标被读到（{hidden.Length} 个）");

        // 隐藏图标必须有名字——点击时靠名字在浮层里重新定位，没名字就点不准。
        Check(hidden.All(item => !string.IsNullOrWhiteSpace(item.Name)), "每个隐藏图标都有名称（可用于重定位）");
        Check(hidden.All(item => item.Icon is not null), "每个隐藏图标都抓到了位图");

        // 隐藏图标不参与采样：等几拍之后它们不应出现闪动标记。
        await Task.Delay(1500);
        await Drain();
        var flashingHidden = strip.Items.Where(item => item.IsHidden && item.IsFlashing).ToArray();
        Console.WriteLine($"隐藏图标中被判定闪动的：{flashingHidden.Length}");
        Check(flashingHidden.Length == 0, "隐藏图标不参与闪动采样（溢层坐标已失效，采样只会读到背后桌面）");

        Directory.CreateDirectory(output);
        WriteJson(Path.Combine(output, "hidden-tray-icons.json"), new
        {
            CapturedAt = DateTimeOffset.Now,
            Total = all.Length,
            Visible = visible.Length,
            Hidden = hidden.Length,
            HiddenNames = hidden.Select(item => item.Name).ToArray(),
            HiddenFlashing = flashingHidden.Length,
        });

        strip.Stop();
    }
}
