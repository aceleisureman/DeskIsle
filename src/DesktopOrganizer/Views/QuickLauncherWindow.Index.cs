using System.Diagnostics;
using System.Windows.Media;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public partial class QuickLauncherWindow
{
    private sealed record IndexSource(string Name, string? Path, ImageSource? Icon, int Priority,
        string? Alias, string DisplayName);
    private sealed record PreparedIndexEntry(string Name, string Path, ImageSource? Icon, int Priority, string Terms);
    private Task<bool>? _indexBuildTask;
    private int _catalogVersion;
    private readonly Dictionary<string, string> _pinyinTermsCache = new(StringComparer.Ordinal);

    private async Task<bool> EnsureSearchIndexAsync()
    {
        if (_closed) return false;
        if (!_catalogDirty) return true;
        if (_indexBuildTask is not null) return await _indexBuildTask;
        var task = BuildSearchIndexAsync();
        _indexBuildTask = task;
        try { return await task; }
        finally { if (ReferenceEquals(_indexBuildTask, task)) _indexBuildTask = null; }
    }

    private async Task<bool> BuildSearchIndexAsync()
    {
        try
        {
            while (!_closed && _catalogDirty)
            {
                var version = _catalogVersion;
                // 绑定集合只在 UI 线程读快照，去重和匹配词整理交给后台。
                var sources = new List<IndexSource>();
                void Add(string name, string? path, ImageSource? icon, int priority, string? alias = null)
                {
                    var displayName = path is not null && _launcherItems.TryGetValue(path, out var item) ? item.Name : name;
                    sources.Add(new IndexSource(name, path, icon, priority, alias, displayName));
                }
                foreach (var item in _data.PinnedApps) Add(item.Name, item.ExePath, item.Icon, 0);
                var rank = 1;
                foreach (var item in _data.RecentApps.OrderByDescending(app => app.LastUsed))
                    Add(item.Name, item.ExePath, item.Icon, rank++);
                foreach (var item in _data.SearchableApps)
                    Add(item.Name, item.ExePath, item.Icon, 10000, item.UsageTargetPath);
                foreach (var item in _data.QuickLaunchItems) Add(item.Name, item.TargetPath, item.Icon, 10000);

                var prepared = await Task.Run(() =>
                {
                    // 名称改变时才生成新搜索词，逐键搜索直接使用现有索引。
                    using var pinyin = new PinyinSearchTerms(_pinyinTermsCache);
                    var entries = new Dictionary<string, PreparedIndexEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var source in sources)
                    {
                        if (version != Volatile.Read(ref _catalogVersion)) break;
                        if (!PanelDataService.IsApplicationEntry(source.Path)) continue;
                        var terms = string.Join(" ", new[]
                        {
                            source.Name, source.DisplayName, FileName(source.Path), FileName(source.Alias),
                        }.Where(name => !string.IsNullOrWhiteSpace(name))
                            .Distinct(StringComparer.OrdinalIgnoreCase).Select(pinyin.GetTerms));
                        if (entries.TryGetValue(source.Path!, out var existing))
                        {
                            entries[source.Path!] = existing with
                            {
                                Icon = existing.Icon ?? source.Icon,
                                Terms = existing.Terms + " " + terms,
                            };
                        }
                        else entries[source.Path!] = new PreparedIndexEntry(source.Name, source.Path!, source.Icon, source.Priority,
                            terms);
                    }
                    return entries.Values.ToArray();
                });
                if (_closed) return false;
                if (version != _catalogVersion) continue;
                _searchIndex = prepared.Select(entry => new SearchEntry(
                    GetLauncherItem(entry.Name, entry.Path, entry.Icon), entry.Name, entry.Terms, entry.Priority)).ToArray();
                _queryCache.Clear();
                _catalogDirty = false;
            }
            return !_closed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"准备快捷启动索引失败：{ex}");
            if (!_closed && IsVisible && SearchBox.Text.Trim().Length > 0) SearchSummary.Text = "应用索引暂不可用，请重试";
            return false;
        }
    }
}
