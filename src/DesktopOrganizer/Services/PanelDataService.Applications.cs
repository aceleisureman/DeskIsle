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
                app.Icon = GetIcon(app.ExePath);
                cached = new CatalogIconSnapshot(stamp, app.Icon, Environment.TickCount64);
            }
            if (next.Count < 2048) next[app.ExePath] = cached;
        }
        _catalogIcons = next;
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
