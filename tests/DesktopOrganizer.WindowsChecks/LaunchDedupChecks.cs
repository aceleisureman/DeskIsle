using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;

internal static partial class Program
{
    /// <summary>同一程序的多份入口只能产生一条（面板、搜索、缓存共用同一规则）。</summary>
    private static async Task VerifyLaunchDeduplication()
    {
        var userMenu = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        var machineMenu = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        const string dockerTarget = @"C:\Fixture\Docker\Docker Desktop.exe";
        var userShortcut = Path.Combine(userMenu, "Programs", "Docker Desktop.lnk");
        var machineShortcut = Path.Combine(machineMenu, "Docker Desktop.lnk");

        var merged = PanelDataService.MergeDuplicateLaunchEntries(new[]
        {
            // 扫描顺序先机器级、后用户级，正是这台机器上实际出现的顺序。
            new InstalledApp { Name = "Docker Desktop", ExePath = machineShortcut, UsageTargetPath = dockerTarget,
                CanMatchUsageTarget = true },
            new InstalledApp { Name = "Docker Desktop", ExePath = userShortcut, UsageTargetPath = dockerTarget,
                CanMatchUsageTarget = true, Icon = new System.Windows.Media.Imaging.WriteableBitmap(1, 1, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null) },
        });
        Check(merged.Count == 1, "Two start-menu shortcuts for one program collapse into a single entry");
        Check(merged[0].ExePath == userShortcut,
            "The per-user start-menu shortcut wins over the machine-wide copy");

        var distinctNames = PanelDataService.MergeDuplicateLaunchEntries(new[]
        {
            new InstalledApp { Name = "Docker Desktop", ExePath = @"C:\Fixture\docker.lnk", UsageTargetPath = dockerTarget,
                CanMatchUsageTarget = true },
            new InstalledApp { Name = "Docker Desktop (Admin)", ExePath = @"C:\Fixture\docker-admin.lnk",
                UsageTargetPath = dockerTarget, CanMatchUsageTarget = true },
        });
        Check(distinctNames.Count == 2, "Differently named entries that share a target are kept apart");

        var distinctTargets = PanelDataService.MergeDuplicateLaunchEntries(new[]
        {
            new InstalledApp { Name = "Tool", ExePath = @"C:\Fixture\tool.lnk", UsageTargetPath = @"C:\Fixture\a.exe",
                CanMatchUsageTarget = true },
            new InstalledApp { Name = "Tool", ExePath = @"C:\Fixture\tool2.lnk", UsageTargetPath = @"C:\Fixture\b.exe",
                CanMatchUsageTarget = true },
        });
        Check(distinctTargets.Count == 2, "Same name with different targets is not treated as a duplicate");

        var parameterized = PanelDataService.MergeDuplicateLaunchEntries(new[]
        {
            new InstalledApp { Name = "Browser", ExePath = @"C:\Fixture\browser.lnk", UsageTargetPath = dockerTarget,
                CanMatchUsageTarget = true },
            new InstalledApp { Name = "Browser", ExePath = @"C:\Fixture\browser-profile.lnk", UsageTargetPath = dockerTarget,
                CanMatchUsageTarget = false },
        });
        Check(parameterized.Count == 2, "Parameterized shortcuts keep their own entry instead of being merged");

        // 系统应用目录用 exe 路径当 AppID 时，与开始菜单快捷方式代表同一个程序。
        var installedFixture = new List<InstalledApp>
        {
            new() { Name = "网易云音乐", ExePath = @"C:\Fixture\网易云音乐.lnk",
                UsageTargetPath = @"D:\CloudMusic\cloudmusic.exe", CanMatchUsageTarget = true },
            new() { Name = "卸载网易云音乐", ExePath = @"C:\Fixture\卸载网易云音乐.lnk",
                UsageTargetPath = @"D:\CloudMusic\Uninstall.exe", CanMatchUsageTarget = true },
            new() { Name = "某工具", ExePath = @"C:\Fixture\tool.lnk",
                UsageTargetPath = @"C:\Fixture\tool.exe", CanMatchUsageTarget = true, AppUserModelId = "Fixture.Tool" },
        };
        var systemFixture = new[]
        {
            new InstalledApp { Name = "网易云音乐", ExePath = SystemStartAppCatalog.ShellPrefix + @"D:\CloudMusic\cloudmusic.exe",
                AppUserModelId = @"D:\CloudMusic\cloudmusic.exe", UsageTargetPath = @"D:\CloudMusic\cloudmusic.exe" },
            new InstalledApp { Name = "卸载网易云音乐", ExePath = SystemStartAppCatalog.ShellPrefix + @"D:\CloudMusic\UnInstall.exe",
                AppUserModelId = @"D:\CloudMusic\UnInstall.exe", UsageTargetPath = @"D:\CloudMusic\UnInstall.exe" },
            new InstalledApp { Name = "某工具", ExePath = SystemStartAppCatalog.ShellPrefix + "Fixture.Tool",
                AppUserModelId = "Fixture.Tool", UsageTargetPath = @"C:\Fixture\tool.exe" },
            new InstalledApp { Name = "记事本", ExePath = SystemStartAppCatalog.ShellPrefix + "Microsoft.WindowsNotepad!App",
                AppUserModelId = "Microsoft.WindowsNotepad!App" },
        };
        var keptSystem = PanelDataService.DropDuplicateSystemApps(installedFixture, systemFixture);
        Check(keptSystem.Count == 1 && keptSystem[0].Name == "记事本",
            "Paths used as AppIDs and AppID matches do not duplicate start-menu entries, packaged apps stay listed");

        var service = new PanelDataService(Settings());
        await service.ScanInstalledAppsAsync();
        // 带参数的入口本来就可能是另一个启动方式，与参数为空的入口分开统计。
        var duplicates = service.InstalledApps
            .Where(app => !string.IsNullOrWhiteSpace(app.UsageTargetPath) && app.CanMatchUsageTarget)
            .GroupBy(app => (Name: app.Name.Trim().ToUpperInvariant(), Target: app.UsageTargetPath!.ToUpperInvariant()))
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key.Name} × {group.Count()} ← "
                + string.Join(" | ", group.Select(app => app.ExePath)))
            .ToArray();
        foreach (var duplicate in duplicates) Console.WriteLine("DUP: " + duplicate);
        Check(duplicates.Length == 0, "Live application scan exposes no duplicate launch entry");
        var dockers = service.InstalledApps.Count(app => app.Name.StartsWith("Docker Desktop", StringComparison.OrdinalIgnoreCase));
        Check(dockers <= 1, "Live scan lists Docker Desktop once");
        var collisions = service.InstalledApps
            .Select(app => (App: app, Key: LaunchIdentity.Of(app.Name, app.ExePath, app.UsageTargetPath,
                app.AppUserModelId, hasArguments: !app.CanMatchUsageTarget)))
            .Where(pair => pair.Key is not null)
            .GroupBy(pair => pair.Key!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToArray();
        foreach (var collision in collisions)
            Console.WriteLine("COLLIDE: " + string.Join(" | ", collision.Select(pair =>
                $"{pair.App.Name} [{pair.App.ExePath}] → [{pair.App.UsageTargetPath}] id={pair.App.AppUserModelId}")));
        Check(collisions.Length == 0, "Every live application entry carries a distinct launch identity");

        // 搜索数据源同时包含开始菜单入口与系统应用目录，两者指向同一个 exe 时只能剩一条。
        // 带参数的入口是另一种启动方式（例如看图王的 --desktop），保留在数据源里但由搜索索引合并。
        var searchable = service.SearchableApps.ToArray();
        var searchCollisions = searchable
            .Select(app => (App: app, Target: SearchTargetOf(app)))
            .Where(pair => pair.Target is not null)
            .GroupBy(pair => pair.App.Name.Trim().ToUpperInvariant() + "\u0000" + pair.Target
                + "\u0000" + pair.App.CanMatchUsageTarget, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToArray();
        foreach (var collision in searchCollisions)
            Console.WriteLine("SEARCH-DUP: " + string.Join(" | ", collision.Select(pair => pair.App.ExePath)));
        Check(searchCollisions.Length == 0, "Search sources list one entry per program and launch target");

        // 真实数据：搜索索引与真实查询都不能出现重复。
        var launcher = new QuickLauncherWindow(service);
        try
        {
            var type = typeof(QuickLauncherWindow);
            var ready = (Task<bool>)type.GetMethod("EnsureSearchIndexAsync", PrivateInstance)!.Invoke(launcher, null)!;
            Check(await ready, "Live launcher index builds");
            var indexArray = (Array)type.GetField("_searchIndex", PrivateInstance)!.GetValue(launcher)!;
            var index = indexArray.Cast<object>().ToArray();
            var targetByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in searchable)
                if (app.ExePath is { Length: > 0 } path && SearchTargetOf(app) is { } appTarget)
                    targetByPath.TryAdd(path, appTarget);
            var indexDuplicates = index.Select(entry => IndexKey(entry, targetByPath))
                .GroupBy(key => key, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .ToArray();
            foreach (var duplicate in indexDuplicates) Console.WriteLine("INDEX-DUP: " + duplicate.Key);
            Check(indexDuplicates.Length == 0, "Live launcher index lists one entry per program");

            // 用户截图里的两次真实查询：Docker Desktop 与网易云音乐都只能出现一次。
            var find = type.GetMethod("FindMatches", BindingFlags.Static | BindingFlags.NonPublic)!;
            foreach (var query in new[] { "dock", "网易云", "docker" })
            {
                var results = ((Array)find.Invoke(null, new object[] { indexArray, query, CancellationToken.None })!)
                    .Cast<object>().ToArray();
                var paths = results.Select(PathOf).ToArray();
                Console.WriteLine($"QUERY '{query}' → {results.Length}: " + string.Join(" | ", paths));
                var duplicated = paths.GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() > 1).ToArray();
                Check(duplicated.Length == 0, $"Launcher query '{query}' returns each entry at most once");
            }
            var dockerHits = ((Array)find.Invoke(null, new object[] { indexArray, "dock", CancellationToken.None })!)
                .Cast<object>().Count(entry => NameOf(entry) == "Docker Desktop");
            Check(dockers == 0 ? dockerHits == 0 : dockerHits == 1,
                "Launcher query 'dock' lists Docker Desktop once when installed");
        }
        finally { launcher.Close(); }

        // 固定项可能还引用旧快捷方式，而已安装列表已换成另一份：搜索索引必须自己认出是同一程序。
        const string fixtureTarget = @"C:\Fixture\Docker\Docker Desktop.exe";
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "desktop-organizer-dedup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pinned = CreateShortcut(fixtureRoot, "machine.lnk", fixtureTarget);
            var installed = CreateShortcut(fixtureRoot, "user.lnk", fixtureTarget);
            await VerifySearchEntryDeduplication(installed, pinned, fixtureTarget);
            await VerifyParameterizedEntryMerge(fixtureTarget);
        }
        finally
        {
            try { Directory.Delete(fixtureRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string IndexKey(object entry, IReadOnlyDictionary<string, string> targetByPath)
    {
        var path = PathOf(entry);
        var target = targetByPath.TryGetValue(path, out var known) ? known : path.ToUpperInvariant();
        return NameOf(entry).Trim().ToUpperInvariant() + "\u0000" + target;
    }

    private static string NameOf(object entry) =>
        (string)entry.GetType().GetProperty("Name")!.GetValue(entry)!;

    private static string PathOf(object entry)
    {
        // 索引条目是 SearchEntry（路径在 Item 上），查询结果直接是 LauncherItem。
        var owner = entry.GetType().GetProperty("Path") is not null
            ? entry
            : entry.GetType().GetProperty("Item")!.GetValue(entry)!;
        return (string)owner.GetType().GetProperty("Path")!.GetValue(owner)!;
    }

    /// <summary>固定项引用旧快捷方式、已安装列表引用新快捷方式时，搜索仍只给出一条结果。</summary>
    private static async Task VerifySearchEntryDeduplication(string installedShortcut, string pinnedShortcut, string target)
    {
        var data = new PanelDataService(Settings());
        data.InstalledApps.Add(new InstalledApp { Name = "Docker Desktop", ExePath = installedShortcut,
            UsageTargetPath = target, CanMatchUsageTarget = true });
        data.PinnedApps.Add(new PinnedApp { Name = "Docker Desktop", ExePath = pinnedShortcut });
        var window = new QuickLauncherWindow(data);
        try
        {
            var type = typeof(QuickLauncherWindow);
            var ready = (Task<bool>)type.GetMethod("EnsureSearchIndexAsync", PrivateInstance)!.Invoke(window, null)!;
            Check(await ready, "Launcher index builds for the duplicate-entry fixture");
            var index = ((Array)type.GetField("_searchIndex", PrivateInstance)!.GetValue(window)!).Cast<object>().ToArray();
            var docker = index.Where(entry => NameOf(entry) == "Docker Desktop").ToArray();
            Check(docker.Length == 1, "Pinned and installed copies of one program produce a single search entry");
            Check((int)docker[0].GetType().GetProperty("Priority")!.GetValue(docker[0])! == 0,
                "The merged search entry keeps the pinned priority");
            Check(PathOf(docker[0]) == pinnedShortcut,
                "The merged search entry launches through the pinned shortcut");
        }
        finally { window.Close(); }
    }

    /// <summary>同名同目标但一个带参数（看图王的 --desktop）：搜索只留一条无参数的默认入口。</summary>
    private static async Task VerifyParameterizedEntryMerge(string target)
    {
        var data = new PanelDataService(Settings());
        data.InstalledApps.Add(new InstalledApp { Name = "看图王", ExePath = @"C:\Fixture\desktop-entry.lnk",
            UsageTargetPath = target, CanMatchUsageTarget = false });
        data.InstalledApps.Add(new InstalledApp { Name = "看图王", ExePath = @"C:\Fixture\default-entry.lnk",
            UsageTargetPath = target, CanMatchUsageTarget = true });
        var window = new QuickLauncherWindow(data);
        try
        {
            var type = typeof(QuickLauncherWindow);
            var ready = (Task<bool>)type.GetMethod("EnsureSearchIndexAsync", PrivateInstance)!.Invoke(window, null)!;
            Check(await ready, "Launcher index builds for the parameterized-entry fixture");
            var index = ((Array)type.GetField("_searchIndex", PrivateInstance)!.GetValue(window)!).Cast<object>().ToArray();
            var entries = index.Where(entry => NameOf(entry) == "看图王").ToArray();
            Check(entries.Length == 1, "Parameterized and default entries of one program produce a single search entry");
            Check(PathOf(entries[0]) == @"C:\Fixture\default-entry.lnk",
                "The merged search entry launches through the default (argument-free) entry");
        }
        finally { window.Close(); }
    }

    /// <summary>比较用的启动目标：快捷方式目标优先，其次把路径型 AppID 当成目标。</summary>
    private static string? SearchTargetOf(InstalledApp app)
    {
        if (!string.IsNullOrWhiteSpace(app.UsageTargetPath)) return app.UsageTargetPath.Trim().ToUpperInvariant();
        var id = app.AppUserModelId?.Trim();
        return id is { Length: > 0 } && Path.IsPathRooted(id) && id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? id.ToUpperInvariant() : null;
    }

    private static string CreateShortcut(string directory, string fileName, string targetPath)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
        var shell = Activator.CreateInstance(shellType)!;
        try
        {
            var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { path })!;
            try
            {
                var shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut,
                    new object[] { Path.GetDirectoryName(targetPath)! });
                shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally { Marshal.ReleaseComObject(shortcut); }
        }
        finally { Marshal.ReleaseComObject(shell); }
        return path;
    }
}
