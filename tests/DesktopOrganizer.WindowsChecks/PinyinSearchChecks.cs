using System.Reflection;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

internal static partial class Program
{
    private static async Task VerifyPinyinSearch()
    {
        var data = new PanelDataService(Settings());
        var apps = new[]
        {
            new InstalledApp { Name = "淘宝桌面版", ExePath = @"C:\Fixture\taobao.lnk" },
            new InstalledApp { Name = "微信", ExePath = @"C:\Fixture\wechat.exe" },
            new InstalledApp { Name = "网易云音乐", ExePath = @"C:\Fixture\music.exe" },
            new InstalledApp { Name = "QQ音乐", ExePath = @"C:\Fixture\qqmusic.exe" },
            new InstalledApp { Name = "重庆银行", ExePath = @"C:\Fixture\bank.exe" },
            new InstalledApp { Name = "绿色工具", ExePath = @"C:\Fixture\green.exe" },
            new InstalledApp { Name = "taobao", ExePath = @"C:\Fixture\literal.exe" },
            new InstalledApp { Name = "English Launcher", ExePath = @"C:\Fixture\alias.lnk",
                UsageTargetPath = @"C:\Fixture\文件管理.exe" },
        };
        foreach (var app in apps) data.InstalledApps.Add(app);
        data.PinnedApps.Add(new PinnedApp { Name = apps[0].Name, ExePath = apps[0].ExePath });
        data.QuickLaunchItems.Add(new ShortcutItem { Name = "购物助手", TargetPath = apps[0].ExePath! });
        var window = new QuickLauncherWindow(data);
        try
        {
            var type = typeof(QuickLauncherWindow);
            var ready = (Task<bool>)type.GetMethod("EnsureSearchIndexAsync", PrivateInstance)!.Invoke(window, null)!;
            Check(await ready, "Pinyin search index builds with the system transliterator");
            var index = type.GetField("_searchIndex", PrivateInstance)!.GetValue(window)!;
            var match = type.GetMethod("FindMatches", BindingFlags.Static | BindingFlags.NonPublic)!;
            string[] Find(string query)
            {
                var items = (Array)match.Invoke(null, new[] { index, query, (object)CancellationToken.None })!;
                return items.Cast<object>().Select(item =>
                    (string)item.GetType().GetProperty("Path")!.GetValue(item)!).ToArray();
            }
            var cases = new (string Query, int App)[]
            {
                ("淘宝", 0), ("taobaozhuomianban", 0), ("TB", 0), ("tbzmb", 0), ("tao bao", 0),
                ("weixin", 1), ("wx", 1), ("wangyiyunyinyue", 2), ("wyyyy", 2),
                ("qqyinyue", 3), ("QQYY", 3), ("chongqingyinhang", 4), ("cqyh", 4),
                ("lvse", 5), ("luse", 5), ("gouwuzhushou", 0), ("gwzs", 0),
                ("wenjianguanli", 7), ("wjgl", 7), ("English", 7),
            };
            foreach (var (query, app) in cases)
                Check(Find(query).Contains(apps[app].ExePath), $"Launcher query '{query}' finds {apps[app].Name}");
            Check(Find("taobao").First() == apps[6].ExePath,
                "Literal name matches rank ahead of pinned phonetic matches");
            Check(Find("tbzmb").Count(path => path == apps[0].ExePath) == 1,
                "Pinned, installed and alternate names retain one launch entry");
            Check(Find("no-such-application-unique").Length == 0, "Unmatched queries remain empty");
        }
        finally { window.Close(); }
        await VerifyMainPanelPinyinSearch(apps);
    }

