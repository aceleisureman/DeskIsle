using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Models;

namespace DesktopOrganizer.Services;

/// <summary>应用目录的可丢弃磁盘快照；独立于用户配置，读取失败不影响实时扫描。</summary>
internal static class ApplicationCatalogCache
{
    private const int Version = 1;
    private const int MaxEntries = 5000;
    private const long MaxBytes = 32 * 1024 * 1024;
    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DesktopOrganizer", "Cache", "applications-v1.json");

    internal sealed record Entry(string Name, string? Path, string? AppId, string? Target, bool MatchTarget, byte[]? Icon);
    internal sealed record Snapshot(int Schema, DateTime SavedUtc, Entry[] Apps, Entry[] SystemApps);
    internal sealed record Catalog(IReadOnlyList<InstalledApp> Apps, IReadOnlyList<InstalledApp> SystemApps);

    internal static Catalog? Read()
    {
        try
        {
            var file = new FileInfo(CachePath);
            if (!file.Exists || file.Length > MaxBytes) return null;
            using var stream = file.OpenRead();
            var snapshot = JsonSerializer.Deserialize<Snapshot>(stream);
            if (snapshot is null || snapshot.Schema != Version || snapshot.Apps is null || snapshot.SystemApps is null
                || snapshot.Apps.Length + snapshot.SystemApps.Length > MaxEntries
                || snapshot.SavedUtc > DateTime.UtcNow.AddMinutes(5)
                || DateTime.UtcNow - snapshot.SavedUtc > TimeSpan.FromDays(7)) return null;
            return new Catalog(Restore(snapshot.Apps), Restore(snapshot.SystemApps));
        }
        catch (Exception ex) { Debug.WriteLine($"应用缓存读取失败，改用实时扫描：{ex.Message}"); return null; }
    }

    private static IReadOnlyList<InstalledApp> Restore(IEnumerable<Entry> entries)
    {
        var result = new List<InstalledApp>();
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Path)) continue;
            if (!SystemStartAppCatalog.IsShellAppPath(entry.Path) && !File.Exists(entry.Path) && !Directory.Exists(entry.Path)) continue;
            BitmapSource? icon = null;
            if (entry.Icon is { Length: > 0 and < 524288 })
            {
                try
                {
                    using var stream = new MemoryStream(entry.Icon, writable: false);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 64;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    icon = bitmap;
                }
                catch { /* 单个损坏图标不丢弃整个目录。 */ }
            }
            result.Add(new InstalledApp { Name = entry.Name, ExePath = entry.Path, AppUserModelId = entry.AppId,
                UsageTargetPath = entry.Target, CanMatchUsageTarget = entry.MatchTarget, Icon = icon });
        }
        return result;
    }

    internal static void Save(IReadOnlyList<InstalledApp> apps, IReadOnlyList<InstalledApp> systemApps)
    {
        string? temporary = null;
        try
        {
            if (apps.Count + systemApps.Count > MaxEntries || apps.Count + systemApps.Count == 0) return;
            var snapshot = new Snapshot(Version, DateTime.UtcNow, apps.Select(Capture).ToArray(), systemApps.Select(Capture).ToArray());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if (bytes.Length > MaxBytes) return;
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            temporary = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, CachePath, overwrite: true);
        }
        catch (Exception ex) { Debug.WriteLine($"应用缓存保存失败：{ex.Message}"); }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static Entry Capture(InstalledApp app)
    {
        byte[]? bytes = null;
        if (app.Icon is BitmapSource { IsFrozen: true } bitmap)
        {
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                if (stream.Length < 524288) bytes = stream.ToArray();
            }
            catch { /* 图标缺失仍缓存应用名称和启动信息。 */ }
        }
        return new Entry(app.Name, app.ExePath, app.AppUserModelId, app.UsageTargetPath, app.CanMatchUsageTarget, bytes);
    }
}
