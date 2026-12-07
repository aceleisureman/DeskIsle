using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopOrganizer.Services;

internal sealed record ChromeBookmarkEntry(
    string Id, string Title, string? Url, string FolderPath, IReadOnlyList<ChromeBookmarkEntry> Children)
{
    // 空文件夹同样是文件夹，不能以 Children.Count 判断。
    public bool IsFolder => Url is null;
    public string Detail => IsFolder
        ? $"{Children.Count} 项" + (FolderPath.Length == 0 ? "" : $" · {FolderPath}")
        : FolderPath.Length == 0 ? Url! : $"{FolderPath} · {Url}";
    public string ActionLabel => IsFolder ? "打开文件夹" : "用 Chrome 打开";
}

internal sealed record ChromeBookmarkProfile(
    string DirectoryName, string DisplayName, IReadOnlyList<ChromeBookmarkEntry> Roots)
{
    public IReadOnlyList<ChromeBookmarkEntry> Bookmarks { get; } = Flatten(Roots);

    private static IReadOnlyList<ChromeBookmarkEntry> Flatten(IReadOnlyList<ChromeBookmarkEntry> entries)
    {
        var bookmarks = new List<ChromeBookmarkEntry>();
        void Visit(IReadOnlyList<ChromeBookmarkEntry> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsFolder) Visit(node.Children);
                else bookmarks.Add(node);
            }
        }
        Visit(entries);
        return bookmarks.AsReadOnly();
    }
}

internal sealed record ChromeBookmarkSnapshot(
    IReadOnlyList<ChromeBookmarkProfile> Profiles, string? PreferredProfileDirectory, bool IsPartial, long CreatedAt);

/// <summary>仅从当前用户的 Chrome User Data 读取 Local State 和各配置的 Bookmarks。</summary>
internal sealed class ChromeBookmarkService
{
    private readonly string _userDataDirectory;
    private readonly string? _chromeExecutablePath;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private ChromeBookmarkSnapshot? _cached;
    private sealed record FileStamp(bool Exists, long Length, long LastWriteTicks);
    private sealed record MetadataCache(FileStamp Stamp, ProfileMetadata Metadata);
    private sealed record ProfileCache(FileStamp Stamp, ChromeBookmarkProfile Profile, bool IsPartial);
    private sealed record ReadResult(ChromeBookmarkSnapshot Snapshot, MetadataCache? Metadata,
        Dictionary<string, ProfileCache> Profiles);
    private MetadataCache? _metadataCache;
    private Dictionary<string, ProfileCache> _profileCache = new(StringComparer.OrdinalIgnoreCase);

    public ChromeBookmarkService() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data")) { }

