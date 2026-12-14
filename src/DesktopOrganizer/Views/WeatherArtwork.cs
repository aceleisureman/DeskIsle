using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace DesktopOrganizer.Views;

// 一套矢量图同时用于主温度、日期条与逐小时图，切换日期时复用冻结的 DrawingImage。
internal static class WeatherArtwork
{
    private enum Kind { Sun, Moon, SunCloud, MoonCloud, Cloud, Rain, Snow, Storm, Fog, Unknown }
    private static readonly Dictionary<Kind, DrawingImage> Images = Enum.GetValues<Kind>().ToDictionary(k => k, Draw);

    internal static ImageSource ImageFor(string? symbol, string? description) =>
        ImageFor(symbol, description, SystemParameters.HighContrast);

    /// <summary>
    /// <paramref name="highContrast"/> 由调用方在 UI 线程取好快照再传进来；
    /// 后台线程准备渲染数据时不再触碰 SystemParameters 这组界面相关的静态属性。
    /// </summary>
    internal static ImageSource ImageFor(string? symbol, string? description, bool highContrast)
    {
        if (!highContrast) return Images[Classify(symbol, description)];
        var pen = new Pen(System.Windows.SystemColors.WindowTextBrush, 1.7)
            { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var image = new DrawingImage(new GeometryDrawing(null, pen, WeatherPage.Glyph(symbol ?? "", description ?? "")));
        if (image.CanFreeze) image.Freeze();
        return image;
    }
    internal static FrameworkElement Make(string? symbol, string? description, double size) =>
        new Image { Source = ImageFor(symbol, description), Width = size, Height = size, Stretch = Stretch.Uniform, IsHitTestVisible = false };

    private static Kind Classify(string? symbol, string? text)
    {
        text ??= "";
        bool night = symbol?.StartsWith('n') == true;
        if (text.Contains('雷')) return Kind.Storm;
        if (text.Contains('雪') || text.Contains('冰')) return Kind.Snow;
        if (text.Contains('雨')) return Kind.Rain;
        if (text.Contains('雾') || text.Contains('霾') || text.Contains('沙') || text.Contains('尘')) return Kind.Fog;
        var group = symbol is { Length: >= 4 } && int.TryParse(symbol.AsSpan(1), out var code) ? code / 100 : -1;
        if (group is 1 or 2 || text.Contains("晴间") || text.Contains("局部多云")) return night ? Kind.MoonCloud : Kind.SunCloud;
        if (text.Contains('阴') || text.Contains('云') || group is 3 or 4) return Kind.Cloud;
        if (text.Contains('晴') || group == 0) return night ? Kind.Moon : Kind.Sun;
        return group switch { 5 => Kind.Fog, >= 6 and <= 9 => Kind.Rain, _ => Kind.Unknown };
    }

    private static Color C(uint v) => Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
    private static Brush Gradient(uint top, uint bottom) => new LinearGradientBrush(C(top), C(bottom), 90);
    private static Pen Stroke(uint color, double width) => new(new SolidColorBrush(C(color)), width)
        { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
    private static DrawingImage Draw(Kind k)
    {
        var drawing = new DrawingGroup();
        using (var d = drawing.Open())
        {
            d.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, 48, 38));
            bool alone = k is Kind.Sun or Kind.Moon;
            if (k is Kind.Sun or Kind.SunCloud)
                d.DrawEllipse(Gradient(0xFFDC59, 0xFF9B22), null, alone ? new Point(24, 19) : new Point(32, 12),
                    alone ? 12 : 9, alone ? 12 : 9);
            if (k is Kind.Moon or Kind.MoonCloud)
                d.DrawGeometry(Gradient(0xFFF1A2, 0xE9AC3D), null, Geometry.Parse(alone
                    ? "M27 5C16 5 11 13 12 21C13 32 27 38 36 27C25 29 17 17 27 5Z"
                    : "M34 2C25 4 22 11 25 17C28 23 35 24 40 18C31 18 28 11 34 2Z"));
            if (!alone && k != Kind.Unknown)
            {
                if (k == Kind.Cloud) d.DrawGeometry(Gradient(0xC4D5EE, 0x829FCA), null, Geometry.Parse(
                    "M18 24C11 24 10 16 16 14C17 6 29 5 32 13C41 11 46 23 36 24Z"));
                d.DrawGeometry(Gradient(0xF5FAFF, k is Kind.Rain or Kind.Storm ? 0x91ABD7u : 0xA7C6E9u),
                    Stroke(0x9AB7DC, 0.7),
                    Geometry.Parse("M10 27C3 27 1 19 8 16C9 9 19 6 24 13C27 12 31 13 33 16C42 15 45 26 36 27Z"));
            }
            if (k == Kind.Rain)
            {
                var pen = Stroke(0x56AEFF, 2.6);
                d.DrawGeometry(null, pen, Geometry.Parse("M14 29L12 33 M23 30L20 35 M32 29L30 33"));
            }
            if (k == Kind.Storm) d.DrawGeometry(Gradient(0xFFEB72, 0xFFAE3D), null, Geometry.Parse("M23 22L17 32H22L19 37L31 26H25L28 22Z"));
            if (k == Kind.Snow) d.DrawGeometry(null, Stroke(0x62BCFA, 1.8), Geometry.Parse("M15 29V35 M12.4 30.5L17.6 33.5 M17.6 30.5L12.4 33.5 M29 29V35 M26.4 30.5L31.6 33.5 M31.6 30.5L26.4 33.5"));
            if (k == Kind.Fog) d.DrawGeometry(null, Stroke(0x9BB1D1, 2.2), Geometry.Parse("M8 30H32 M16 34H37"));
            if (k == Kind.Unknown) d.DrawGeometry(null, Stroke(0xA4B4CA, 2), Geometry.Parse("M17 19H31"));
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
}
