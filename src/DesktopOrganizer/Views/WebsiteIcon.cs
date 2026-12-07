using System.Windows;
using DesktopOrganizer.Services;
using Image = System.Windows.Controls.Image;

namespace DesktopOrganizer.Views;

public static class WebsiteIcon
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url", typeof(string), typeof(WebsiteIcon), new PropertyMetadata(null, OnUrlChanged));
    private static readonly DependencyProperty VersionProperty = DependencyProperty.RegisterAttached(
        "Version", typeof(int), typeof(WebsiteIcon), new PropertyMetadata(0));
    public static string? GetUrl(DependencyObject target) => (string?)target.GetValue(UrlProperty);
    public static void SetUrl(DependencyObject target, string? value) => target.SetValue(UrlProperty, value);

    private static void OnUrlChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Image image) return;
        image.Loaded -= OnLoaded;
        image.Loaded += OnLoaded;
        image.Unloaded -= OnUnloaded;
        image.Unloaded += OnUnloaded;
        Invalidate(image);
        image.Source = null;
        if (image.IsLoaded) Load(image);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Load((Image)sender);
    private static void OnUnloaded(object sender, RoutedEventArgs e) => Invalidate((Image)sender);
    private static int Invalidate(Image image)
    {
        var version = (int)image.GetValue(VersionProperty) + 1;
        image.SetValue(VersionProperty, version);
        return version;
    }

    private static async void Load(Image image)
    {
        var version = Invalidate(image);
        var source = await WebsiteIconService.GetAsync(GetUrl(image));
        // 虚拟列表复用或切换目录后，旧请求不能覆盖新条目的图标。
        if (image.IsLoaded && version == (int)image.GetValue(VersionProperty)) image.Source = source;
    }
}
