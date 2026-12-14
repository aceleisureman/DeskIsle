using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Services;

internal static partial class Program
{
    /// <summary>
    /// Dock 图标尺寸归一化：各图标画布相同但图形留白不同，
    /// 必须裁到可见内容外接正方形，否则全幅方块图看起来大、圆形图看起来小。
    /// </summary>
    private static void VerifyIconNormalization()
    {
        // 构造三种典型图标：全幅方块、四周留白的圆形、只有中央小图形。
        var full = MakeIcon(64, (_, _, _) => true);
        var circle = MakeIcon(64, (x, y, w) =>
        {
            double dx = x - (w - 1) / 2.0, dy = y - (w - 1) / 2.0;
            return dx * dx + dy * dy <= (w * 0.38) * (w * 0.38);
        });
        var padded = MakeIcon(64, (x, y, w) => x >= 16 && x < w - 16 && y >= 16 && y < w - 16);

        var fullInk = InkRatio(full);
        var circleInk = InkRatio(circle);
        var paddedInk = InkRatio(padded);
        Check(circleInk < 0.75, $"Circle icon starts with padding ({circleInk:0.00} ink ratio)");
        Check(paddedInk < 0.3, $"Padded icon starts with large padding ({paddedInk:0.00} ink ratio)");

        var normalized = new[] { full, circle, padded }.Select(icon => AppIconFrames.Normalize(icon)!).ToArray();
        var ratios = normalized.Select(icon => InkRatio((BitmapSource)icon)).ToArray();
        var inkWidths = normalized.Select(icon => InkWidth((BitmapSource)icon)).ToArray();
        Console.WriteLine("  归一化前后可见内容占比："
            + string.Join("  ", new[] { fullInk, circleInk, paddedInk }
                .Zip(ratios, (before, after) => $"{before:0.00}→{after:0.00}")));
        Console.WriteLine($"  归一化后可见宽度：{string.Join(" / ", inkWidths.Select(value => value.ToString("0.00")))}");

        // 圆形图标的四角必然透明，面积占比不能作为判据；统一的是“可见图形的外接宽度”。
        Check(inkWidths.Max() - inkWidths.Min() < 0.05,
            "Every normalized icon spans the same visible width, so all glyphs share one visual size");
        Check(normalized.All(icon => icon is BitmapSource { PixelWidth: var w, PixelHeight: var h } && w == h),
            "Normalized icons are square, so circular and square glyphs share one diameter");
        Check(ratios[2] > 0.9, "A padded icon is trimmed to its content instead of keeping its margins");

        // 全幅图标没有留白，不应被改动。
        Check(ReferenceEquals(AppIconFrames.Normalize(full), full),
            "A full-bleed icon is returned unchanged instead of being cropped for no reason");

        // 纯透明图不能产出空位图。
        var blank = MakeIcon(64, (_, _, _) => false);
        Check(AppIconFrames.Normalize(blank) is not null, "A fully transparent icon does not produce a null frame");

        // 真实应用图标：读取几个本机 exe 的 Shell 图标并归一化。
        var probe = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Windows\System32\notepad.exe",
            @"C:\Windows\System32\calc.exe",
        };
        var real = probe.Select(path => (Path: path, Icon: SystemStartAppCatalog.GetIcon(path)))
            .Where(pair => pair.Icon is not null).ToArray();
        if (real.Length > 0)
        {
            var frames = real.Select(pair => AppIconFrames.Normalize(pair.Icon)).ToArray();
            Check(frames.All(frame => frame is not null), "Real shell icons all normalize successfully");
            foreach (var (path, _) in real)
                Console.WriteLine($"  真实图标 {Path.GetFileName(path)} 归一化通过");
        }
        else
        {
            Console.WriteLine("  （本机未找到用于验证的真实 exe 图标，跳过实机部分）");
        }
    }

    /// <summary>按判定函数生成一张方形图标，未命中的像素保持透明。</summary>
    private static BitmapSource MakeIcon(int size, Func<int, int, int, bool> inked)
    {
        var stride = size * 4;
        var pixels = new byte[stride * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            if (!inked(x, y, size)) continue;
            var offset = y * stride + x * 4;
            pixels[offset] = 60;      // B
            pixels[offset + 1] = 120; // G
            pixels[offset + 2] = 220; // R
            pixels[offset + 3] = 255; // A
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>可见像素占整幅位图的比例；归一化后应接近 1。</summary>
    private static double InkRatio(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var visible = 0;
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] >= 24) visible++;
        return visible / (double)(converted.PixelWidth * converted.PixelHeight);
    }

    /// <summary>可见像素的宽度占整幅位图的比例；归一化后各图标应一致。</summary>
    private static double InkWidth(BitmapSource bitmap)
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