    internal ChromeBookmarkService(string userDataDirectory, string? chromeExecutablePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataDirectory);
        _userDataDirectory = Path.GetFullPath(userDataDirectory);
        _chromeExecutablePath = chromeExecutablePath;
    }

    public async Task<ChromeBookmarkSnapshot> ReadAsync(bool force, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 每次在后台核对文件签名，只解析变化的配置；强制刷新绕过解析缓存。
            // 缓存和快照一起发布，取消的扫描不会留下半更新的缓存。
            var result = await Task.Run(() => ReadCoreAsync(force, cancellationToken), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _metadataCache = result.Metadata;
            _profileCache = result.Profiles;
            return _cached = result.Snapshot;
        }
        finally { _readGate.Release(); }
    }

    public bool Open(ChromeBookmarkProfile profile, ChromeBookmarkEntry entry)
    {
        try
        {
            var start = BuildOpenStartInfo(profile, entry);
            if (start is null) return false;
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            Debug.WriteLine($"Chrome 书签启动失败：{ex.Message}");
            return false;
        }
    }

    internal ProcessStartInfo? BuildOpenStartInfo(ChromeBookmarkProfile profile, ChromeBookmarkEntry entry)
    {
        if (profile is null || entry is null || !IsProfileDirectory(profile.DirectoryName) || entry.IsFolder
            || !Uri.TryCreate(entry.Url, UriKind.Absolute, out _)) return null;
        var executable = _chromeExecutablePath ?? FindChromeExecutable();
        if (string.IsNullOrWhiteSpace(executable)) return null;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        // ArgumentList 保留空格、引号和完整查询参数，不经过 shell 或默认浏览器关联。
        start.ArgumentList.Add("--user-data-dir=" + _userDataDirectory);
        start.ArgumentList.Add("--profile-directory=" + profile.DirectoryName);
        start.ArgumentList.Add(entry.Url!);
        return start;
    }

    private async Task<ReadResult> ReadCoreAsync(bool force, CancellationToken token)
    {
        var metadataPath = Path.Combine(_userDataDirectory, "Local State");
        MetadataCache? nextMetadata = null;
        ProfileMetadata metadata;
        try
        {
            var stamp = ReadStamp(metadataPath);
            if (!force && _metadataCache is { } cachedMetadata && cachedMetadata.Stamp == stamp)
            {
                metadata = cachedMetadata.Metadata;
                nextMetadata = cachedMetadata;
            }
            else
            {
                metadata = await ReadMetadataAsync(token).ConfigureAwait(false);
                // 文件写入期间得到的内容下次重试，不把短暂读取失败固定为缓存。
                if (!metadata.IsPartial && ReadStamp(metadataPath) == stamp)
                    nextMetadata = new MetadataCache(stamp, metadata);
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            metadata = new ProfileMetadata(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), null, true);
        }
        var partial = metadata.IsPartial;
        var directories = new HashSet<string>(metadata.Names.Keys, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_userDataDirectory))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(directory);
                if (IsProfileDirectory(name)) directories.Add(name);
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (IsReadFailure(ex)) { partial = true; }

        var profiles = new List<ChromeBookmarkProfile>();
        var nextProfiles = new Dictionary<string, ProfileCache>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories.OrderBy(ProfileOrder).ThenBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var bookmarksPath = Path.Combine(_userDataDirectory, directory, "Bookmarks");
                // 未使用的配置可能没有书签文件，不用异常作为常规扫描分支。
                var stamp = ReadStamp(bookmarksPath);
                if (!stamp.Exists) continue;
                var displayName = metadata.Names.GetValueOrDefault(directory)
                    ?? (directory.Equals("Default", StringComparison.OrdinalIgnoreCase) ? "默认配置" : directory);
                if (!force && _profileCache.TryGetValue(directory, out var cachedProfile) && cachedProfile.Stamp == stamp)
                {
                    // Local State 只改变配置名称时沿用书签树，不重复解析或扁平化。
                    var profile = cachedProfile.Profile.DisplayName == displayName
                        ? cachedProfile.Profile
                        : cachedProfile.Profile with { DisplayName = displayName };
                    profiles.Add(profile);
                    nextProfiles[directory] = cachedProfile with { Profile = profile };
                    partial |= cachedProfile.IsPartial;
                    continue;
                }
                using var document = await ReadJsonAsync(bookmarksPath, token)
                    .ConfigureAwait(false);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("roots", out var roots)
                    || roots.ValueKind != JsonValueKind.Object)
                {
                    partial = true;
                    continue;
                }
                var profilePartial = false;
                var entries = ReadRoots(roots, directory, token, ref profilePartial);
                var loadedProfile = new ChromeBookmarkProfile(directory, displayName, entries);
                profiles.Add(loadedProfile);
                partial |= profilePartial;
                if (ReadStamp(bookmarksPath) == stamp)
                    nextProfiles[directory] = new ProfileCache(stamp, loadedProfile, profilePartial);
            }
            // 检查后仍可能被浏览器移动或删除，保留竞态保护。
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (IsReadFailure(ex)) { partial = true; }
        }
        token.ThrowIfCancellationRequested();
        var preferred = profiles.FirstOrDefault(p => p.Bookmarks.Count > 0
                && p.DirectoryName.Equals(metadata.LastUsed, StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault(p => p.Bookmarks.Count > 0
                && p.DirectoryName.Equals("Default", StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault(p => p.Bookmarks.Count > 0)
            ?? profiles.FirstOrDefault(p => p.DirectoryName.Equals(metadata.LastUsed, StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault();
        // 内容没变时保留同一份快照和节点对象，避免页面重新构建整棵书签树。
        var snapshot = !force && _cached is { } cached && cached.IsPartial == partial
            && cached.PreferredProfileDirectory == preferred?.DirectoryName
            && cached.Profiles.Count == profiles.Count
            && cached.Profiles.Zip(profiles).All(pair => ReferenceEquals(pair.First, pair.Second))
                ? cached
                : new ChromeBookmarkSnapshot(profiles.AsReadOnly(), preferred?.DirectoryName, partial, Environment.TickCount64);
        return new ReadResult(snapshot, nextMetadata, nextProfiles);
    }

    private static FileStamp ReadStamp(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        return info.Exists ? new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks) : new FileStamp(false, 0, 0);
    }

    private sealed record ProfileMetadata(Dictionary<string, string> Names, string? LastUsed, bool IsPartial);

    private async Task<ProfileMetadata> ReadMetadataAsync(CancellationToken token)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? lastUsed = null;
        var partial = false;
        try
        {
            using var document = await ReadJsonAsync(Path.Combine(_userDataDirectory, "Local State"), token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new ProfileMetadata(names, null, true);
            if (document.RootElement.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object)
            {
                var last = GetText(profile, "last_used");
                if (last is not null && IsProfileDirectory(last)) lastUsed = last;
                if (profile.TryGetProperty("info_cache", out var cache) && cache.ValueKind == JsonValueKind.Object)
                {
                    foreach (var item in cache.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsProfileDirectory(item.Name)) continue;
                        names[item.Name] = GetText(item.Value, "name")?.Trim() is { Length: > 0 } name ? name : item.Name;
                    }
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (IsReadFailure(ex)) { partial = true; }
        return new ProfileMetadata(names, lastUsed, partial);
    }

    private static async Task<JsonDocument> ReadJsonAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 512 }, token).ConfigureAwait(false);
    }

    private static IReadOnlyList<ChromeBookmarkEntry> ReadRoots(JsonElement roots, string directory,
        CancellationToken token, ref bool partial)
    {
        var result = new List<ChromeBookmarkEntry>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, title) in new[] { ("bookmark_bar", "书签栏"), ("other", "其他书签"), ("synced", "移动设备书签"),
            ("account_bookmark_bar", "账号书签栏"), ("account_other", "账号其他书签"), ("account_synced", "账号移动设备书签") })
        {
            if (!roots.TryGetProperty(key, out var node)) continue;
            added.Add(key);
            var entry = ReadEntry(node, "", directory + "/" + key, token, ref partial, title);
            if (entry is not null) result.Add(entry);
        }
        foreach (var root in roots.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!added.Add(root.Name) || !IsFolderNode(root.Value)) continue;
            var entry = ReadEntry(root.Value, "", directory + "/" + root.Name, token, ref partial);
            if (entry is not null) result.Add(entry);
        }
        return result.AsReadOnly();
    }

    private static ChromeBookmarkEntry? ReadEntry(JsonElement node, string parentPath, string fallbackId,
        CancellationToken token, ref bool partial, string? rootTitle = null)
    {
        token.ThrowIfCancellationRequested();
        if (node.ValueKind != JsonValueKind.Object) { partial = true; return null; }
        var id = GetText(node, "id") is { Length: > 0 } sourceId ? sourceId : fallbackId;
        if (rootTitle is not null || IsFolderNode(node))
        {
            var title = rootTitle ?? (GetText(node, "name")?.Trim() is { Length: > 0 } name ? name : "未命名文件夹");
            var children = new List<ChromeBookmarkEntry>();
            if (node.TryGetProperty("children", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var child in nodes.EnumerateArray())
                {
                    var entry = ReadEntry(child, parentPath.Length == 0 ? title : parentPath + " / " + title,
                        fallbackId + "/" + index.ToString(CultureInfo.InvariantCulture), token, ref partial);
                    if (entry is not null) children.Add(entry);
                    index++;
                }
            }
            else partial = true;
            return new ChromeBookmarkEntry(id, title, null, parentPath, children.AsReadOnly());
        }
        var url = GetText(node, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out _)) { partial = true; return null; }
        var leafTitle = GetText(node, "name")?.Trim() is { Length: > 0 } text ? text : url!;
        return new ChromeBookmarkEntry(id, leafTitle, url, parentPath, Array.Empty<ChromeBookmarkEntry>());
    }

    private static bool IsFolderNode(JsonElement node) => node.ValueKind == JsonValueKind.Object
        && (GetText(node, "type") == "folder"
            || node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array);

    private static string? GetText(JsonElement node, string property) => node.ValueKind == JsonValueKind.Object
        && node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsProfileDirectory(string name) => name.Equals("Default", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) && name.Length > 8
            && name.AsSpan(8).IndexOfAnyExceptInRange('0', '9') < 0;

    private static int ProfileOrder(string directory) => directory.Equals("Default", StringComparison.OrdinalIgnoreCase)
        ? -1 : int.TryParse(directory.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : int.MaxValue;

    private static bool IsReadFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or SecurityException or JsonException;

    private static string? FindChromeExecutable()
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName("chrome"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { processes = []; }
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    var path = ExistingChromeExecutable(process.MainModule?.FileName);
                    if (path is not null) return path;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                    or UnauthorizedAccessException or NotSupportedException) { }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }

        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe", writable: false);
                    var path = ExistingChromeExecutable(key?.GetValue(null) as string);
                    if (path is not null) return path;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
            }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        foreach (var subdirectory in new[] { "Bin", "Application" })
        {
            var path = ExistingChromeExecutable(Path.Combine(Environment.GetFolderPath(folder), "Google", "Chrome", subdirectory, "chrome.exe"));
            if (path is not null) return path;
        }
        return null;
    }

    private static string? ExistingChromeExecutable(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var path = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
        return Path.GetFileName(path).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }
}
