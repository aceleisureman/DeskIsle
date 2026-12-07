using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using DesktopOrganizer.Services;

internal static partial class Program
{
    private static async Task VerifyChromeBookmarks(string output)
    {
        var fixture = Path.Combine(output, "chrome-bookmark-fixture-" + Guid.NewGuid().ToString("N"), "User Data");
        Directory.CreateDirectory(fixture);
        var defaultPath = WriteBookmarkFixture(fixture, "Default", """
            {"roots":{
              "bookmark_bar":{"id":"1","type":"folder","name":"Bookmarks bar","children":[
                {"id":"10","type":"url","name":"重复","url":"https://example.test/?a=1&b=2"},
                {"id":"11","type":"folder","name":"同名目录","children":[
                  {"id":"12","type":"url","name":"","url":"https://example.test/untitled"},
                  {"id":"13","type":"folder","name":"深层","children":[
                    {"id":"14","type":"url","name":"嵌套","url":"https://example.test/nested"}]}]},
                {"id":"15","type":"folder","name":"同名目录","children":[]},
                {"id":"16","type":"url","name":"重复","url":"https://example.test/?a=1&b=2"},
                {"type":"folder","name":" ","children":[]}]},
              "other":{"id":"2","type":"folder","name":"Other bookmarks","children":[]},
              "synced":{"id":"3","type":"folder","name":"Mobile bookmarks","children":[]},
              "account_bookmark_bar":{"id":"5","type":"folder","name":"Account bookmarks bar","children":[
                {"id":"21","type":"url","name":"账号书签","url":"https://example.test/account"}]},
              "account_other":{"id":"6","type":"folder","name":"Other account bookmarks","children":[]},
              "account_synced":{"id":"7","type":"folder","name":"Mobile account bookmarks","children":[]},
              "custom_root":{"id":"4","type":"folder","name":"企业书签","children":[
                {"id":"20","type":"url","name":"企业","url":"https://example.test/managed"}]},
              "metadata":{"note":"not a bookmark root"}
            }}
            """);
        WriteBookmarkFixture(fixture, "Profile 2", """
            {"roots":{"bookmark_bar":{"id":"1","type":"folder","name":"bar","children":[
              {"id":"30","type":"url","name":"第二个配置","url":"https://example.test/profile2"}]}}}
            """);
        WriteBookmarkFixture(fixture, "Profile 10", """
            {"roots":{"bookmark_bar":{"id":"1","type":"folder","name":"bar","children":[]}}}
            """);
        Directory.CreateDirectory(Path.Combine(fixture, "Profile 99"));
        WriteBookmarkFixture(fixture, "Guest Profile", "{broken ignored guest data");
        WriteBookmarkFixture(fixture, "Profile wrong", "{broken ignored unrelated data");
        var statePath = Path.Combine(fixture, "Local State");
        File.WriteAllText(statePath, """
            {"profile":{"last_used":"Profile 2","info_cache":{
              "Profile 2":{"name":"工作配置"},"Default":{"name":"个人配置"},
              "Profile 99":{"name":"未使用配置"},"../outside":{"name":"ignored"}}}}
            """);
        var historyPath = Path.Combine(fixture, "Default", "History");
        File.WriteAllText(historyPath, "unrelated browser data must remain unopened");
        var before = HashChromeInputs(fixture);
        var executable = Path.Combine(fixture, "Chrome Bin", "chrome.exe");
        var service = new ChromeBookmarkService(fixture, executable);
        ChromeBookmarkSnapshot snapshot;
        // 模拟 Chrome 持有可写句柄；同时将无关浏览数据锁为不可读。
        using (var localStateWriter = new FileStream(statePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        using (var bookmarkWriter = new FileStream(defaultPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        using (var unrelatedLock = new FileStream(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            snapshot = await service.ReadAsync(true, CancellationToken.None);
        }
        Check(!snapshot.IsPartial && snapshot.Profiles.Select(p => p.DirectoryName).SequenceEqual(new[] { "Default", "Profile 2", "Profile 10" }),
            "Chrome reads Default and numeric Profile directories in stable order, skipping missing and unrelated profiles");
        Check(snapshot.PreferredProfileDirectory == "Profile 2" && snapshot.Profiles[1].DisplayName == "工作配置"
            && snapshot.Profiles[0].DisplayName == "个人配置", "Chrome Local State supplies profile names and last_used preference");
        var profile = snapshot.Profiles[0];
        Check(profile.Roots.Select(r => r.Title).SequenceEqual(new[] { "书签栏", "其他书签", "移动设备书签", "账号书签栏", "账号其他书签", "账号移动设备书签", "企业书签" })
            && profile.Roots.Select(r => r.Id).Distinct().Count() == 7,
            "Chrome localizes known roots and retains unknown folder roots exactly once");
        var bar = profile.Roots[0];
        Check(bar.Children.Select(c => c.Id).Take(4).SequenceEqual(new[] { "10", "11", "15", "16" }),
            "Chrome retains source child order and distinct duplicate folders and URLs");
        Check(bar.Children[2].IsFolder && bar.Children[2].Children.Count == 0
            && bar.Children[4].IsFolder && bar.Children[4].Title == "未命名文件夹",
            "Chrome preserves empty folders and supplies a name for untitled folders");
        Check(profile.Bookmarks.Select(b => b.Id).SequenceEqual(new[] { "10", "12", "14", "16", "21", "20" })
            && profile.Bookmarks.All(b => !b.IsFolder), "Chrome flat search list includes every leaf in depth-first source order");
        Check(ReferenceEquals(profile.Bookmarks, profile.Bookmarks), "Chrome caches each profile's flattened bookmark list");
        Check(profile.Bookmarks[1].Title == "https://example.test/untitled"
            && profile.Bookmarks[2].FolderPath == "书签栏 / 同名目录 / 深层", "Chrome supplies untitled URL text and nested folder breadcrumbs");
        Check(bar.ActionLabel.Length > 0 && profile.Bookmarks[0].ActionLabel.Length > 0
            && profile.Bookmarks[2].Detail.Contains("深层", StringComparison.Ordinal), "Chrome entries expose folder and bookmark action/detail text");
        Check(ReferenceEquals(snapshot, await service.ReadAsync(false, CancellationToken.None)),
            "Chrome reuses its snapshot while bookmark files and profile metadata are unchanged");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var cancelCount = 0;
            foreach (var force in new[] { false, true })
            {
                try { await service.ReadAsync(force, cancelled.Token); }
                catch (OperationCanceledException) { cancelCount++; }
            }
            Check(cancelCount == 2, "Chrome honors pre-cancellation for cached and forced reads");
        }
        // 直接持有内部读取门，确保等待中的取消也会完成，不依赖大文件读取时序。
        var gate = (SemaphoreSlim)typeof(ChromeBookmarkService).GetField("_readGate", PrivateInstance)!.GetValue(service)!;
        await gate.WaitAsync();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var pending = service.ReadAsync(true, cancellation.Token);
            cancellation.Cancel();
            var cancelled = false;
            try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "Chrome cancels a read while waiting for another scan");
        }
        finally { gate.Release(); }

        var specialUrl = "https://example.test/path?q=中文 words&next=\"quoted\"#fragment";
        var specialEntry = new ChromeBookmarkEntry("arguments", "参数", specialUrl, "", Array.Empty<ChromeBookmarkEntry>());
        var start = service.BuildOpenStartInfo(snapshot.Profiles[1], specialEntry);
        Check(start is not null && start.FileName == executable && !start.UseShellExecute && start.Arguments.Length == 0
            && start.ArgumentList.SequenceEqual(new[] { "--user-data-dir=" + Path.GetFullPath(fixture), "--profile-directory=Profile 2", specialUrl }),
            "Chrome launch arguments retain the exact executable, user data, source profile and complete URL without shell quoting");
        var badProfile = new ChromeBookmarkProfile("../other", "invalid", Array.Empty<ChromeBookmarkEntry>());
        var badEntry = specialEntry with { Url = "--load-extension=bad" };
        Check(service.BuildOpenStartInfo(profile, bar) is null && service.BuildOpenStartInfo(badProfile, specialEntry) is null
            && service.BuildOpenStartInfo(profile, badEntry) is null && !service.Open(profile, bar),
            "Chrome ignores folder and invalid launch requests without starting a browser");
        var after = HashChromeInputs(fixture);
        Check(HashesMatch(before, after), "Chrome snapshot, cache, cancellation and launch-info operations preserve every source file hash");

        File.WriteAllText(statePath, """{"profile":{"last_used":"Profile 10","info_cache":{"Default":{"name":"刷新名称"}}}}""");
        File.WriteAllText(defaultPath, """
            {"roots":{"bookmark_bar":{"id":"1","type":"folder","name":"bar","children":[
              {"id":"fresh","type":"url","name":"刷新书签","url":"https://example.test/refreshed"}]}}}
            """);
        var refreshed = await service.ReadAsync(true, CancellationToken.None);
        Check(!ReferenceEquals(snapshot, refreshed) && refreshed.Profiles[0].Bookmarks.Single().Id == "fresh"
            && refreshed.Profiles[0].DisplayName == "刷新名称", "Chrome force refresh rereads bookmarks and Local State immediately");
        Check(refreshed.PreferredProfileDirectory == "Default", "Chrome prefers a populated Default when last_used contains no bookmarks");
        File.WriteAllText(defaultPath, """
            {"roots":{"bookmark_bar":{"id":"1","type":"folder","name":"bar","children":[
              {"id":"expired","type":"url","name":"缓存过期","url":"https://example.test/expired"}]}}}
            """);
        var changed = await service.ReadAsync(false, CancellationToken.None);
        Check(changed.Profiles[0].Bookmarks.Single().Id == "expired",
            "Chrome detects a changed bookmark file on the next read without a cache timeout");
        Check(ReferenceEquals(refreshed.Profiles[1], changed.Profiles[1])
            && ReferenceEquals(refreshed.Profiles[2], changed.Profiles[2]),
            "Chrome retains parsed trees for profiles whose bookmark files did not change");
        Check(ReferenceEquals(changed, await service.ReadAsync(false, CancellationToken.None)),
            "Chrome retains the new snapshot after changed files have been read");

        WriteBookmarkFixture(fixture, "Profile 3", "{malformed bookmarks");
        var damaged = await service.ReadAsync(true, CancellationToken.None);
        Check(damaged.IsPartial && damaged.Profiles.Count == 3 && damaged.Profiles[0].Bookmarks.Count == 1,
            "Chrome isolates malformed profiles and still returns all readable profiles");
        File.WriteAllText(statePath, "{malformed local state");
        var damagedState = await service.ReadAsync(true, CancellationToken.None);
        Check(damagedState.IsPartial && damagedState.Profiles.Count == 3 && damagedState.PreferredProfileDirectory == "Default",
            "Chrome falls back to directory discovery when Local State is malformed");
        var missing = await new ChromeBookmarkService(Path.Combine(fixture, "missing"), executable).ReadAsync(true, CancellationToken.None);
        Check(!missing.IsPartial && missing.Profiles.Count == 0 && missing.PreferredProfileDirectory is null,
            "Chrome missing installation data yields a complete empty snapshot");
        var stateMissingRoot = Path.Combine(fixture, "No Local State");
        WriteBookmarkFixture(stateMissingRoot, "Default", """{"roots":{"bookmark_bar":{"type":"folder","children":[]}}}""");
        var stateMissing = await new ChromeBookmarkService(stateMissingRoot, executable).ReadAsync(true, CancellationToken.None);
        Check(!stateMissing.IsPartial && stateMissing.Profiles.Count == 1 && stateMissing.PreferredProfileDirectory == "Default",
            "Chrome discovers readable profiles without Local State");
        var noWritesBefore = HashChromeInputs(fixture);
        await service.ReadAsync(true, CancellationToken.None);
        Check(HashesMatch(noWritesBefore, HashChromeInputs(fixture)), "Chrome partial-success reads also preserve source file hashes");

        // 真实资料只记录数量和输入文件校验值，不输出标题、网址或 Local State 内容。
        var liveDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data");
        var liveBefore = HashChromeInputs(liveDirectory);
        var live = await new ChromeBookmarkService().ReadAsync(true, CancellationToken.None);
        var liveAfter = HashChromeInputs(liveDirectory);
        Check(HashesMatch(liveBefore, liveAfter), "Chrome default service leaves live Local State and Bookmarks hashes unchanged");
        Check(live.PreferredProfileDirectory is null || live.Profiles.Any(p => p.DirectoryName == live.PreferredProfileDirectory),
            "Chrome live preferred profile always belongs to its returned snapshot");
        WriteJson(Path.Combine(output, "chrome-bookmarks-summary.json"), new
        {
            RecordedAt = DateTimeOffset.Now,
            FixtureChecks = new { Profiles = snapshot.Profiles.Count, Bookmarks = snapshot.Profiles.Sum(p => p.Bookmarks.Count),
                ReadOnlyHashesMatch = HashesMatch(before, after), PartialProfiles = damaged.IsPartial },
            Live = new { Profiles = live.Profiles.Count, Bookmarks = live.Profiles.Sum(p => p.Bookmarks.Count),
                live.PreferredProfileDirectory, live.IsPartial, InputFiles = liveBefore.Count,
                ReadOnlyHashesMatch = HashesMatch(liveBefore, liveAfter),
                ProfileCounts = live.Profiles.Select(p => new { p.DirectoryName, Roots = p.Roots.Count, Bookmarks = p.Bookmarks.Count }) }
        });
    }

    private static string WriteBookmarkFixture(string directory, string profile, string content)
    {
        var folder = Path.Combine(directory, profile);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Bookmarks");
        File.WriteAllText(path, content);
        return path;
    }

    private static Dictionary<string, string> HashChromeInputs(string userDataDirectory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(userDataDirectory)) return result;
        var paths = new List<string> { Path.Combine(userDataDirectory, "Local State") };
        foreach (var directory in Directory.EnumerateDirectories(userDataDirectory))
        {
            var name = Path.GetFileName(directory);
            if (name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
                    && name.Length > 8 && name.AsSpan(8).IndexOfAnyExceptInRange('0', '9') < 0)
                paths.Add(Path.Combine(directory, "Bookmarks"));
        }
        foreach (var path in paths)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                result[Path.GetRelativePath(userDataDirectory, path)] = Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return result;
    }

    private static bool HashesMatch(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
        => before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
}
