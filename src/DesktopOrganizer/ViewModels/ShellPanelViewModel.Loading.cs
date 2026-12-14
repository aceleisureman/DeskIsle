using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.ViewModels;

internal sealed partial class ShellPanelViewModel
{
    private readonly SemaphoreSlim _pageWorkGate = new(1, 1);
    // 三种应用列表共用名称缓存，只在 _pageWorkGate 保护的后台过滤中访问。
    private readonly Dictionary<string, string> _pinyinTermsCache = new(StringComparer.Ordinal);
    private int _pageWorkVersion;
    private int _publishedRecentColumns;
    private bool _directoryScanPending;
    private int _publishedPageVersion;

    private void InvalidatePendingFilter() => Interlocked.Increment(ref _pageWorkVersion);

    // 每次只处理一个数据快照；队列中已经过期的切换不再执行。
    private async Task<T?> RunPageWorkAsync<T>(int version, Func<T> prepare) where T : class
    {
        await _pageWorkGate.WaitAsync();
        try
        {
            if (version != Volatile.Read(ref _pageWorkVersion)) return null;
            return await Task.Run(() => version == Volatile.Read(ref _pageWorkVersion) ? prepare() : null);
        }
        finally { _pageWorkGate.Release(); }
    }

    private async Task PreparePageAsync()
    {
        var stamp = PanelEventLog.Stamp();
        var version = Interlocked.Increment(ref _pageWorkVersion);
        var view = CurrentView;
        var query = _searchText;
        var isSearching = !string.IsNullOrWhiteSpace(query);
        var reported = false;
        try
        {
            if (view == ActiveViewType.InstalledApps)
            {
                HasPinnedApps = PinnedApps.Count > 0 && !isSearching;
                if (!_appsFilterDirty && _appliedAppsQuery == query)
                {
                    _publishedPageVersion = version;
                    return;
                }
                var source = InstalledApps.ToArray();
                var columns = _appColumns;
                var result = await RunPageWorkAsync(version, () => PrepareApps(source, query, columns));
                if (result is null || version != _pageWorkVersion) return;
                FilteredApps = result.Apps;
                GroupedApps = result.Groups;
                OnPropertyChanged(nameof(GroupedApps));
                AppRows = result.Rows;
                _appliedAppsQuery = query;
                _appsFilterDirty = false;
            }
            else if (view == ActiveViewType.FrequentApps)
            {
                var source = RecentApps.ToArray();
                var columns = RecentAppColumns;
                var limit = isSearching ? int.MaxValue : _recentAppsVisibleLimit;
                var result = await RunPageWorkAsync(version, () =>
                {
                    var matches = FilterAppNames(source, query, app => app.Name);
                    var visible = matches.Take(limit).ToArray();
                    return new RecentPage(visible, matches.Length,
                        visible.Chunk(columns).Select(items => new RecentAppRow(items, columns)).ToArray());
                });
                if (result is null || version != _pageWorkVersion) return;
                _recentAppsMatchCount = result.Total;
                if (!FilteredRecentApps.SequenceEqual(result.Apps) || columns != _publishedRecentColumns)
                {
                    FilteredRecentApps = result.Apps;
                    RecentAppRows = result.Rows;
                    _publishedRecentColumns = columns;
                }
                HasRecentApps = FilteredRecentApps.Count > 0;
                EntriesEmpty = !HasRecentApps;
                foreach (var property in new[] { nameof(HasMoreRecentApps), nameof(CanCollapseRecentApps),
                    nameof(ShowRecentAppsFooter), nameof(RecentAppsCountLabel), nameof(RecentAppsStatus),
                    nameof(ShowMoreRecentAppsLabel), nameof(RecentAppsSourceStatus) }) OnPropertyChanged(property);
                CommandManager.InvalidateRequerySuggested();
            }
            else if (view == ActiveViewType.QuickLaunch)
            {
                var source = QuickLaunchItems.ToArray();
                var result = await RunPageWorkAsync(version, () => new ObservableCollection<ShortcutItem>(
                    FilterAppNames(source, query, item => item.Name)));
                if (result is null || version != _pageWorkVersion) return;
                if (!FilteredQuickLaunchItems.SequenceEqual(result))
                {
                    FilteredQuickLaunchItems = result;
                    OnPropertyChanged(nameof(FilteredQuickLaunchItems));
                }
                EntriesEmpty = result.Count == 0;
            }
            else if (view == ActiveViewType.Directory && !_directoryScanPending)
            {
                var source = CurrentEntries.ToArray();
                var columns = _directoryColumns;
                var result = await RunPageWorkAsync(version, () => PrepareDirectory(source, query, columns));
                if (result is null || version != _pageWorkVersion) return;
                var publishStamp = PanelEventLog.Stamp();
                VisibleEntries = result.Entries;
                GroupedEntries = result.Groups;
                DirectoryLetters = result.Letters;
                OnPropertyChanged(nameof(VisibleEntries));
                OnPropertyChanged(nameof(GroupedEntries));
                OnPropertyChanged(nameof(DirectoryLetters));
                DirectoryRows = result.Rows;
                EntriesEmpty = result.Entries.Count == 0;
                IsLoadingEntries = false;
                PanelEventLog.Event("page.publish", PanelEventLog.Elapsed(publishStamp),
                    $"view=dir rows={result.Rows.Count} entries={result.Entries.Count} total={PanelEventLog.Elapsed(stamp):0.0}ms");
                reported = true;
            }
            else return;
            _publishedPageVersion = version;
            if (!reported)
            {
                PanelEventLog.Event("page.prepare", PanelEventLog.Elapsed(stamp), $"view={view} query='{query}'");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"准备 Dock 页面失败：{ex}");
            if (version != _pageWorkVersion) return;
            IsLoadingEntries = false;
            RequestToast?.Invoke("页面数据整理失败，请刷新重试。");
        }
    }

