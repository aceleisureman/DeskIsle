using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public sealed class AppIconBackgroundConverter : IValueConverter
{
    public static readonly AppIconBackgroundConverter Instance = new();
    private static readonly SolidColorBrush Light = Create(0xFA, 0xFB, 0xFE);
    private static readonly SolidColorBrush Dark = Create(0x46, 0x50, 0x62);
    private static readonly SolidColorBrush NeutralDark = Create(0x48, 0x48, 0x4C);
    private static SolidColorBrush Create(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isLight = AppIconPixels.Inspect(value as ImageSource).Light;
        // 快捷启动使用主题底座，仅为浅色图标增加对比，其他面板保持原有样式。
        if (parameter is string mode && mode == "Launcher")
            return isLight ? NeutralDark : System.Windows.Media.Brushes.Transparent;
        return isLight ? Dark : Light;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