    private static async Task VerifyMainPanelPinyinSearch(InstalledApp[] apps)
    {
        var data = new PanelDataService(Settings());
        // 中文程序放到首屏之后，确认搜索覆盖分页外的记录。
        for (var index = 0; index < 25; index++)
            data.RecentApps.Add(new RecentApp { Name = $"Fixture app {index:D2}",
                ExePath = $@"C:\Fixture\recent{index:D2}.exe" });
        foreach (var app in apps)
        {
            data.InstalledApps.Add(app);
            data.RecentApps.Add(new RecentApp { Name = app.Name, ExePath = app.ExePath });
            data.QuickLaunchItems.Add(new ShortcutItem { Name = app.Name, TargetPath = app.ExePath! });
        }
        var vm = new ShellPanelViewModel(data);
        var type = typeof(ShellPanelViewModel);
        var timer = (DispatcherTimer)type.GetField("_searchTimer", PrivateInstance)!.GetValue(vm)!;
        var prepare = type.GetMethod("PreparePageAsync", PrivateInstance)!;
        async Task<string?[]> Find(ActiveViewType view, string query)
        {
            // 只切换过滤类型，避免 SwitchView 刷新真实的 Windows 使用记录。
            type.GetProperty(nameof(vm.CurrentView))!.SetValue(vm, view);
            vm.SearchText = query;
            timer.Stop();
            await (Task)prepare.Invoke(vm, null)!;
            return view switch
            {
                ActiveViewType.InstalledApps => vm.FilteredApps.Select(app => app.ExePath).ToArray(),
                ActiveViewType.FrequentApps => vm.FilteredRecentApps.Select(app => app.ExePath).ToArray(),
                ActiveViewType.QuickLaunch => vm.FilteredQuickLaunchItems.Select(item => (string?)item.TargetPath).ToArray(),
                _ => throw new InvalidOperationException("Unexpected fixture view"),
            };
        }
        try
        {
            await Find(ActiveViewType.FrequentApps, string.Empty);
            vm.CollapseRecentAppsCommand.Execute(null);
            await Find(ActiveViewType.FrequentApps, string.Empty);
            Check(vm.FilteredRecentApps.Count == 24 && vm.HasMoreRecentApps,
                "Main-panel fixture starts with a collapsed recent-app page");
            var cases = new (string Query, int App)[]
            {
                ("淘宝", 0), ("taobao", 0), ("TB", 0), ("  tao   bao  ", 0),
                ("weixin", 1), ("WX", 1), ("wangyiyunyinyue", 2), ("wyyyy", 2),
                ("qqyinyue", 3), ("QQYY", 3), ("cqyh", 4), ("lvse", 5), ("luse", 5), ("English", 7),
            };
            foreach (var view in new[] { ActiveViewType.InstalledApps, ActiveViewType.FrequentApps, ActiveViewType.QuickLaunch })
            {
                foreach (var (query, app) in cases)
                    Check((await Find(view, query)).Contains(apps[app].ExePath),
                        $"Main-panel {view} query '{query}' finds {apps[app].Name}");
                Check((await Find(view, "taobao")).SequenceEqual(new[] { apps[0].ExePath, apps[6].ExePath }),
                    $"Main-panel {view} preserves source order for literal and pinyin matches");
                if (view == ActiveViewType.InstalledApps)
                    Check(vm.GroupedApps.SelectMany(group => group.Apps).SequenceEqual(vm.FilteredApps)
                        && vm.AppRows.SelectMany(row => row.Apps).SequenceEqual(vm.FilteredApps),
                        "Main-panel application groups and rows reflect pinyin results");
                if (view == ActiveViewType.FrequentApps)
                    Check(vm.RecentAppRows.SelectMany(row => row.Apps).SequenceEqual(vm.FilteredRecentApps)
                        && vm.RecentAppsCountLabel == "2 项匹配" && !vm.ShowRecentAppsFooter,
                        "Main-panel recent-app rows and count reflect full-history pinyin results");
                Check((await Find(view, "no-such-application-unique")).Length == 0,
                    $"Main-panel {view} has no stale results after an unmatched query");
                if (view == ActiveViewType.InstalledApps)
                    Check(vm.GroupedApps.Count == 0 && vm.AppRows.Count == 0,
                        "Main-panel unmatched application search clears grouped rows");
                else
                    Check(vm.EntriesEmpty, $"Main-panel {view} updates its empty state");
                var restored = await Find(view, string.Empty);
                var expected = view == ActiveViewType.FrequentApps
                    ? data.RecentApps.Take(24).Select(app => app.ExePath)
                    : apps.Select(app => app.ExePath);
                Check(restored.SequenceEqual(expected),
                    $"Clearing main-panel {view} search restores the original list and page limit");
            }
            Check((await Find(ActiveViewType.FrequentApps, "Fixture")).Length == 25,
                "Main-panel search displays every match even when more than one page matches");
        }
        finally { timer.Stop(); }
    }
}