    private sealed record AppPage(ObservableCollection<InstalledApp> Apps,
        ObservableCollection<AppGroup> Groups, IReadOnlyList<AppGroup> Rows);
    private sealed record RecentPage(RecentApp[] Apps, int Total, RecentAppRow[] Rows);
    private sealed record DirectoryPage(ObservableCollection<DirectoryEntry> Entries,
        ObservableCollection<DirectoryEntryGroup> Groups, ObservableCollection<string> Letters,
        IReadOnlyList<DirectoryEntryGroup> Rows);

    private T[] FilterAppNames<T>(T[] source, string query, Func<T, string> getName)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return source;
        using var pinyin = new PinyinSearchTerms(_pinyinTermsCache);
        return source.Where(item =>
        {
            var terms = pinyin.GetTerms(getName(item));
            return words.All(word => terms.Contains(word, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
    }

    private AppPage PrepareApps(InstalledApp[] source, string query, int columns)
    {
        var apps = new ObservableCollection<InstalledApp>(FilterAppNames(source, query, app => app.Name));
        var groups = new ObservableCollection<AppGroup>();
        var rows = new List<AppGroup>();
        foreach (var grouping in apps.GroupBy(app => PanelDataService.GetGroupKey(app.Name))
                     .OrderBy(group => group.Key == "#" ? 0 : 1).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            var group = new AppGroup { GroupKey = grouping.Key };
            foreach (var app in grouping) group.Apps.Add(app);
            groups.Add(group);
            var first = true;
            foreach (var chunk in group.Apps.Chunk(columns))
            {
                var row = new AppGroup { GroupKey = group.GroupKey, ShowHeader = first };
                foreach (var app in chunk) row.Apps.Add(app);
                rows.Add(row);
                first = false;
            }
        }
        return new AppPage(apps, groups, rows);
    }

    private static DirectoryPage PrepareDirectory(DirectoryEntry[] source, string query, int columns)
    {
        var indexed = source.Where(entry => string.IsNullOrWhiteSpace(query)
                || entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(entry => (Entry: entry, Key: GetDirectoryIndexKey(entry.Name)))
            .OrderBy(item => item.Key == "#" ? 0 : 1).ThenBy(item => item.Key, StringComparer.Ordinal)
            .ThenByDescending(item => item.Entry.IsDirectory).ThenBy(item => item.Entry.Name, NameIndex.NameComparer).ToArray();
        var entries = new ObservableCollection<DirectoryEntry>(indexed.Select(item => item.Entry));
        var groups = new ObservableCollection<DirectoryEntryGroup>();
        var letters = new ObservableCollection<string>();
        var rows = new List<DirectoryEntryGroup>();
        foreach (var grouping in indexed.GroupBy(item => item.Key))
        {
            var group = new DirectoryEntryGroup { GroupKey = grouping.Key };
            foreach (var item in grouping) group.Entries.Add(item.Entry);
            groups.Add(group);
            letters.Add(group.GroupKey);
            var first = true;
            foreach (var chunk in group.Entries.Chunk(columns))
            {
                var row = new DirectoryEntryGroup { GroupKey = group.GroupKey, ShowHeader = first };
                foreach (var entry in chunk) row.Entries.Add(entry);
                rows.Add(row);
                first = false;
            }
        }
        return new DirectoryPage(entries, groups, letters, rows);
    }
}
