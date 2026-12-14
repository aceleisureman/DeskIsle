using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using DesktopOrganizer.Models;

namespace DesktopOrganizer.Services;

internal sealed partial class PanelDataService
{
    private readonly SemaphoreSlim _directoryIconGate = new(2, 2);
    private sealed record DirectoryIconSnapshot(ImageSource? Icon, long CreatedAt);
    private readonly Dictionary<string, DirectoryIconSnapshot> _directoryIcons = new(StringComparer.OrdinalIgnoreCase);
    // 正在读取中的图标。可见行的 Loaded / DataContextChanged / IsVisibleChanged 会各触发一次请求，
    // 不去重的话同一项会被并发读好几遍：日志里出现过 12 项的目录被请求 40 次、而且切换中途全部作废。
    private readonly HashSet<string> _directoryIconsInFlight = new(StringComparer.OrdinalIgnoreCase);

    private static void ReadDirectoryEntries(string path, List<DirectoryEntry> entries, CancellationToken token)
    {
        // 单次枚举同时读取文件类型；列表不再等待每个文件的 Shell 图标。
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.Hidden,
            ReturnSpecialDirectories = false,
        };
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
        {
            if (token.IsCancellationRequested) return;
            try
            {
                var attributes = item.Attributes;
                // 文件在枚举后被删除或被浏览器重命名时，跳过这一项，保留其他结果。
                if (attributes == (FileAttributes)(-1) || (attributes & FileAttributes.Hidden) != 0) continue;
                entries.Add(new DirectoryEntry
                {
                    Name = item.Name,
                    FullPath = item.FullName,
                    IsDirectory = (attributes & FileAttributes.Directory) != 0,
                });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // 由可见行在 UI 线程发起；后台仅提取冻结图标，返回 UI 线程再更新绑定。
    public async Task EnsureDirectoryIconsAsync(IEnumerable<DirectoryEntry> entries, Func<bool> isCurrent)
    {
        // 已经有人读的就跳过，别排队读第二遍。
        var pending = entries
            .Where(entry => entry.Icon is null && !_directoryIconsInFlight.Contains(entry.FullPath))
            .ToArray();
        if (pending.Length == 0 || !isCurrent()) return;
        var stamp = PanelEventLog.Stamp();
        var waited = PanelEventLog.Stamp();
        await _directoryIconGate.WaitAsync();
        var gateMs = PanelEventLog.Elapsed(waited);
        var done = 0;
        var skipped = 0;
        var iconMs = 0.0;
        try
        {
            foreach (var entry in pending)
            {
                if (!isCurrent()) break;
                if (entry.Icon is not null) continue;
                if (_directoryIcons.TryGetValue(entry.FullPath, out var cached)
                    && Environment.TickCount64 - cached.CreatedAt < (cached.Icon is null ? 10_000 : 30_000))
                {
                    entry.Icon = cached.Icon;
                    done++;
                    continue;
                }
                // 别的可见行已经在读同一项了。
                if (!_directoryIconsInFlight.Add(entry.FullPath)) { skipped++; continue; }

                try
                {
                    var iconStamp = PanelEventLog.Stamp();
                    var icon = await Task.Run(() => GetIcon(entry.FullPath));
                    iconMs += PanelEventLog.Elapsed(iconStamp);
                    if (_directoryIcons.Count >= 512 && !_directoryIcons.ContainsKey(entry.FullPath))
                        _directoryIcons.Remove(_directoryIcons.MinBy(item => item.Value.CreatedAt).Key);
                    _directoryIcons[entry.FullPath] = new DirectoryIconSnapshot(icon, Environment.TickCount64);
                    if (!isCurrent()) break;
                    entry.Icon = icon;
                    done++;
                }
                finally
                {
                    _directoryIconsInFlight.Remove(entry.FullPath);
                }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"后台读取目录图标失败：{ex.Message}"); }
        finally
        {
            _directoryIconGate.Release();
            PanelEventLog.Event("icons.directory", PanelEventLog.Elapsed(stamp),
                $"offered={pending.Length} done={done} inFlight={skipped} gateWait={gateMs:0.0}ms iconWork={iconMs:0.0}ms");
        }
    }
}
