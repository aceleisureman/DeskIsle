using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.CompilerServices;

namespace DesktopOrganizer.Services;

internal static class AppIconPixels
{
    private sealed record Inspection(bool Visible, bool Light);
    private static readonly ConditionalWeakTable<BitmapSource, Inspection> Cache = new();

    // 返回是否有可见轮廓、可见像素是否主要为浅色；空白位图不能作为成功结果缓存。
    internal static (bool Visible, bool Light) Inspect(ImageSource? source)
    {
        if (source is not BitmapSource bitmap) return (source is not null, false);
        // 冻结图像内容不会变化；复用像素分析，避免滚动复用卡片时反复复制位图。
        if (!bitmap.IsFrozen) return InspectBitmap(bitmap);
        var result = Cache.GetValue(bitmap, image =>
        {
            var inspected = InspectBitmap(image);
            return new Inspection(inspected.Visible, inspected.Light);
        });
        return (result.Visible, result.Light);
    }

    private static (bool Visible, bool Light) InspectBitmap(BitmapSource bitmap)
    {
        try
        {
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            var stride = checked(converted.PixelWidth * 4);
            var pixels = new byte[checked(stride * converted.PixelHeight)];
            converted.CopyPixels(pixels, stride, 0);
            var visible = 0;
            var light = 0;
            var variation = false;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] > 24)
                {
                    visible++;
                    if (pixels[i] > 195 && pixels[i + 1] > 195 && pixels[i + 2] > 195) light++;
                }
                if (i > 0 && (pixels[i] != pixels[0] || pixels[i + 1] != pixels[1]
                    || pixels[i + 2] != pixels[2] || pixels[i + 3] != pixels[3])) variation = true;
            }
            return (visible > 2 && variation, visible > 0 && light > visible * 0.7);
        }
        catch { return (false, false); }
    }
}
