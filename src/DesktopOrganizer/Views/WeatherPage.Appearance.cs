using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using SysColors = System.Windows.SystemColors;

namespace DesktopOrganizer.Views;

public partial class WeatherPage
{
    public static readonly DependencyProperty DayCardWidthProperty = DependencyProperty.Register(
        nameof(DayCardWidth), typeof(double), typeof(WeatherPage), new PropertyMetadata(100d));
    public static readonly DependencyProperty DetailWidthProperty = DependencyProperty.Register(
        nameof(DetailWidth), typeof(double), typeof(WeatherPage), new PropertyMetadata(200d));
    public static readonly DependencyProperty WindWidthProperty = DependencyProperty.Register(
        nameof(WindWidth), typeof(double), typeof(WeatherPage), new PropertyMetadata(200d));
    public double DayCardWidth => (double)GetValue(DayCardWidthProperty);
    public double DetailWidth => (double)GetValue(DetailWidthProperty);
    public double WindWidth => (double)GetValue(WindWidthProperty);
    private (bool Light, double Opacity, bool HighContrast)? _skyStyle;

    private void OnSystemDisplayChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast) && _skyStyle is { } style)
            ApplyWeatherTheme(style.Light, style.Opacity);
    }

    internal void ApplyWeatherTheme(bool light, double opacity = 1)
    {
        opacity = Math.Clamp(opacity, 0.3, 1);
        // 天空保留一层底色，透明度最低时桌面也不会盖过小字。
        double skyOpacity = .84 + .16 * opacity;
        bool contrast = SystemParameters.HighContrast;
        bool updateIcons = _skyStyle is { } previousStyle && previousStyle.HighContrast != contrast;
        if (_skyStyle is { } old && old.Light == light && old.HighContrast == contrast)
        {
            if (old.Opacity == opacity || contrast)
            {
                _skyStyle = (light, opacity, contrast);
                return;
            }
            // 拖动透明度只换底色，不重新生成日期卡片或趋势图。
            if (Resources["WeatherSky"] is LinearGradientBrush previous)
            {
                var updated = previous.Clone();
                updated.Opacity = skyOpacity;
                updated.Freeze();
                Resources["WeatherSky"] = updated;
                _skyStyle = (light, opacity, contrast);
                return;
            }
        }
        _skyStyle = (light, opacity, contrast);
        if (contrast)
        {
            foreach (var key in new[] { "WeatherSky", "WeatherSurface", "WeatherTile", "WeatherDetailSurface", "WeatherBadge", "WeatherHover", "WeatherActive" })
                Resources[key] = SysColors.WindowBrush;
            foreach (var key in new[] { "WeatherInk", "WeatherMuted", "WeatherFaint", "WeatherLine", "WeatherSecondary", "WeatherRain" })
                Resources[key] = SysColors.WindowTextBrush;
            Resources["WeatherEdge"] = Resources["WeatherChartEdge"] = Resources["WeatherGrid"] = Resources["WeatherTrack"] = SysColors.GrayTextBrush;
            Resources["WeatherSelectedEdge"] = Resources["WeatherFocus"] = SysColors.HighlightBrush;
            Resources["WeatherArea"] = Resources["WeatherMist"] = System.Windows.Media.Brushes.Transparent;
            if (updateIcons && _active && _forecast is not null) Render();
            return;
        }
        Color Pick(uint night, uint day, byte alpha = 255)
        {
            var rgb = light ? day : night;
            return Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
        void Put(string key, Freezable brush) { brush.Freeze(); Resources[key] = brush; }
        void Ink(string key, uint night, uint day, byte alpha = 255) =>
            Put(key, new SolidColorBrush(Pick(night, day, alpha)));

        // 中性石墨灰 / 珍珠白：靠明度区分表面，蓝色只用于数据和键盘焦点。
        Ink("WeatherInk", 0xF3F5F7, 0x242D38);
        Ink("WeatherMuted", 0xC9D1D9, 0x465464);
        Ink("WeatherFaint", 0xB7C2CF, 0x4E5D6B);
        Ink("WeatherSurface", 0x242C36, 0xFDFEFE, 246);
        Ink("WeatherTile", 0x2A323D, 0xF8F9FA, 236);
        Ink("WeatherDetailSurface", 0x282F39, 0xFFFFFF, 248);
        Ink("WeatherBadge", 0x333D49, 0xEEF1F4, 240);
        Ink("WeatherActive", 0x3B4653, 0xFFFFFF, 250);
        Ink("WeatherHover", 0x343D47, 0xEFF1F3, 244);
        Ink("WeatherEdge", 0xFFFFFF, 0x45586C, 22);
        Ink("WeatherChartEdge", 0xFFFFFF, 0x45586C, 12);
        Ink("WeatherSelectedEdge", 0xFFFFFF, 0x45586C, 80);
        Ink("WeatherGrid", 0xFFFFFF, 0x45586C, 24);
        Ink("WeatherTrack", 0x6C7A88, 0x83909D);
        Ink("WeatherLine", 0x8ECDF0, 0x246B96);
        Put("WeatherArea", new LinearGradientBrush(
            Pick(0x8ECDF0, 0x5299C0, 100), Pick(0x8ECDF0, 0x5299C0, 0), 90));
        Ink("WeatherSecondary", 0xB2BDC9, 0x667689);
        Ink("WeatherRain", 0x78B8DC, 0x39749B);
        Ink("WeatherFocus", 0xB5DFF7, 0x246B96);
        var sky = new LinearGradientBrush
        {
            StartPoint = new Point(.4, 0), EndPoint = new Point(.6, 1), Opacity = skyOpacity,
            GradientStops = {
                new GradientStop(Pick(0x252C34, 0xEDF0F3), 0),
                new GradientStop(Pick(0x1E252E, 0xF4F5F6), .42),
                new GradientStop(Pick(0x171C23, 0xF7F8F9), 1)
            }
        };
        Put("WeatherSky", sky);
        Put("WeatherMist", new RadialGradientBrush
        {
            GradientStops = {
                new GradientStop(Pick(0xD6E0E8, 0xFFFFFF, light ? (byte)90 : (byte)15), 0),
                new GradientStop(Pick(0xD6E0E8, 0xFFFFFF, light ? (byte)34 : (byte)6), .55),
                new GradientStop(Pick(0xD6E0E8, 0xFFFFFF, 0), 1)
            }
        });
        if (updateIcons && _active && _forecast is not null) Render();
    }

    private void OnDayViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (DayViewport.ViewportWidth <= 0 || DayNavigation is null) return;
        SetValue(DayCardWidthProperty, Math.Max(88, Math.Floor(DayViewport.ViewportWidth / 7) - 6));
        DayNavigation.Visibility = DayViewport.ScrollableWidth > 2 ? Visibility.Visible : Visibility.Collapsed;
        DayBack.IsEnabled = DayViewport.HorizontalOffset > 1;
        DayForward.IsEnabled = DayViewport.HorizontalOffset < DayViewport.ScrollableWidth - 1;
    }

    private void OnDayBack(object sender, RoutedEventArgs e) =>
        DayViewport.ScrollToHorizontalOffset(DayViewport.HorizontalOffset - 2 * (DayCardWidth + 6));
    private void OnDayForward(object sender, RoutedEventArgs e) =>
        DayViewport.ScrollToHorizontalOffset(DayViewport.HorizontalOffset + 2 * (DayCardWidth + 6));

    private void OnDetailWidthChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (width <= 0) return;
        int columns = width >= 850 ? 4 : width >= 640 ? 3 : width >= 410 ? 2 : 1;
        var cell = Math.Floor(width / columns);
        SetValue(DetailWidthProperty, cell);
        SetValue(WindWidthProperty, columns == 4 ? cell * 2 : cell);
    }
}
