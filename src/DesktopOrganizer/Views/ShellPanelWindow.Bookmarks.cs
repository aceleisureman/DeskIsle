using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DesktopOrganizer.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace DesktopOrganizer.Views;

public partial class ShellPanelWindow
{
    public static readonly DependencyProperty IsBookmarksPageOpenProperty = DependencyProperty.Register(
        nameof(IsBookmarksPageOpen), typeof(bool), typeof(ShellPanelWindow), new PropertyMetadata(false));
    public bool IsBookmarksPageOpen
    {
        get => (bool)GetValue(IsBookmarksPageOpenProperty);
        private set => SetValue(IsBookmarksPageOpenProperty, value);
    }

    private sealed record BookmarkFolderNavigation(string Title, ChromeBookmarkEntry[] Trail)
    {
        public Thickness Indent => new(Math.Min(Math.Max(0, Trail.Length - 1), 5) * 12, 0, 0, 0);
    }
    private bool _updatingBookmarkFolders;
    private int _bookmarkFilterVersion;
    private int _bookmarkNavigationVersion;
    private bool _bookmarkFilterPending;
    private readonly ChromeBookmarkService _browserBookmarkService;
    private ChromeBookmarkSnapshot? _browserBookmarkSnapshot;
    private ChromeBookmarkProfile? _browserBookmarkProfile;
    private ChromeBookmarkProfile? _bookmarkNavigationProfile;
    private readonly List<ChromeBookmarkEntry> _bookmarkFolderTrail = new();
    private CancellationTokenSource? _bookmarkReadCancellation;
    private bool _updatingBookmarkProfiles;
    private bool _bookmarkOpening;
    private int _bookmarkOpenVersion;

    private async void OnBrowserBookmarksDockClick(object sender, RoutedEventArgs e)
    {
        if (BrowserBookmarksFlyout.Visibility == Visibility.Visible)
        {
            BrowserBookmarksSearch.Focus();
            return;
        }

        CloseSettingsPage();
        CloseWeatherPage();
        IsBookmarksPageOpen = true;
        MainPageContent.Visibility = Visibility.Collapsed;
        BrowserBookmarksFlyout.Visibility = Visibility.Visible;
        ApplyBrowserBookmarksFilter();
        SettingsMotion.Reveal(BrowserBookmarksFlyout, 4);
        BrowserBookmarksSearch.Focus();
        await RefreshBrowserBookmarksAsync(force: false);
    }

    private void CloseBrowserBookmarksFlyout()
    {
        Interlocked.Increment(ref _bookmarkFilterVersion);
        Interlocked.Increment(ref _bookmarkNavigationVersion);
        _bookmarkFilterPending = false;
        _bookmarkReadCancellation?.Cancel();
        _bookmarkReadCancellation = null;
        _bookmarkOpening = false;
        _bookmarkOpenVersion++;
        BrowserBookmarksList.IsEnabled = true;
        BrowserBookmarksRefresh.IsEnabled = true;
        BrowserBookmarksProfiles.IsDropDownOpen = false;
        BrowserBookmarksProfiles.IsEnabled = true;
        BrowserBookmarkFolders.IsEnabled = true;
        SettingsMotion.Stop(BrowserBookmarksFlyout);
        BrowserBookmarksFlyout.Visibility = Visibility.Collapsed;
        if (!IsSettingsPageOpen && !IsWeatherPageOpen) MainPageContent.Visibility = Visibility.Visible;
        IsBookmarksPageOpen = false;
    }

    private void OnCloseBrowserBookmarksClick(object sender, RoutedEventArgs e)
    {
        CloseBrowserBookmarksFlyout();
        BrowserBookmarksDockButton.Focus();
    }

    private async void OnRefreshBrowserBookmarksClick(object sender, RoutedEventArgs e)
        => await RefreshBrowserBookmarksAsync(force: true);

