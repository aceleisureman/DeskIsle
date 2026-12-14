using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Services;

/// <summary>
/// Dock 图标尺寸归一化。
/// 各应用的图标画布大小相同，但实际可见图形周围留的透明边距差别很大：
/// 全幅方块图标（VS Code、微信）看起来偏大，带留白的图标（OpenAI、Chrome 圆形）看起来偏小。
/// 这里按可见像素的外接矩形裁掉留白，使每个图标进入 Dock 后视觉尺寸一致。
/// </summary>
internal static class AppIconFrames
{
    // 低于该 alpha 的像素视为留白：抗锯齿边缘常有一圈很淡的半透明像素。
    private const byte AlphaFloor = 24;

    /// <summary>把图标裁到可见内容的外接正方形；无法判断时返回原图。</summary>
    internal static ImageSource? Normalize(ImageSource? source)
    {
        if (source is not BitmapSource bitmap || !bitmap.IsFrozen) return source;
        try
        {
            var width = bitmap.PixelWidth;
            var height = bitmap.PixelHeight;
            if (width < 8 || height < 8) return source;
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            var stride = checked(width * 4);
            var pixels = new byte[checked(stride * height)];
            converted.CopyPixels(pixels, stride, 0);

            if (!TryFindBounds(pixels, width, height, stride, out var left, out var top, out var right, out var bottom))
                return source;
            // 几乎没有留白：保持原图，避免为 1 像素差异做一次裁剪。
            if (left <= 1 && top <= 1 && right >= width - 2 && bottom >= height - 2) return source;

            // 取外接正方形，让裁出来的位图本身是方的；圆形与方形图标的直径/边长因此可比。
            var side = Math.Max(right - left + 1, bottom - top + 1);
            var centerX = (left + right + 1) / 2.0;
            var centerY = (top + bottom + 1) / 2.0;
            var x = (int)Math.Round(centerX - side / 2.0);
            var y = (int)Math.Round(centerY - side / 2.0);
            // 正方形可能超出原位图；用裁剪区域与位图求交，再把结果补成正方形画布不现实，
            // 因此这里把越界的部分收进原位图内，宁可留一点边也不产生透明缺口。
            x = Math.Clamp(x, 0, Math.Max(0, width - side));
            y = Math.Clamp(y, 0, Math.Max(0, height - side));
            side = Math.Min(side, Math.Min(width - x, height - y));
            if (side < 8) return source;

            var cropped = new CroppedBitmap(bitmap, new Int32Rect(x, y, side, side));
            cropped.Freeze();
            return cropped;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or OverflowException)
        {
            return source;
        }
    }

    /// <summary>找出 alpha 超过阈值的像素包围盒。</summary>
    private static bool TryFindBounds(byte[] pixels, int width, int height, int stride,
        out int left, out int top, out int right, out int bottom)
    {
        left = width;
        top = height;
        right = -1;
        bottom = -1;
        for (var y = 0; y < height; y++)
        {
            var row = y * stride;
            for (var x = 0; x < width; x++)
            {
                if (pixels[row + x * 4 + 3] < AlphaFloor) continue;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
            }
        }
        return right >= left && bottom >= top;
    }
}
