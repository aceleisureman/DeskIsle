using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace DesktopOrganizer.Views;

/// <summary>Dock 专用的 24×24 圆角线性图标，不影响其他页面的图标。</summary>
public static class DockIcons
{
    private static Geometry Create(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    public static readonly Geometry Apps = Create(
        "M5 3.5H8.5Q10 3.5 10 5V8.5Q10 10 8.5 10H5Q3.5 10 3.5 8.5V5Q3.5 3.5 5 3.5Z " +
        "M15.5 3.5H19Q20.5 3.5 20.5 5V8.5Q20.5 10 19 10H15.5Q14 10 14 8.5V5Q14 3.5 15.5 3.5Z " +
        "M5 14H8.5Q10 14 10 15.5V19Q10 20.5 8.5 20.5H5Q3.5 20.5 3.5 19V15.5Q3.5 14 5 14Z " +
        "M15.5 14H19Q20.5 14 20.5 15.5V19Q20.5 20.5 19 20.5H15.5Q14 20.5 14 19V15.5Q14 14 15.5 14Z");
    public static readonly Geometry Frequent = Create(
        "M11.1 3.9Q12 2.1 12.9 3.9L15 8.2L19.8 8.9Q21.8 9.2 20.3 10.6L16.9 13.9L17.7 18.7Q18 20.7 16.2 19.8L12 17.6L7.8 19.8Q6 20.7 6.3 18.7L7.1 13.9L3.7 10.6Q2.2 9.2 4.2 8.9L9 8.2Z");
    public static readonly Geometry Download = Create(
        "M12 3.5V14 M7.8 10L11.3 13.5Q12 14.2 12.7 13.5L16.2 10 M4.5 16V18Q4.5 20.5 7 20.5H17Q19.5 20.5 19.5 18V16");
    public static readonly Geometry Quick = Create(
        "M13.2 3.2Q14.2 1.9 13.9 3.6L12.9 9.4H18Q19.3 9.4 18.4 10.5L10.8 20.8Q9.8 22.1 10.1 20.4L11.1 14.6H6Q4.7 14.6 5.6 13.5Z");
    public static readonly Geometry Folder = Create(
        "M3.5 17.5V7Q3.5 4.5 6 4.5H9Q10 4.5 10.7 5.2L12 6.5H18Q20.5 6.5 20.5 9 M4 18L7 10.5H20Q22 10.5 21.2 12.4L18.8 18.1Q18.3 19.5 16.8 19.5H5.5Q3.5 19.5 4 18Z");
    public static readonly Geometry Bookmark = Create(
        "M7.5 3.5H16.5Q18.5 3.5 18.5 5.5V19.5Q18.5 20.8 17.4 20.1L12 16.7L6.6 20.1Q5.5 20.8 5.5 19.5V5.5Q5.5 3.5 7.5 3.5Z");
    public static readonly Geometry Weather = Create(
        "M15.5 2V3.8 M20.8 4.2L19.5 5.5 M21 9.5H22.5 M10.2 4.2L11.5 5.5 " +
        "M12.1 8.9A3.5 3.5 0 1 1 18.8 10.8 " +
        "M6.2 20.3A4.1 4.1 0 0 1 5.8 12.1A5.5 5.5 0 0 1 16.4 11.5A4.4 4.4 0 1 1 17.3 20.3Z");
    public static readonly Geometry Settings = Create(
        "M10 3.5Q10 2.5 11 2.5H13Q14 2.5 14 3.5L14.3 5.2L16.1 6.2L17.7 5.6Q18.6 5.2 19.1 6.1L20.1 7.9Q20.6 8.8 19.8 9.4L18.5 10.5V13.5L19.8 14.6Q20.6 15.2 20.1 16.1L19.1 17.9Q18.6 18.8 17.7 18.4L16.1 17.8L14.3 18.8L14 20.5Q14 21.5 13 21.5H11Q10 21.5 10 20.5L9.7 18.8L7.9 17.8L6.3 18.4Q5.4 18.8 4.9 17.9L3.9 16.1Q3.4 15.2 4.2 14.6L5.5 13.5V10.5L4.2 9.4Q3.4 8.8 3.9 7.9L4.9 6.1Q5.4 5.2 6.3 5.6L7.9 6.2L9.7 5.2Z " +
        "M15.3 12A3.3 3.3 0 1 1 8.7 12A3.3 3.3 0 1 1 15.3 12Z");
}

public sealed class DockIconConverter : IValueConverter
{
    public static readonly DockIconConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string id)
        {
            if (id.StartsWith("builtin_apps", StringComparison.Ordinal)) return DockIcons.Apps;
            if (id.StartsWith("builtin_frequent", StringComparison.Ordinal)) return DockIcons.Frequent;
            if (id.StartsWith("builtin_downloads", StringComparison.Ordinal)) return DockIcons.Download;
            if (id.StartsWith("builtin_quick", StringComparison.Ordinal)) return DockIcons.Quick;
        }
        return DirIconConverter.Instance.Convert(value, targetType, parameter, culture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DockWidthConverter : IMultiValueConverter
{
    public static readonly DockWidthConverter Instance = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not double width || width <= 0) return 80d;
        int slots = (values[1] is int builtins ? builtins : 4) + 4; // 工作目录、书签、天气、设置
        // 两侧边距、内衬、边框与分隔线约 70 DIP；每个按钮另有 4 DIP 外边距。
        return Math.Clamp(Math.Floor((width - 72) / slots) - 4, 24, 80);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
