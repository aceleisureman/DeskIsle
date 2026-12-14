using System.Windows;
using DesktopOrganizer.ViewModels;

namespace DesktopOrganizer.Views;

public partial class ShellPanelWindow
{
    public event Action? DockSettingsRequested;
    public static readonly DependencyProperty IsSettingsPageOpenProperty = DependencyProperty.Register(
        nameof(IsSettingsPageOpen), typeof(bool), typeof(ShellPanelWindow), new PropertyMetadata(false));
    public bool IsSettingsPageOpen
    {
        get => (bool)GetValue(IsSettingsPageOpenProperty);
        private set => SetValue(IsSettingsPageOpenProperty, value);
    }
    private SettingsPage? _dockSettingsPage;
    private int _settingsPageVersion;

    internal async void ShowSettingsPage(SettingsViewModel viewModel)
    {
        CloseWeatherPage();
        CloseBrowserBookmarksFlyout();
        var version = ++_settingsPageVersion;
        IsSettingsPageOpen = true;
        MainPageContent.Visibility = Visibility.Collapsed;
        SettingsPageHost.Visibility = Visibility.Visible;
        try
        {
            if (_dockSettingsPage is null)
            {
                var loading = new System.Windows.Controls.TextBlock
                {
                    Text = "正在准备设置…",
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                };
                loading.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "BrushTextSecondary");
                SettingsPageHost.Content = loading;
                // WPF 控件必须在 UI 线程创建；先让 Dock 状态和加载提示完成绘制。
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (version != _settingsPageVersion || !IsSettingsPageOpen) return;
                // 内嵌页复用面板底色，避免叠加一层背景遮住桌面。
                _dockSettingsPage = new SettingsPage
                {
                    IsDockHosted = true,
                    Background = System.Windows.Media.Brushes.Transparent
                };
                SettingsPageHost.Content = _dockSettingsPage;
            }
            _dockSettingsPage.DataContext = viewModel;
            if (_palette is { } palette) _dockSettingsPage.ApplyPalette(palette, _panelOpacity);
            SettingsMotion.Reveal(_dockSettingsPage, 4);
            _dockSettingsPage.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"打开设置页面失败：{ex}");
            if (version == _settingsPageVersion) CloseSettingsPage();
        }
    }

    private void CloseSettingsPage()
    {
        if (!IsSettingsPageOpen) return;
        ++_settingsPageVersion;
        IsSettingsPageOpen = false;
        SettingsPageHost.Visibility = Visibility.Collapsed;
        if (_dockSettingsPage is not null) SettingsMotion.Stop(_dockSettingsPage);
        if (!IsBookmarksPageOpen && !IsWeatherPageOpen) MainPageContent.Visibility = Visibility.Visible;
    }
}
