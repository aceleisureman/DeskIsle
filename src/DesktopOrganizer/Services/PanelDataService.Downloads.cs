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
        var pending = entries.Where(entry => entry.Icon is null).ToArray();
        if (pending.Length == 0 || !isCurrent()) return;
        await _directoryIconGate.WaitAsync();
        try
        {
            foreach (var entry in pending)
            {
                if (!isCurrent()) return;
                if (entry.Icon is not null) continue;
                if (_directoryIcons.TryGetValue(entry.FullPath, out var cached)
                    && Environment.TickCount64 - cached.CreatedAt < (cached.Icon is null ? 10_000 : 30_000))
                {
                    entry.Icon = cached.Icon;
                    continue;
                }

                var icon = await Task.Run(() => GetIcon(entry.FullPath));
                if (_directoryIcons.Count >= 512 && !_directoryIcons.ContainsKey(entry.FullPath))
                    _directoryIcons.Remove(_directoryIcons.MinBy(item => item.Value.CreatedAt).Key);
                _directoryIcons[entry.FullPath] = new DirectoryIconSnapshot(icon, Environment.TickCount64);
                if (!isCurrent()) return;
                entry.Icon = icon;
            }
        }
        catch (Exception ex) { Debug.WriteLine($"后台读取目录图标失败：{ex.Message}"); }
        finally { _directoryIconGate.Release(); }
    }
}
