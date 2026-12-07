using System.Windows;
using System.Windows.Input;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    public void ApplyPalette(PanelPalette palette)
    {
        ThemeApplier.Apply(this, palette);
        PageContent.ApplyPalette(palette);
    }

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The button may be released before WPF starts the drag operation.
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

}