    private async Task RefreshBrowserBookmarksAsync(bool force)
    {
        if (_bookmarkOpening || BrowserBookmarksFlyout.Visibility != Visibility.Visible) return;
        _bookmarkReadCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        _bookmarkReadCancellation = request;
        BrowserBookmarksRefresh.IsEnabled = false;
        BrowserBookmarksStatus.Text = "正在读取 Chrome 书签…";
        if (_browserBookmarkSnapshot is null) BrowserBookmarksEmpty.Text = "正在读取…";
        try
        {
            var snapshot = await _browserBookmarkService.ReadAsync(force, request.Token);
            if (request.IsCancellationRequested || BrowserBookmarksFlyout.Visibility != Visibility.Visible) return;
            if (ReferenceEquals(snapshot, _browserBookmarkSnapshot)
                && BrowserBookmarkFolders.ItemsSource is not null
                && ReferenceEquals(_bookmarkNavigationProfile, _browserBookmarkProfile))
            {
                // 文件未变且导航已完成时，保留选择、滚动位置及现有书签节点。
                UpdateBookmarkStatus();
                return;
            }
            var previousDirectory = _browserBookmarkProfile?.DirectoryName;
            var previousTrail = _bookmarkFolderTrail.Select(folder => folder.Id).ToArray();
            _browserBookmarkSnapshot = snapshot;
            var profile = snapshot.Profiles.FirstOrDefault(item => item.DirectoryName == previousDirectory)
                ?? snapshot.Profiles.FirstOrDefault(item => item.DirectoryName == snapshot.PreferredProfileDirectory)
                ?? snapshot.Profiles.FirstOrDefault();
            _updatingBookmarkProfiles = true;
            try
            {
                BrowserBookmarksProfiles.ItemsSource = snapshot.Profiles;
                BrowserBookmarksProfiles.SelectedItem = profile;
            }
            finally { _updatingBookmarkProfiles = false; }
            SetBookmarkProfile(profile, profile?.DirectoryName == previousDirectory ? previousTrail : null);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested)
            {
                BrowserBookmarksStatus.Text = "读取 Chrome 书签失败，请点击刷新重试";
                if (_browserBookmarkSnapshot is null) BrowserBookmarksEmpty.Text = "暂未读取到 Chrome 书签";
            }
        }
        finally
        {
            if (ReferenceEquals(_bookmarkReadCancellation, request))
            {
                _bookmarkReadCancellation = null;
                BrowserBookmarksRefresh.IsEnabled = !_bookmarkOpening;
            }
        }
    }

    private void OnBookmarkProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingBookmarkProfiles || BrowserBookmarksList is null) return;
        SetBookmarkProfile(BrowserBookmarksProfiles.SelectedItem as ChromeBookmarkProfile, null);
    }

    private void SetBookmarkProfile(ChromeBookmarkProfile? profile, string[]? previousTrail)
    {
        _browserBookmarkProfile = profile;
        _bookmarkFolderTrail.Clear();
        if (profile is not null)
        {
            if (previousTrail is null)
            {
                // 直接进入书签栏，和 Chrome 顶部的书签栏保持相同顺序。
                var first = profile.Roots.FirstOrDefault(root => root.Title.StartsWith("书签栏", StringComparison.Ordinal) && root.Children.Count > 0)
                    ?? profile.Roots.FirstOrDefault(root => root.Children.Count > 0)
                    ?? profile.Roots.FirstOrDefault();
                if (first is not null) _bookmarkFolderTrail.Add(first);
            }
            else
            {
                var children = profile.Roots;
                foreach (var id in previousTrail)
                {
                    var folder = children.FirstOrDefault(item => item.Id == id && item.IsFolder);
                    if (folder is null) break;
                    _bookmarkFolderTrail.Add(folder);
                    children = folder.Children;
                }
            }
        }
        RebuildBookmarkFolders();
        ApplyBrowserBookmarksFilter();
        UpdateBookmarkStatus();
    }

    private async void RebuildBookmarkFolders()
    {
        var version = Interlocked.Increment(ref _bookmarkNavigationVersion);
        var profile = _browserBookmarkProfile;
        try
        {
            var navigation = await Task.Run(() =>
            {
                var result = new List<BookmarkFolderNavigation> { new("全部书签", Array.Empty<ChromeBookmarkEntry>()) };
                void AddFolders(IReadOnlyList<ChromeBookmarkEntry> entries, ChromeBookmarkEntry[] trail)
                {
                    foreach (var entry in entries)
                    {
                        if (version != Volatile.Read(ref _bookmarkNavigationVersion)) return;
                        if (!entry.IsFolder) continue;
                        var next = trail.Append(entry).ToArray();
                        result.Add(new BookmarkFolderNavigation(entry.Title, next));
                        AddFolders(entry.Children, next);
                    }
                }
                if (profile is not null) AddFolders(profile.Roots, Array.Empty<ChromeBookmarkEntry>());
                return result;
            });
            if (version != _bookmarkNavigationVersion || !IsBookmarksPageOpen) return;
            _updatingBookmarkFolders = true;
            try
            {
                BrowserBookmarkFolders.ItemsSource = navigation;
                _bookmarkNavigationProfile = profile;
                var folderId = _bookmarkFolderTrail.LastOrDefault()?.Id;
                BrowserBookmarkFolders.SelectedItem = navigation.FirstOrDefault(item => item.Trail.LastOrDefault()?.Id == folderId);
            }
            finally { _updatingBookmarkFolders = false; }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"整理书签目录失败：{ex}"); }
    }

    private void OnBookmarkFolderSelectionChanged(object sender, SelectionChangedEventArgs e)
        => NavigateSelectedBookmarkFolder();

    private void NavigateSelectedBookmarkFolder()
    {
        if (_updatingBookmarkFolders || _bookmarkOpening
            || BrowserBookmarkFolders.SelectedItem is not BookmarkFolderNavigation folder) return;
        _bookmarkFolderTrail.Clear();
        _bookmarkFolderTrail.AddRange(folder.Trail);
        if (BrowserBookmarksSearch.Text.Length > 0) BrowserBookmarksSearch.Clear();
        else ApplyBrowserBookmarksFilter();
    }

    private void OnBookmarkFolderMouseUp(object sender, MouseButtonEventArgs e)
    {
        // 搜索中再次点击当前目录，也应退出搜索并显示该目录。
        if (_bookmarkOpening || BrowserBookmarksSearch.Text.Length == 0
            || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(BrowserBookmarkFolders, source) is not ListBoxItem) return;
        NavigateSelectedBookmarkFolder();
    }

    private void UpdateBookmarkStatus()
    {
        if (_browserBookmarkSnapshot is not { } snapshot) return;
        var count = _browserBookmarkProfile?.Bookmarks.Count ?? 0;
        BrowserBookmarksStatus.Text = snapshot.Profiles.Count == 0
            ? snapshot.IsPartial ? "部分书签文件读取失败，请稍后刷新重试" : "在 Google Chrome 添加书签后，点击刷新即可读取"
            : $"{count} 个书签 · Google Chrome · {snapshot.Profiles.Count} 个配置"
                + (snapshot.IsPartial ? " · 部分书签文件读取失败，可刷新重试" : "");
    }

    private void OnBrowserBookmarksSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (BrowserBookmarksList is null || BrowserBookmarksEmpty is null) return;
        ExtendSearchInputGracePeriod();
        ApplyBrowserBookmarksFilter();
    }

    private void ApplyBrowserBookmarksFilter()
        => _ = ApplyBrowserBookmarksFilterAsync();

    private async Task ApplyBrowserBookmarksFilterAsync(string? selectId = null)
    {
        var version = Interlocked.Increment(ref _bookmarkFilterVersion);
        if (!IsBookmarksPageOpen) return;
        var query = BrowserBookmarksSearch.Text.Trim();
        var previous = BrowserBookmarksList.SelectedItem as ChromeBookmarkEntry;
        var profile = _browserBookmarkProfile;
        var folder = _bookmarkFolderTrail.LastOrDefault();
        _bookmarkFilterPending = true;
        try
        {
            // 输入防抖在 UI 线程之外等待，旧关键词不再启动扫描。
            if (query.Length > 0) await Task.Delay(100);
            if (version != _bookmarkFilterVersion || !IsBookmarksPageOpen) return;
            var entries = await Task.Run(() =>
            {
                var result = new List<ChromeBookmarkEntry>();
                var source = query.Length == 0 ? folder?.Children ?? profile?.Bookmarks : profile?.Bookmarks;
                foreach (var entry in source ?? Array.Empty<ChromeBookmarkEntry>())
                {
                    if (version != Volatile.Read(ref _bookmarkFilterVersion)) break;
                    if (query.Length == 0 || entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || (entry.Url?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        || entry.FolderPath.Contains(query, StringComparison.OrdinalIgnoreCase)) result.Add(entry);
                }
                return result.ToArray();
            });
            if (version != _bookmarkFilterVersion || !IsBookmarksPageOpen) return;
            BrowserBookmarksList.ItemsSource = entries;
            var selectedId = selectId ?? previous?.Id;
            BrowserBookmarksList.SelectedItem = entries.FirstOrDefault(entry => entry.Id == selectedId);
            if (BrowserBookmarksList.SelectedItem is null && entries.Length > 0) BrowserBookmarksList.SelectedIndex = 0;
            BrowserBookmarksCount.Text = $"{profile?.Bookmarks.Count ?? 0} 个书签";
            BrowserBookmarksResultCount.Text = $"{entries.Length} 项";
            BrowserBookmarksPath.Text = query.Length > 0 ? "全部书签中的搜索结果"
                : _bookmarkFolderTrail.Count == 0 ? "全部书签"
                : string.Join(" / ", _bookmarkFolderTrail.Select(item => item.Title));
            BrowserBookmarksBack.IsEnabled = query.Length == 0 && _bookmarkFolderTrail.Count > 0 && !_bookmarkOpening;
            _updatingBookmarkFolders = true;
            try
            {
                BrowserBookmarkFolders.SelectedItem = BrowserBookmarkFolders.Items.Cast<BookmarkFolderNavigation>()
                    .FirstOrDefault(item => item.Trail.LastOrDefault()?.Id == folder?.Id);
            }
            finally { _updatingBookmarkFolders = false; }
            if (query.Length == 0 && BrowserBookmarkFolders.SelectedItem is { } currentFolder)
                BrowserBookmarkFolders.ScrollIntoView(currentFolder);
            BrowserBookmarksEmpty.Text = query.Length > 0 ? "没有匹配的书签"
                : _browserBookmarkSnapshot is null ? "正在读取 Chrome 书签…"
                : profile is null ? "尚未找到 Chrome 书签" : "此文件夹暂无书签";
            BrowserBookmarksEmptyState.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (BrowserBookmarksList.SelectedItem is { } selected) BrowserBookmarksList.ScrollIntoView(selected);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"整理书签列表失败：{ex}");
            if (version == _bookmarkFilterVersion) BrowserBookmarksStatus.Text = "书签列表整理失败，请刷新重试";
        }
        finally
        {
            if (version == _bookmarkFilterVersion) _bookmarkFilterPending = false;
        }
    }

    private void OnBookmarkBackClick(object sender, RoutedEventArgs e) => NavigateBookmarkBack();

    private void NavigateBookmarkBack()
    {
        if (_bookmarkOpening || _bookmarkFolderTrail.Count == 0) return;
        var previous = _bookmarkFolderTrail[^1];
        _bookmarkFolderTrail.RemoveAt(_bookmarkFolderTrail.Count - 1);
        _ = ApplyBrowserBookmarksFilterAsync(previous.Id);
    }

    private async void OnBrowserBookmarksMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(BrowserBookmarksList, source) is not ListBoxItem
                { DataContext: ChromeBookmarkEntry entry }) return;
        e.Handled = true;
        await OpenChromeBookmarkAsync(entry);
    }

    private async void OnBrowserBookmarksPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 输入法确认候选词时，回车仅交给编辑框。
        if (e.Handled || _isImeComposing || e.Key == Key.ImeProcessed || Environment.TickCount64 < _imeCommandGraceUntil
            || BrowserBookmarksProfiles.IsDropDownOpen) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            BrowserBookmarksSearch.Focus();
            BrowserBookmarksSearch.SelectAll();
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers == ModifierKeys.Alt && (e.Key == Key.System ? e.SystemKey : e.Key) == Key.Left)
            || (e.Key == Key.Back && BrowserBookmarksList.IsKeyboardFocusWithin))
        {
            if (BrowserBookmarksSearch.Text.Length > 0) BrowserBookmarksSearch.Clear();
            else NavigateBookmarkBack();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && BrowserBookmarkFolders.IsKeyboardFocusWithin)
        {
            if (BrowserBookmarksSearch.Text.Length > 0) BrowserBookmarksSearch.Clear();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && BrowserBookmarksSearch.IsKeyboardFocusWithin && BrowserBookmarksList.Items.Count > 0)
        {
            BrowserBookmarksList.Focus();
            if (BrowserBookmarksList.SelectedItem is { } selected) BrowserBookmarksList.ScrollIntoView(selected);
            if (BrowserBookmarksList.ItemContainerGenerator.ContainerFromItem(BrowserBookmarksList.SelectedItem) is ListBoxItem item)
                item.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
            && (BrowserBookmarksSearch.IsKeyboardFocusWithin || BrowserBookmarksList.IsKeyboardFocusWithin)
            && BrowserBookmarksList.SelectedItem is ChromeBookmarkEntry entry)
        {
            e.Handled = true;
            await OpenChromeBookmarkAsync(entry);
        }
    }

    private async Task OpenChromeBookmarkAsync(ChromeBookmarkEntry entry)
    {
        if (_bookmarkOpening || _bookmarkFilterPending || BrowserBookmarksFlyout.Visibility != Visibility.Visible
            || _browserBookmarkProfile is not { } profile) return;
        if (entry.IsFolder)
        {
            _bookmarkFolderTrail.Add(entry);
            ApplyBrowserBookmarksFilter();
            return;
        }
        _bookmarkReadCancellation?.Cancel();
        _bookmarkReadCancellation = null;
        _bookmarkOpening = true;
        var version = ++_bookmarkOpenVersion;
        BrowserBookmarksList.IsEnabled = false;
        BrowserBookmarksRefresh.IsEnabled = false;
        BrowserBookmarksProfiles.IsEnabled = false;
        BrowserBookmarkFolders.IsEnabled = false;
        BrowserBookmarksBack.IsEnabled = false;
        BrowserBookmarksStatus.Text = "正在用 Chrome 打开书签…";
        try
        {
            var opened = await Task.Run(() => _browserBookmarkService.Open(profile, entry));
            if (version != _bookmarkOpenVersion || BrowserBookmarksFlyout.Visibility != Visibility.Visible) return;
            if (opened)
            {
                CloseBrowserBookmarksFlyout();
                EscapePressed?.Invoke();
            }
            else BrowserBookmarksStatus.Text = "打开失败，请确认 Google Chrome 已安装后重试";
        }
        catch (Exception)
        {
            if (version == _bookmarkOpenVersion)
                BrowserBookmarksStatus.Text = "打开书签失败，请稍后重试";
        }
        finally
        {
            if (version == _bookmarkOpenVersion)
            {
                _bookmarkOpening = false;
                BrowserBookmarksList.IsEnabled = true;
                BrowserBookmarksProfiles.IsEnabled = true;
                BrowserBookmarkFolders.IsEnabled = true;
                BrowserBookmarksRefresh.IsEnabled = _bookmarkReadCancellation is null;
                BrowserBookmarksBack.IsEnabled = BrowserBookmarksSearch.Text.Trim().Length == 0 && _bookmarkFolderTrail.Count > 0;
            }
        }
    }
}
