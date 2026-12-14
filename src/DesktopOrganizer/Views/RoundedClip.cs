using System.Windows;
using System.Windows.Media;

namespace DesktopOrganizer.Views;

/// <summary>按实际渲染尺寸给任意元素挂上圆角 RectangleGeometry 裁剪，避免内容四角穿透外层圆角边框。</summary>
public static class RoundedClip
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius",
        typeof(double),
        typeof(RoundedClip),
        new PropertyMetadata(0.0, OnRadiusChanged));

    public static double GetRadius(DependencyObject element) => (double)element.GetValue(RadiusProperty);

    public static void SetRadius(DependencyObject element, double value) => element.SetValue(RadiusProperty, value);

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.SizeChanged -= OnElementSizeChanged;
        if ((double)e.NewValue > 0)
        {
            element.SizeChanged += OnElementSizeChanged;
            UpdateClip(element);
        }
        else
        {
            element.Clip = null;
        }
    }

    private static void OnElementSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element) UpdateClip(element);
    }

    private static void UpdateClip(FrameworkElement element)
    {
        var radius = GetRadius(element);
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        if (radius <= 0 || width <= 0 || height <= 0)
        {
            element.Clip = null;
            return;
        }

        var geometry = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        geometry.Freeze();
        element.Clip = geometry;
    }
}
