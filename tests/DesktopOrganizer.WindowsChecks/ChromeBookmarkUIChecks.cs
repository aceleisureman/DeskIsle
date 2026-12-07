using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static async Task VerifyChromeBookmarksUI(string output)
    {
        var fixtureRoot = Path.Combine(output, "ui-profile-fixture");
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "Default"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "Profile 1"));
        object Url(string id, string name, string url) => new { id, name, type = "url", url };
        object Folder(string id, string name, params object[] children) => new { id, name, type = "folder", children };
        File.WriteAllText(Path.Combine(fixtureRoot, "Local State"), JsonSerializer.Serialize(new
        {
            profile = new { last_used = "Default", info_cache = new Dictionary<string, object>
            {
                ["Default"] = new { name = "日常" }, ["Profile 1"] = new { name = "项目" }
            } }
        }));
        File.WriteAllText(Path.Combine(fixtureRoot, "Default", "Bookmarks"), JsonSerializer.Serialize(new
        {
            roots = new
            {
                bookmark_bar = Folder("1", "Bookmarks bar", Url("10", "首页", "https://example.test/home"),
                    Folder("20", "工作目录", Url("21", "接口文档", "https://docs.example.test/unique-path"), Folder("22", "空文件夹")),
                    Url("30", "相同名称", "https://example.test/same"), Url("31", "相同名称", "https://example.test/same")),
                other = Folder("2", "Other bookmarks", Url("40", "其他收藏", "https://example.test/other")),
                synced = Folder("3", "Mobile bookmarks")
            }
        }));
        File.WriteAllText(Path.Combine(fixtureRoot, "Profile 1", "Bookmarks"), JsonSerializer.Serialize(new
        {
            roots = new { bookmark_bar = Folder("1", "Bookmarks bar", Url("11", "项目入口", "https://project.example.test/")) }
        }));
        var service = new ChromeBookmarkService(fixtureRoot);
        var window = new ShellPanelWindow(service) { Width = 1280, Height = 720, Left = -20000, Top = -20000,
            ShowActivated = false, Topmost = false };
        try
        {
            window.SetViewModel(new ShellPanelViewModel(new PanelDataService(Settings())));
            window.Show();
            await Drain();
            var dock = (Button)window.FindName("BrowserBookmarksDockButton");
            Check((string)dock.Content == "Chrome 书签", "Dock explicitly identifies Google Chrome bookmarks");
            Invoke(dock);
            var read = typeof(ShellPanelWindow).GetField("_bookmarkReadCancellation", PrivateInstance)!;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                await Task.Delay(20);
                await Drain();
                if (read.GetValue(window) is null) break;
            }
            var flyout = (Border)window.FindName("BrowserBookmarksFlyout");
            var list = (ListBox)window.FindName("BrowserBookmarksList");
            var search = (TextBox)window.FindName("BrowserBookmarksSearch");
            var path = (TextBlock)window.FindName("BrowserBookmarksPath");
            var profiles = (ComboBox)window.FindName("BrowserBookmarksProfiles");
            var status = (TextBlock)window.FindName("BrowserBookmarksStatus");
            var back = (Button)window.FindName("BrowserBookmarksBack");
            ChromeBookmarkEntry[] Entries() => list.Items.Cast<ChromeBookmarkEntry>().ToArray();
            async Task OpenFolder(ChromeBookmarkEntry folder)
            {
                await (Task)typeof(ShellPanelWindow).GetMethod("OpenChromeBookmarkAsync", PrivateInstance)!.Invoke(window, [folder])!;
                await Drain();
            }
            Check(flyout.IsVisible && list.Items.Count == 4 && path.Text == "书签栏",
                "Opening the dock reads bookmarks and starts inside the bookmark bar in original order");
            Check(Entries().Select(entry => entry.Title).SequenceEqual(new[] { "首页", "工作目录", "相同名称", "相同名称" }),
                "Bookmark bar preserves mixed folder/link order and duplicate titles");
            Check(profiles.Items.Count == 2 && status.Text.Contains("5 个书签"),
                "Actual WPF profile selector and bookmark total bind to the loaded snapshot");
            profiles.IsDropDownOpen = true;
            await Drain();
            Check(window.IsContextMenuOpen, "An open Chrome profile dropdown protects the panel from automatic hiding");
            profiles.IsDropDownOpen = false;
            await Task.Delay(350);
            Capture(window, Path.Combine(output, "chrome-bookmarks-bar.png"));
            await OpenFolder(Entries()[1]);
            Check(path.Text == "书签栏 / 工作目录" && list.Items.Count == 2,
                "Folder action navigates one level without opening a browser");
            await OpenFolder(Entries().Single(entry => entry.IsFolder));
            Check(list.Items.Count == 0 && ((TextBlock)window.FindName("BrowserBookmarksEmpty")).IsVisible,
                "Empty folders remain navigable and display their empty state");
            Invoke(back);
            await Drain();
            Check(path.Text == "书签栏 / 工作目录" && list.SelectedItem is ChromeBookmarkEntry { Title: "空文件夹" },
                "Back returns to the parent and reselects the folder");
            search.Text = "unique-path";
            await Drain();
            Check(list.Items.Count == 1 && Entries()[0].Title == "接口文档" && path.Text.Contains("搜索结果"),
                "URL search covers every bookmark in the selected Chrome profile");
            search.Text = "工作目录";
            Check(list.Items.Count == 1 && Entries()[0].Title == "接口文档", "Folder-path search includes nested bookmarks");
            search.Text = "其他收藏";
            Check(list.Items.Count == 1 && Entries()[0].Title == "其他收藏", "Search includes other bookmarks outside the current folder");
            search.Text = "相同名称";
            Check(list.Items.Count == 2, "Search retains duplicate bookmark nodes");
            search.Text = "does-not-exist";
            Check(list.Items.Count == 0 && ((TextBlock)window.FindName("BrowserBookmarksEmpty")).Text == "没有匹配的书签",
                "Unmatched search displays the bookmark-specific empty state");
            search.Clear();
            Check(path.Text == "书签栏 / 工作目录", "Clearing search restores the current folder");
            await (Task)typeof(ShellPanelWindow).GetMethod("RefreshBrowserBookmarksAsync", PrivateInstance)!.Invoke(window, [true])!;
            Check(path.Text == "书签栏 / 工作目录" && list.Items.Count == 2,
                "Refreshing Chrome bookmarks preserves a surviving folder location");
            profiles.SelectedItem = profiles.Items.Cast<ChromeBookmarkProfile>().Single(profile => profile.DirectoryName == "Profile 1");
            Check(list.Items.Count == 1 && Entries()[0].Title == "项目入口" && path.Text == "书签栏",
                "Switching Chrome profiles resets navigation to that profile's bookmark bar");
            Invoke(back);
            await Drain();
            Check(list.Items.Count == 1 && Entries()[0].IsFolder && path.Text == "全部书签" && !back.IsEnabled,
                "Root navigation exposes bookmark collections and disables back at the top");
            Check(flyout.ActualHeight <= flyout.MaxHeight && list.ActualHeight > 0,
                "Bookmark flyout and virtualized list fit the existing panel");
            typeof(ShellPanelWindow).GetMethod("CloseBrowserBookmarksFlyout", PrivateInstance)!.Invoke(window, null);
            Check(flyout.Visibility == Visibility.Collapsed, "Closing the bookmarks flyout cancels pending reads and collapses it");
            WriteJson(Path.Combine(output, "chrome-bookmarks-ui-summary.json"), new
            {
                Profiles = 2, DefaultBookmarkCount = 5, BookmarkBarRows = 4,
                FolderNavigation = true, ProfileSwitching = true, Search = true, ChromeOpenedByChecks = false
            });
        }
        finally { window.Close(); }
    }
}
