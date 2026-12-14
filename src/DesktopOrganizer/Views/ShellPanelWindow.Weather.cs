using System.Windows;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public partial class ShellPanelWindow
{
    public static readonly DependencyProperty IsWeatherPageOpenProperty = DependencyProperty.Register(
        nameof(IsWeatherPageOpen), typeof(bool), typeof(ShellPanelWindow), new PropertyMetadata(false));
    public bool IsWeatherPageOpen
    {
        get => (bool)GetValue(IsWeatherPageOpenProperty);
        private set => SetValue(IsWeatherPageOpenProperty, value);
    }

    private readonly AppSettings? _weatherSettings;
    private WeatherPage? _weatherPage;

    private void OnWeatherDockClick(object sender, RoutedEventArgs e)
    {
        if (IsWeatherPageOpen) return;
        CloseSettingsPage();
        CloseBrowserBookmarksFlyout();
        IsWeatherPageOpen = true;
        MainPageContent.Visibility = Visibility.Collapsed;
        if (_weatherPage is null) WeatherPageHost.Content = _weatherPage = new WeatherPage(_weatherSettings);
        _weatherPage.ApplyWeatherTheme(_palette?.IsLight == true, _panelOpacity);
        WeatherPageHost.Visibility = Visibility.Visible;
        SettingsMotion.Reveal(WeatherPageHost, 4);
        _weatherPage.EnterPage();
    }

    private void CloseWeatherPage()
    {
        if (!IsWeatherPageOpen) return;
        IsWeatherPageOpen = false;
        _weatherPage?.LeavePage();
        SettingsMotion.Stop(WeatherPageHost);
        WeatherPageHost.Visibility = Visibility.Collapsed;
        if (!IsBookmarksPageOpen && !IsSettingsPageOpen) MainPageContent.Visibility = Visibility.Visible;
    }
}
