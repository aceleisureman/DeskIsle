using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
// UseWindowsForms 让 System.Drawing / System.Windows.Forms 进入全局 using，同名类型必须显式指向 WPF。
using Ellipse = System.Windows.Shapes.Ellipse;
using Path = System.Windows.Shapes.Path;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace DesktopOrganizer.Views;

/// <summary>
/// 详细信息卡片右侧的指示图形。XAML 只声明载体，几何与配色在这里按 Progress 生成，
/// 这样弧长、趋势线、罗盘指针、月相圆都能跟随真实数值，而不是固定装饰。
/// </summary>
internal static class WeatherDetailVisuals
{
    private const double Width = 76;
    // 加入可视树后从天气页取色；页面更换资源（浅色 / 深色 / 透明度）时，已有图形随之更新。
    private static T Paint<T>(T item, DependencyProperty property, string key = "WeatherSecondary") where T : FrameworkElement
    {
        item.SetResourceReference(property, key);
        return item;
    }

    /// <summary>在卡片模板生成后，把对应图形画进宿主 Canvas。</summary>
    internal static void Draw(FrameworkElement root, WeatherDetail? detail)
    {
        var canvas = Find<Canvas>(root, "DetailVisualHost");
        if (canvas is null) return;
        canvas.Children.Clear();
        if (detail is null || detail.Visual == DetailVisual.None || !double.IsFinite(detail.Progress)) return;
        var progress = Math.Clamp(detail.Progress, 0, 1);
        switch (detail.Visual)
        {
            case DetailVisual.Trend: AppendTrend(canvas, progress); break;
            case DetailVisual.Gauge:
            case DetailVisual.Arc: AppendArc(canvas, progress); break;
            case DetailVisual.Bar: AppendBar(canvas, progress); break;
            case DetailVisual.Compass: AppendCompass(canvas, progress); break;
            case DetailVisual.SunPath: AppendSunPath(canvas); break;
            case DetailVisual.MoonPhase: AppendMoon(canvas, progress, detail.Value); break;
        }
    }

