using System.IO;
using System.Windows.Media;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;

namespace DesktopOrganizer.Services;

internal sealed partial class PanelDataService
{
    private readonly record struct CatalogFileStamp(bool Directory, long Length, long LastWriteTicks);
    private sealed record CatalogIconStamp(CatalogFileStamp? Entry, string? TargetPath, CatalogFileStamp? Target);
    private sealed record CatalogIconSnapshot(CatalogIconStamp Stamp, ImageSource? Icon, long CreatedAt);
    // 仅由串行应用扫描工作访问；每轮淘汰已移除的入口，并限制图标缓存数量。
    private Dictionary<string, CatalogIconSnapshot> _catalogIcons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string? UserStartMenuRoot = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
    private static readonly string? CommonStartMenuRoot = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);

    /// <summary>
    /// 折叠重复的启动入口。机器级与用户级开始菜单各放一份同名快捷方式时，
    /// 目标相同但工作目录不同，会被当成两个程序；这里按启动身份只保留一条。
    /// </summary>
    internal static List<InstalledApp> MergeDuplicateLaunchEntries(IEnumerable<InstalledApp> apps)
    {
        var result = new List<InstalledApp>();
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var app in apps)
        {
            if (app is null) continue;
            var key = LaunchIdentity.Of(app.Name, app.ExePath, app.UsageTargetPath, app.AppUserModelId,
                hasArguments: !app.CanMatchUsageTarget);
            if (key is null)
            {
                result.Add(app);
                continue;
            }
            if (!slots.TryGetValue(key, out var slot))
            {
                slots[key] = result.Count;
                result.Add(app);
                continue;
            }
            // 同一程序的多个入口：保留更可信的一份，来源相同时保留先扫描到的一份。
            if (PreferLaunchEntry(app, result[slot])) result[slot] = app;
        }
        return result;
    }

    /// <summary>
    /// 系统应用目录会把部分 Win32 程序再列一次，且用 exe 路径充当 AppID（例如 shell:AppsFolder\D:\App\app.exe）。
    /// 开始菜单里已有指向同一可执行文件的快捷方式时，只保留快捷方式，否则搜索会出现两条同名结果。
    /// </summary>
    internal static List<InstalledApp> DropDuplicateSystemApps(IReadOnlyList<InstalledApp> installed,
        IEnumerable<InstalledApp> systemApps)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in installed)
        {
            foreach (var path in new[] { app.UsageTargetPath, app.ExePath })
                if (NormalizeAppPath(path) is { } normalized && IsApplicationEntry(normalized)) targets.Add(normalized);
            if (!string.IsNullOrWhiteSpace(app.AppUserModelId)) ids.Add(app.AppUserModelId.Trim());
        }

        var result = new List<InstalledApp>();
        foreach (var app in systemApps)
        {
            var id = app.AppUserModelId?.Trim();
            // 快捷方式声明了同一个 AppID 时，系统条目只是同一程序的第二个入口。
            if (id is { Length: > 0 } && ids.Contains(id)) continue;
            var target = NormalizeAppPath(app.UsageTargetPath) ?? PathLikeAppId(id);
            if (target is not null && targets.Contains(target)) continue;
            result.Add(app);
        }
        return result;
    }

    /// <summary>AppsFolder 里以可执行文件路径充当的 AppID，就是该程序本身。</summary>
    private static string? PathLikeAppId(string? appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId) || !Path.IsPathRooted(appUserModelId)
            || !IsApplicationEntry(appUserModelId)) return null;
        return NormalizeAppPath(appUserModelId);
    }

    /// <summary>用户级开始菜单覆盖机器级；同级时只接受带图标的一方，保证结果稳定。</summary>
    internal static bool PreferLaunchEntry(InstalledApp candidate, InstalledApp kept)
    {
        var candidateRank = EntrySourceRank(candidate.ExePath);
        var keptRank = EntrySourceRank(kept.ExePath);
        if (candidateRank != keptRank) return candidateRank < keptRank;
        return kept.Icon is null && candidate.Icon is not null;
    }

    private static int EntrySourceRank(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 3;
        if (IsUnder(path, UserStartMenuRoot)) return 0;
        if (IsUnder(path, CommonStartMenuRoot)) return 1;
        return 2;
    }

    private static bool IsUnder(string path, string? root) => root is { Length: > 0 }
        && path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private void LoadCatalogIcons(IEnumerable<InstalledApp> apps, bool force)
    {
        var next = new Dictionary<string, CatalogIconSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (string.IsNullOrWhiteSpace(app.ExePath)) continue;
            var stamp = new CatalogIconStamp(ReadCatalogFileStamp(app.ExePath),
                app.UsageTargetPath, ReadCatalogFileStamp(app.UsageTargetPath));
            var now = Environment.TickCount64;
            if (!force && _catalogIcons.TryGetValue(app.ExePath, out var cached)
                && stamp.Entry is not null && cached.Stamp == stamp
                && now - cached.CreatedAt < (cached.Icon is null ? 30_000 : 1_800_000))
            {
                app.Icon = cached.Icon;
            }
            else
            {
                app.Icon = ResolveCatalogIcon(app);
                cached = new CatalogIconSnapshot(stamp, app.Icon, Environment.TickCount64);
            }
            if (next.Count < 2048) next[app.ExePath] = cached;
        }
        _catalogIcons = next;
    }

    private static ImageSource? ResolveCatalogIcon(InstalledApp app)
    {
        var icon = ShellFolderIcons.ForPath(app.ExePath!, targetSize: 96);
        if (AppIconPixels.Inspect(icon).Visible) return icon;

        // Jumbo 列表不可用时保留原有 Shell 图标路径。
        icon = GetIcon(app.ExePath!);
        if (AppIconPixels.Inspect(icon).Visible) return icon;

        if (string.IsNullOrWhiteSpace(app.UsageTargetPath)
            || app.UsageTargetPath.Equals(app.ExePath, StringComparison.OrdinalIgnoreCase)) return null;

        // 快捷方式入口图标损坏或缺失时，用目标程序的图标补齐。
        icon = ShellFolderIcons.ForPath(app.UsageTargetPath, targetSize: 96);
        if (AppIconPixels.Inspect(icon).Visible) return icon;
        icon = GetIcon(app.UsageTargetPath);
        return AppIconPixels.Inspect(icon).Visible ? icon : null;
    }

    private static CatalogFileStamp? ReadCatalogFileStamp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var file = new FileInfo(path);
            if (file.Exists) return new CatalogFileStamp(false, file.Length, file.LastWriteTimeUtc.Ticks);
            var directory = new DirectoryInfo(path);
            return directory.Exists ? new CatalogFileStamp(true, 0, directory.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static List<InstalledApp> ReuseCatalogEntries(IEnumerable<InstalledApp> scanned,
        IReadOnlyList<InstalledApp> previous)
    {
        var lookup = previous.ToLookup(app => app.ExePath ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        return scanned.OrderBy(app => app.Name, NameIndex.NameComparer)
            .ThenBy(app => app.ExePath, StringComparer.OrdinalIgnoreCase)
            .Select(app => lookup[app.ExePath ?? string.Empty].FirstOrDefault(old =>
                old.Name == app.Name
                && old.AppUserModelId == app.AppUserModelId
                && old.UsageTargetPath == app.UsageTargetPath
                && old.CanMatchUsageTarget == app.CanMatchUsageTarget
                && ReferenceEquals(old.Icon, app.Icon)) ?? app).ToList();
    }
}
