using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static async Task VerifyAboutUI(string output)
    {
        var info = AppVersionInfo.Current;
        var assembly = typeof(DesktopOrganizer.App).Assembly;
        Check(info.Version == assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            "About version comes from the application assembly rather than the check executable");
        Check(info.FileVersion == FileVersionInfo.GetVersionInfo(assembly.Location).FileVersion,
            "About file version matches the actual application binary");
        Check(info.BuildTimestampUtc is { Offset: var offset } timestamp && offset == TimeSpan.Zero
            && timestamp > DateTimeOffset.UnixEpoch && timestamp <= DateTimeOffset.UtcNow.AddMinutes(1),
            "Build time is an embedded UTC compilation timestamp");
        Check(info.Summary.Contains(info.DisplayVersion) && info.Summary.Contains(info.BuildTime)
            && info.Summary.Contains(info.Runtime), "Copy summary contains the displayed version, build time and runtime");
        Check(info.ReleaseNotes.Count >= 1 && info.ReleaseNotes.All(note => !string.IsNullOrWhiteSpace(note.Title)
            && !string.IsNullOrWhiteSpace(note.Details)),
            "Release notes are embedded in the built application with nonempty release entries");
        var parsed = AppVersionInfo.ParseReleaseNotes("# 日志\r\n\r\n## 2.0.0 · 2026-12-08\r\n- 中文变更\r\n\r\n## 1.0.0\r\n- 历史变更\r\n");
        Check(parsed.Count == 2 && parsed[0].Title == "2.0.0 · 2026-12-08" && parsed[0].Details == "• 中文变更"
            && parsed[1].Details == "• 历史变更", "Changelog reader preserves Unicode, release order and CRLF bullet contents");
        Check(AppVersionInfo.ParseReleaseNotes("# No releases\n").Count == 0,
            "Changelog reader handles a document without release headings");

        var settings = Settings();
        using var hotKey = new HotKeyService();
        using var mainPanelHotKey = new HotKeyService(firstHotKeyId: 3);
        var data = new PanelDataService(settings);
        var viewModel = new SettingsViewModel(settings, data, hotKey, mainPanelHotKey, () => { }, _ => { });
        var window = new SettingsWindow
        {
            DataContext = viewModel, Left = -20000, Top = -20000, ShowActivated = false, Topmost = false
        };
        try
        {
            SettingsMotion.SetEnabled(window, false);
            window.Show();
            await Drain();
            var page = (SettingsPage)window.FindName("PageContent");
            SettingsMotion.SetEnabled(page, false);
            var navigation = (ListBox)page.FindName("NavList");
            var about = (ScrollViewer)page.FindName("SectionAbout");
            var version = (TextBlock)page.FindName("AboutVersion");
            var time = (TextBlock)page.FindName("AboutBuildTime");
            var notes = (ItemsControl)page.FindName("AboutReleaseNotes");
            var copy = (Button)page.FindName("CopyVersionInfoButton");
            Check(navigation.Items.Count == 5 && ((ListBoxItem)navigation.Items[4]).Content.ToString() == "关于与更新",
                "Settings navigation exposes the About page as its fifth section");
            foreach (var light in new[] { false, true })
            {
                window.ApplyPalette(PanelPalette.Create(light, Colors.Teal, "WhiteGlass"));
                navigation.SelectedIndex = 4;
                about.ScrollToTop();
                await Drain();
                Check(about.IsVisible && version.Text == info.DisplayVersion && time.Text == info.BuildTime
                    && !BindingOperations.GetBindingExpression(version, TextBlock.TextProperty)!.HasError,
                    $"Actual About controls bind the app version and timestamp in {(light ? "light" : "dark")} theme");
                Check(notes.Items.Count == info.ReleaseNotes.Count && ReferenceEquals(copy.Command, viewModel.CopyVersionInfoCommand)
                    && copy.IsEnabled, "Release notes and copy action bind to the production settings view model");
                Capture(window, System.IO.Path.Combine(output, $"about-{(light ? "light" : "dark")}.png"));
                about.ScrollToBottom();
                await Drain();
                Check(about.VerticalOffset > 0 && about.ScrollableHeight > 0 && about.ExtentWidth <= about.ViewportWidth + 1,
                    "Complete release history scrolls vertically without horizontal overflow");
                Capture(window, System.IO.Path.Combine(output, $"about-log-{(light ? "light" : "dark")}.png"));
                navigation.SelectedIndex = 0;
                await Drain();
                Check(!about.IsVisible && ((ScrollViewer)page.FindName("SectionGeneral")).IsVisible,
                    "Returning to General hides the About section");
            }
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            navigation.SelectedIndex = 4;
            about.ScrollToTop();
            await Drain();
            Check(copy.IsVisible && about.ViewportWidth > 0 && about.ExtentWidth <= about.ViewportWidth + 1,
                "About page fits the minimum supported settings window size");
            Capture(window, System.IO.Path.Combine(output, "about-minimum.png"));
        }
        finally { window.Close(); }

        var panel = new ShellPanelWindow { Width = 1280, Height = 720, Left = -20000, Top = -20000,
            ShowActivated = false, Topmost = false };
        try
        {
            SettingsMotion.SetEnabled(panel, false);
            panel.ApplyPalette(PanelPalette.Create(true, Colors.Teal, "WhiteGlass"));
            panel.SetViewModel(new ShellPanelViewModel(data));
            panel.Show();
            panel.ShowSettingsPage(viewModel);
            await Drain();
            var host = (ContentControl)panel.FindName("SettingsPageHost");
            Check(panel.IsSettingsPageOpen && host.Content is SettingsPage,
                "Dock settings hosts the shared production settings page");
            var page = (SettingsPage)host.Content;
            SettingsMotion.SetEnabled(page, false);
            ((ListBox)page.FindName("NavList")).SelectedIndex = 4;
            await Drain();
            Check(((ScrollViewer)page.FindName("SectionAbout")).IsVisible
                && ((TextBlock)page.FindName("AboutVersion")).Text == info.DisplayVersion,
                "Dock About page displays the same application version as the standalone window");
            Capture(panel, System.IO.Path.Combine(output, "about-dock.png"));
            typeof(ShellPanelWindow).GetMethod("CloseSettingsPage", PrivateInstance)!.Invoke(panel, null);
            panel.ShowSettingsPage(viewModel);
            await Drain();
            Check(ReferenceEquals(host.Content, page) && ((ScrollViewer)page.FindName("SectionAbout")).IsVisible,
                "Reopening Dock settings retains the selected About section");
        }
        finally { panel.Close(); }
        WriteJson(System.IO.Path.Combine(output, "about-summary.json"), new
        {
            info.Version, info.FileVersion, info.BuildTimestampUtc, info.BuildConfiguration, info.TargetFramework,
            info.Runtime, ReleaseCount = info.ReleaseNotes.Count, Standalone = true, Dock = true,
            MinimumSize = true, UserSettingsSaved = false
        });
    }
}