    private static void AppendTrend(Canvas canvas, double progress)
    {
        var change = (progress - 0.5) * 24;
        var startY = 20 + change / 2;
        var endY = 20 - change / 2;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(8, startY), false, false);
            ctx.BezierTo(new Point(28, startY), new Point(Width - 28, endY), new Point(Width - 10, endY), true, false);
        }
        geometry.Freeze();
        canvas.Children.Add(Paint(new Path
        {
            Data = geometry, StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        }, Shape.StrokeProperty));
        // 末端小圆点，与 Windows 天气的趋势线端点一致。
        var dot = Paint(new Ellipse { Width = 7, Height = 7, StrokeThickness = 2 }, Shape.FillProperty);
        dot.SetResourceReference(Shape.StrokeProperty, "WeatherSurface");
        Canvas.SetLeft(dot, Width - 10 - 3.5);
        Canvas.SetTop(dot, endY - 3.5);
        canvas.Children.Add(dot);
    }

    private static void AppendArc(Canvas canvas, double progress)
    {
        const double radius = 15, cx = Width - 20, cy = 20;
        canvas.Children.Add(Paint(new Path
        {
            Data = Arc(cx, cy, radius, 0, 1),
            StrokeThickness = 3.4,
        }, Shape.StrokeProperty, "WeatherTrack"));
        if (progress <= 0) return;
        canvas.Children.Add(Paint(new Path
        {
            Data = Arc(cx, cy, radius, 0, progress),
            StrokeThickness = 3.4,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        }, Shape.StrokeProperty));
    }

    /// <summary>270° 表盘：从 135° 起顺时针扫 270°，与 Windows 天气的弧形指示一致。</summary>
    private static Geometry Arc(double cx, double cy, double radius, double from, double to)
    {
        const double startDeg = 135, sweepDeg = 270;
        var a0 = (startDeg + sweepDeg * from) * Math.PI / 180;
        var a1 = (startDeg + sweepDeg * to) * Math.PI / 180;
        var p0 = new Point(cx + radius * Math.Cos(a0), cy + radius * Math.Sin(a0));
        var p1 = new Point(cx + radius * Math.Cos(a1), cy + radius * Math.Sin(a1));
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(p0, false, false);
            ctx.ArcTo(p1, new Size(radius, radius), 0, sweepDeg * (to - from) > 180,
                SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static void AppendBar(Canvas canvas, double progress)
    {
        const double barWidth = 62;
        var track = Paint(new Border { Width = barWidth, Height = 5, CornerRadius = new CornerRadius(3) },
            Border.BackgroundProperty, "WeatherTrack");
        Canvas.SetLeft(track, 2);
        Canvas.SetTop(track, 17);
        canvas.Children.Add(track);
        if (progress <= 0) return;
        var fill = Paint(new Border { Width = barWidth * progress, Height = 5, CornerRadius = new CornerRadius(3) },
            Border.BackgroundProperty);
        Canvas.SetLeft(fill, 2);
        Canvas.SetTop(fill, 17);
        canvas.Children.Add(fill);
    }

    private static void AppendCompass(Canvas canvas, double bearingFraction)
    {
        const double cx = Width - 22, cy = 20, radius = 16;
        var ring = Paint(new Ellipse { Width = radius * 2, Height = radius * 2, StrokeThickness = 1.4 },
            Shape.StrokeProperty, "WeatherTrack");
        Canvas.SetLeft(ring, cx - radius);
        Canvas.SetTop(ring, cy - radius);
        canvas.Children.Add(ring);
        // 实况给出的来向：正北为 0°，顺时针增加。没有方位时构建器只提供风速条。
        var angle = bearingFraction * 2 * Math.PI;
        double dx = Math.Sin(angle), dy = -Math.Cos(angle);
        Point At(double along, double side = 0) => new(cx + along * dx - side * dy, cy + along * dy + side * dx);
        var needle = new StreamGeometry();
        using (var ctx = needle.Open())
        {
            ctx.BeginFigure(At(-7), false, false);
            ctx.LineTo(At(11), true, false);
            ctx.BeginFigure(At(6, -3), false, false);
            ctx.LineTo(At(11), true, false);
            ctx.LineTo(At(6, 3), true, false);
        }
        needle.Freeze();
        canvas.Children.Add(Paint(new Path
        {
            Data = needle, StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        }, Shape.StrokeProperty));
    }

    private static void AppendSunPath(Canvas canvas)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(6, 32), false, false);
            ctx.QuadraticBezierTo(new Point(Width / 2, 2), new Point(Width - 6, 32), true, false);
        }
        geometry.Freeze();
        canvas.Children.Add(Paint(new Path { Data = geometry, StrokeThickness = 2 }, Shape.StrokeProperty));
        foreach (var x in new[] { 6d, Width - 6 })
        {
            var dot = Paint(new Ellipse { Width = 6, Height = 6 }, Shape.FillProperty);
            Canvas.SetLeft(dot, x - 3);
            Canvas.SetTop(dot, 29);
            canvas.Children.Add(dot);
        }
    }

    private static void AppendMoon(Canvas canvas, double progress, string phase)
    {
        const double size = 30, cx = Width - 20, cy = 20;
        var disc = Paint(new Ellipse { Width = size, Height = size, StrokeThickness = 1 },
            Shape.FillProperty, progress >= 1 ? "WeatherSecondary" : "WeatherSurface");
        disc.SetResourceReference(Shape.StrokeProperty, "WeatherTrack");
        Canvas.SetLeft(disc, cx - size / 2);
        Canvas.SetTop(disc, cy - size / 2);
        canvas.Children.Add(disc);
        if (progress <= 0 || progress >= 1) return;
        const double r = size / 2 - .5;
        var waxes = phase is not ("下弦月" or "亏凸月" or "残月");
        var limb = waxes ? SweepDirection.Clockwise : SweepDirection.Counterclockwise;
        var reverse = waxes ? SweepDirection.Counterclockwise : SweepDirection.Clockwise;
        var lit = new StreamGeometry();
        using (var ctx = lit.Open())
        {
            var top = new Point(cx, cy - r);
            ctx.BeginFigure(top, true, true);
            ctx.ArcTo(new Point(cx, cy + r), new Size(r, r), 0, false, limb, true, false);
            var inner = Math.Abs(2 * progress - 1) * r;
            if (inner < .01) ctx.LineTo(top, true, false);
            else ctx.ArcTo(top, new Size(inner, r), 0, false, progress < .5 ? reverse : limb, true, false);
        }
        lit.Freeze();
        canvas.Children.Add(Paint(new Path { Data = lit }, Shape.FillProperty));
    }

    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T typed && (name.Length == 0 || typed.Name == name)) return typed;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            if (Find<T>(VisualTreeHelper.GetChild(root, i), name) is { } found) return found;
        return null;
    }
}
