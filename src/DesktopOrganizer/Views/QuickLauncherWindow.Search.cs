using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public partial class QuickLauncherWindow
{
    private sealed class LauncherItem : INotifyPropertyChanged
    {
        public string Name { get; private set; }
        public string Path { get; }
        public ImageSource? Icon { get; private set; }
        public ImageSource? SourceIcon { get; private set; }
        public string OriginalName { get; private set; }
        public string Detail { get; private set; } = "应用程序";
        public bool IsFallback => Icon is null;
        public string Tooltip => $"{Name}\n{Detail}\n{Path}";
        private long _resolvedAt;
        public bool IconReady => _resolvedAt != 0 && Environment.TickCount64 - _resolvedAt < 120000;
        public int SourceVersion { get; private set; }
        public int PendingVersion { get; set; } = -1;
        public event PropertyChangedEventHandler? PropertyChanged;

        public LauncherItem(string name, string path, ImageSource? icon)
        { Name = OriginalName = name; Path = path; Icon = SourceIcon = icon; }

        public void UpdateSource(string name, ImageSource? icon)
        {
            if (OriginalName == name && (icon is null || ReferenceEquals(SourceIcon, icon))) return;
            Name = OriginalName = name;
            if (icon is not null) Icon = SourceIcon = icon;
            SourceVersion++;
            _resolvedAt = 0;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }

        public void Apply(LauncherPresentationResolver.Presentation value)
        {
            Name = value.Name; Icon = value.Icon; Detail = value.Detail; _resolvedAt = Environment.TickCount64;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    // 搜索线程只读这些字符串；WPF 集合和图标留在 UI/图标线程。
    private sealed record SearchEntry(LauncherItem Item, string Name, string Terms, int Priority);
    private sealed class SearchItemCollection : ObservableCollection<LauncherItem>
    {
        public void ReplaceAll(LauncherItem[] items)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var item in items) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            // WPF 的集合视图支持 Reset，不发送不兼容的多项 Add/Remove 事件。
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
    private readonly Dictionary<string, LauncherItem> _launcherItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LauncherItem[]> _queryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SearchItemCollection _visibleSearchItems = new();
    private SearchEntry[] _searchIndex = Array.Empty<SearchEntry>();
    private DispatcherTimer _searchTimer = null!;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource _iconCancellation = new();
    private int _searchVersion, _iconVersion;
    private bool _catalogDirty = true, _closed, _iconUpdateQueued;
    private string? _displayedQuery, _launchPendingQuery;

    private void InitializeSearch()
    {
        SearchResults.ItemsSource = _visibleSearchItems;
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(65) };
        _searchTimer.Tick += (_, _) => StartSearch();
    }

    private LauncherItem GetLauncherItem(string name, string path, ImageSource? icon)
    {
        if (!_launcherItems.TryGetValue(path, out var item))
            _launcherItems[path] = item = new LauncherItem(name, path, icon);
        else item.UpdateSource(name, icon);
        return item;
    }

    private static string FileName(string? path)
    {
        try { return string.IsNullOrWhiteSpace(path) ? string.Empty : System.IO.Path.GetFileNameWithoutExtension(path); }
        catch (ArgumentException) { return string.Empty; }
    }

    private void ShowHomeItems()
    {
        CancelSearch();
        RenewIconRequests();
        _displayedQuery = null;
        SearchSection.Visibility = Visibility.Collapsed;
        HomeSection.Visibility = Visibility.Visible;
        var selectedPath = SelectedItem?.Path;
        var keepPinnedSelection = PinnedList.IsKeyboardFocusWithin;
        var allRecent = _data.RecentApps.Where(app => !string.IsNullOrWhiteSpace(app.ExePath))
            .OrderByDescending(app => app.LastUsed).ToArray();
        var recent = allRecent.Take(_recentExpanded ? allRecent.Length : RecentLimit)
            .Select(app => GetLauncherItem(app.Name, app.ExePath!, app.Icon)).ToArray();
        RefreshPinnedItems();
        _refreshing = true;
        try
        {
            if (RecentList.ItemsSource is not LauncherItem[] previousRecent || !previousRecent.SequenceEqual(recent))
                RecentList.ItemsSource = recent;
            var previousPinned = keepPinnedSelection ? PinnedList.SelectedItem as LauncherItem
                : PinnedList.Items.Cast<LauncherItem>().FirstOrDefault(item => item.Path == selectedPath);
            RecentList.SelectedItem = keepPinnedSelection && previousPinned is not null ? null
                : recent.FirstOrDefault(item => item.Path == selectedPath)
                    ?? (previousPinned is null ? recent.FirstOrDefault() : null);
            PinnedList.SelectedItem = RecentList.SelectedItem is null ? previousPinned ?? PinnedList.Items.Cast<LauncherItem>().FirstOrDefault() : null;
            SearchResults.SelectedIndex = -1;
        }
        finally { _refreshing = false; }
        RecentHeading.Text = _recentExpanded ? "全部最近" : "最近使用";
        RecentCount.Text = allRecent.Length == 0 ? string.Empty : $"{recent.Length} 个应用";
        RecentMore.Visibility = !_recentExpanded && allRecent.Length > RecentLimit ? Visibility.Visible : Visibility.Collapsed;
        RecentCollapse.Visibility = _recentExpanded ? Visibility.Visible : Visibility.Collapsed;
        EmptyRecent.Visibility = recent.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyRecent.Text = "暂无最近打开的应用";
        QueueLauncherSizeUpdate();
        QueueVisibleIcons();
    }

    private void RefreshPinnedItems()
    {
        var selectedPath = (PinnedList.SelectedItem as LauncherItem)?.Path;
        var selectedIndex = PinnedList.SelectedIndex;
        var keepFocus = PinnedList.IsKeyboardFocusWithin;
        var pinned = _data.PinnedApps.Where(app => !string.IsNullOrWhiteSpace(app.ExePath))
            .Select(app => GetLauncherItem(app.Name, app.ExePath!, app.Icon)).ToArray();
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            if (PinnedList.ItemsSource is not LauncherItem[] previous || !previous.SequenceEqual(pinned))
                PinnedList.ItemsSource = pinned;
            PinnedList.SelectedItem = pinned.FirstOrDefault(item => item.Path == selectedPath)
                ?? (keepFocus && pinned.Length > 0 ? pinned[Math.Clamp(selectedIndex, 0, pinned.Length - 1)] : null);
        }
        finally { _refreshing = wasRefreshing; }
        PinnedCount.Text = pinned.Length == 0 ? string.Empty : pinned.Length.ToString();
        PinnedSection.Height = pinned.Length == 0 ? 46 : 76;
        EmptyPinned.Visibility = pinned.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PinnedScroll.Visibility = pinned.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PinnedNavigation.Visibility = pinned.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdatePinnedNavigation();
        if (keepFocus && !PinnedList.IsKeyboardFocusWithin)
        {
            if (pinned.Length > 0) FocusLauncherItem(PinnedList, PinnedList.SelectedIndex);
            else SearchBox.Focus();
        }
        QueueLauncherSizeUpdate();
        QueueVisibleIcons();
    }

    private void ScheduleSearch()
    {
        if (_launchInProgress) return;
        CancelSearch();
        _launchPendingQuery = null;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0) { ShowHomeItems(); return; }
        RenewIconRequests();
        HomeSection.Visibility = Visibility.Collapsed;
        SearchSection.Visibility = Visibility.Visible;
        QueueLauncherSizeUpdate();
        SearchResults.IsEnabled = false;
        QueueVisibleIcons();
        // 输入期间保留上一帧，避免每个字符都触发亮度、提示和空状态切换。
        if (_displayedQuery is null)
        {
            _visibleSearchItems.Clear();
            SearchSummary.Text = string.Empty;
            EmptySearch.Visibility = Visibility.Collapsed;
        }
        if (_imeComposing) return;
        if (!_catalogDirty && _queryCache.TryGetValue(query, out var cached)) ApplySearchResults(query, cached);
        else _searchTimer.Start();
    }

    private async void StartSearch()
    {
        _searchTimer.Stop();
        if (_closed || !IsVisible || _imeComposing || _menuOpen || _launchInProgress) return;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0) { ShowHomeItems(); return; }
        var requestedVersion = _searchVersion;
        if (!await EnsureSearchIndexAsync()) return;
        if (_closed || !IsVisible || _imeComposing || _menuOpen || _launchInProgress || _catalogDirty || requestedVersion != _searchVersion
            || query != SearchBox.Text.Trim()) return;
        if (_queryCache.TryGetValue(query, out var cached)) { ApplySearchResults(query, cached); return; }
        _searchCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        _searchCancellation = request;
        var version = ++_searchVersion;
        var catalogVersion = _catalogVersion;
        var index = _searchIndex;
        try
        {
            var results = await Task.Run(() => FindMatches(index, query, request.Token));
            if (request.IsCancellationRequested || version != _searchVersion || catalogVersion != _catalogVersion
                || _catalogDirty || !IsVisible || _closed || _imeComposing
                || !query.Equals(SearchBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            if (_queryCache.Count >= 32) _queryCache.Clear();
            _queryCache[query] = results;
            ApplySearchResults(query, results);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"应用搜索失败：{ex}");
            if (version == _searchVersion && IsVisible && !_closed) SearchSummary.Text = "搜索失败，请重新输入";
        }
        finally { if (ReferenceEquals(_searchCancellation, request)) _searchCancellation = null; }
    }

    private static LauncherItem[] FindMatches(SearchEntry[] index, string query, CancellationToken token)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = new List<(SearchEntry Entry, int Score)>();
        foreach (var entry in index)
        {
            if (token.IsCancellationRequested) return Array.Empty<LauncherItem>();
            if (!words.All(word => entry.Terms.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
            var score = entry.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0
                : entry.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1
                : entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
            matches.Add((entry, score));
        }
        return matches.OrderBy(match => match.Score).ThenBy(match => match.Entry.Priority)
            .ThenBy(match => match.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(match => match.Entry.Item).ToArray();
    }

    private void ApplySearchResults(string query, LauncherItem[] results)
    {
        var queryChanged = !string.Equals(_displayedQuery, query, StringComparison.OrdinalIgnoreCase);
        var previousSelection = SearchResults.SelectedItem as LauncherItem;
        var keepSelection = queryChanged ? null : previousSelection?.Path;
        var scroll = SearchResults.Template?.FindName("PART_ScrollViewer", SearchResults) as ScrollViewer;
        var previousOffset = scroll?.VerticalOffset ?? 0;
        var resetRows = false;
        _displayedQuery = query;
        _refreshing = true;
        try
        {
            resetRows = UpdateSearchRows(results);
            // 底部正在使用键盘导航时，异步搜索结果不能抢走其选中状态。
            SearchResults.SelectedItem = PinnedList.IsKeyboardFocusWithin ? null
                : results.FirstOrDefault(item => item.Path == keepSelection) ?? results.FirstOrDefault();
            if (!PinnedList.IsKeyboardFocusWithin) PinnedList.SelectedIndex = -1;
            RecentList.SelectedIndex = -1;
        }
        finally { _refreshing = false; }
        SearchResults.IsEnabled = true;
        SearchSummary.Text = $"{results.Length} 个应用";
        EmptySearch.Visibility = results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (SearchResults.SelectedItem is { } selected
            && (queryChanged || !ReferenceEquals(previousSelection, selected))) SearchResults.ScrollIntoView(selected);
        else if (resetRows && !queryChanged && scroll is not null)
        {
            var version = _searchVersion;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!_closed && IsVisible && version == _searchVersion && _displayedQuery == query)
                    scroll.ScrollToVerticalOffset(previousOffset);
            }));
        }
        QueueVisibleIcons();
        if (_launchPendingQuery == query && !_menuOpen && !_imeComposing)
        {
            _launchPendingQuery = null;
            if (SearchResults.SelectedItem is LauncherItem item) _ = LaunchAsync(item);
        }
    }

    private bool UpdateSearchRows(LauncherItem[] results)
    {
        // 保留相同的头尾行；仅更新变化区间，不重置整张列表及其图标绑定。
        var prefix = 0;
        while (prefix < _visibleSearchItems.Count && prefix < results.Length
            && ReferenceEquals(_visibleSearchItems[prefix], results[prefix])) prefix++;
        var suffix = 0;
        while (suffix < _visibleSearchItems.Count - prefix && suffix < results.Length - prefix
            && ReferenceEquals(_visibleSearchItems[_visibleSearchItems.Count - suffix - 1], results[results.Length - suffix - 1])) suffix++;
        var changedRows = _visibleSearchItems.Count + results.Length - 2 * (prefix + suffix);
        if (changedRows > 32)
        {
            _visibleSearchItems.ReplaceAll(results);
            return true;
        }
        for (var index = _visibleSearchItems.Count - suffix - 1; index >= prefix; index--)
            _visibleSearchItems.RemoveAt(index);
        for (var index = prefix; index < results.Length - suffix; index++)
            _visibleSearchItems.Insert(index, results[index]);
        return false;
    }

    private void CancelSearch()
    {
        _searchTimer.Stop();
        _searchCancellation?.Cancel();
        _searchCancellation = null;
        _searchVersion++;
    }

    private void RenewIconRequests()
    {
        _iconCancellation.Cancel();
        _iconCancellation.Dispose();
        _iconCancellation = new CancellationTokenSource();
        _iconVersion++;
    }

    private void OnLauncherItemLoaded(object sender, RoutedEventArgs e) => LoadPresentation(sender);
    private void OnLauncherItemDataChanged(object sender, DependencyPropertyChangedEventArgs e) => LoadPresentation(sender);
    private void OnLauncherScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(sender, PinnedScroll)) UpdatePinnedNavigation();
        QueueVisibleIcons();
    }

    private void QueueVisibleIcons()
    {
        if (_iconUpdateQueued || _closed) return;
        _iconUpdateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _iconUpdateQueued = false;
            if (_closed || !IsVisible) return;
            void Visit(DependencyObject node)
            {
                if (node is ListBoxItem item) { LoadPresentation(item); return; }
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    Visit(VisualTreeHelper.GetChild(node, i));
            }
            if (SearchSection.IsVisible && SearchResults.IsEnabled) Visit(SearchResults);
            else if (ContentScroll.IsVisible) Visit(RecentList);
            if (PinnedList.IsVisible) Visit(PinnedList);
        }));
    }

    private async void LoadPresentation(object sender)
    {
        if (_closed || !IsVisible || sender is not FrameworkElement { IsVisible: true, DataContext: LauncherItem item } element
            || item.IconReady || item.PendingVersion == _iconVersion) return;
        var pinned = PinnedList.IsAncestorOf(element);
        var searching = !pinned && SearchSection.IsVisible;
        if (searching && (!SearchResults.IsEnabled || _displayedQuery != SearchBox.Text.Trim())) return;
        // 虚拟化预取行和被 ScrollViewer 裁掉的卡片仍可能 IsVisible=true，仅排队实际可见项目。
        FrameworkElement viewport = pinned ? PinnedScroll : searching ? SearchResults : ContentScroll;
        try
        {
            if (!element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize))
                .IntersectsWith(new Rect(viewport.RenderSize))) return;
        }
        catch (InvalidOperationException) { return; } // 行已回收或已切换到另一张列表。
        var version = _iconVersion;
        var sourceVersion = item.SourceVersion;
        var token = _iconCancellation.Token;
        item.PendingVersion = version;
        // 冻结图像可跨线程；非冻结资源交给后台重新获取，避免 Dispatcher 跨线程访问。
        var icon = item.SourceIcon is { IsFrozen: true } frozen ? frozen : null;
        try
        {
            var presentation = await _presentation.ResolveAsync(item.OriginalName, item.Path, icon, token);
            if (!token.IsCancellationRequested && !_closed && version == _iconVersion && sourceVersion == item.SourceVersion)
            {
                var renamed = item.Name != presentation.Name;
                item.Apply(presentation);
                if (renamed) QueueRefresh(); // 把“QQ 辅助程序”等展示名称加入索引。
            }
        }
        catch (OperationCanceledException) { }
        finally { if (item.PendingVersion == version) item.PendingVersion = -1; }
    }
}
