using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ListBox = System.Windows.Controls.ListBox;
using MenuItem = System.Windows.Controls.MenuItem;

namespace DesktopOrganizer.Views;

public partial class QuickLauncherWindow : Window
{
    internal event Action? MainPanelRequested;
    private readonly LauncherPresentationResolver _presentation = new();
    private readonly PanelDataService _data;
    private readonly DispatcherTimer _refreshTimer;
    private const int RecentLimit = 16;
    private bool _ready, _refreshing, _pinnedExpanded, _menuOpen, _imeComposing;
    private long _imeGraceUntil;
    private ContextMenu? _openMenu;
    private double _backgroundOpacity = 1.0;
    private int _showVersion;

    public static readonly DependencyProperty TileColumnsProperty = DependencyProperty.Register(
        nameof(TileColumns), typeof(int), typeof(QuickLauncherWindow), new PropertyMetadata(8));
    public int TileColumns
    {
        get => (int)GetValue(TileColumnsProperty);
        private set => SetValue(TileColumnsProperty, value);
    }

    internal QuickLauncherWindow(PanelDataService data)
    {
        _data = data;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(120) };
        _refreshTimer.Tick += (_, _) => RefreshItems();
        InitializeComponent();
        InitializeSearch();
        _ready = true;
        _data.OnRecentAppsLoaded += QueueRefresh;
        _data.OnInstalledAppsLoaded += QueueRefresh;
        _data.PinnedApps.CollectionChanged += OnCollectionChanged;
        _data.QuickLaunchItems.CollectionChanged += OnCollectionChanged;
        Deactivated += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (IsVisible && !IsActive && !_menuOpen) Dismiss();
        }));
        SizeChanged += (_, _) =>
        {
            var columns = Math.Clamp((int)Math.Floor((ActualWidth - 44) / 100), 1, 8);
            if (columns == TileColumns) return;
            TileColumns = columns;
            if (SearchBox.Text.Trim().Length == 0) ShowHomeItems();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(this, (_, _) =>
        {
            _imeComposing = true;
            _launchPendingQuery = null;
            CancelSearch();
        });
        Closed += (_, _) =>
        {
            _closed = true;
            ++_catalogVersion;
            ++_showVersion;
            CancelSearch();
            _iconCancellation.Cancel();
            _iconCancellation.Dispose();
            _presentation.Dispose();
            _refreshTimer.Stop();
            _data.OnRecentAppsLoaded -= QueueRefresh;
            _data.OnInstalledAppsLoaded -= QueueRefresh;
            _data.PinnedApps.CollectionChanged -= OnCollectionChanged;
            _data.QuickLaunchItems.CollectionChanged -= OnCollectionChanged;
        };
    }

    internal void PrepareLauncher()
    {
        if (_closed || IsVisible) return;
        new WindowInteropHelper(this).EnsureHandle();
        ShowHomeItems();
        _ = EnsureSearchIndexAsync();
    }

    internal void ShowLauncher()
    {
        var version = ++_showVersion;
        _pinnedExpanded = _imeComposing = false;
        _ready = false;
        try { SearchBox.Clear(); }
        finally { _ready = true; }
        _launchPendingQuery = null;
        _refreshTimer.Stop();
        ShowHomeItems();
        // 先以透明状态建立 HWND，再按鼠标所在显示器的物理坐标定位。
        Opacity = 0;
        Show();
        PositionOnCurrentMonitor();
        Opacity = 1;
        ContentScroll.ScrollToTop();
        Activate();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        // 只做短距离位移，不淡出整个窗口，保持文字和透明材质亮度稳定。
        Surface.BeginAnimation(OpacityProperty, null);
        Surface.Opacity = 1;
        Surface.RenderTransform.BeginAnimation(TranslateTransform.YProperty, null);
        if (SystemParameters.ClientAreaAnimation)
        {
            Surface.RenderTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(120))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_closed || !IsVisible || version != _showVersion) return;
            _ = EnsureSearchIndexAsync();
            _ = _data.RefreshSystemUsageAsync();
            _ = _data.RefreshApplicationCatalogAsync();
        }));
    }

    public void ApplyPalette(PanelPalette palette, double backgroundOpacity = 1.0)
    {
        _backgroundOpacity = Math.Clamp(backgroundOpacity, 0.3, 1.0);
        ThemeApplier.Apply(this, palette, _backgroundOpacity);
    }

    public void SetBackgroundOpacity(double opacity)
    {
        _backgroundOpacity = Math.Clamp(opacity, 0.3, 1.0);
        ThemeApplier.ApplyBackgroundOpacity(this, _backgroundOpacity);
    }

    internal void Dismiss()
    {
        ++_showVersion;
        _refreshTimer.Stop();
        if (_openMenu is not null) _openMenu.IsOpen = false;
        _refreshTimer.Stop();
        CancelSearch();
        RenewIconRequests();
        _launchPendingQuery = null;
        _imeComposing = false;
        Hide();
    }

    private void PositionOnCurrentMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = NativeMethods.GetCursorPos(out var cursor)
            ? NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return;
        // 跨屏移动后再读一次窗口 DPI，适应不同缩放的显示器。
        for (var pass = 0; pass < 2; pass++)
        {
            var scale = NativeMethods.GetWindowScale(hwnd);
            var work = info.rcWork;
            var width = Math.Max(1, Math.Min((int)Math.Round(900 * scale), work.Right - work.Left));
            var columns = Math.Clamp((int)Math.Floor((width / scale - 44) / 100), 1, 8);
            var recentRows = (int)Math.Ceiling(RecentList.Items.Count / (double)columns);
            var pinnedRows = PinnedSection.Visibility == Visibility.Visible
                ? (int)Math.Ceiling(Math.Min(_data.PinnedApps.Count, columns) / (double)columns) : 0;
            // 根据首页内容决定本次打开的高度；输入搜索时保持高度，避免每个字符引起窗口跳动。
            var contentHeight = 128 + Math.Max(1, recentRows) * 100 + pinnedRows * 100 + (pinnedRows > 0 ? 40 : 0);
            var height = Math.Max(1, Math.Min((int)Math.Round(Math.Clamp(contentHeight, 340, 560) * scale), work.Bottom - work.Top));
            WindowChrome.MoveWindowPixels(this, work.Left + (work.Right - work.Left - width) / 2,
                work.Top + (work.Bottom - work.Top - height) / 2, width, height, topmost: true);
        }
    }

    private void QueueRefresh()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(QueueRefresh));
            return;
        }
        _catalogDirty = true;
        ++_catalogVersion;
        if (!_ready || _closed || _menuOpen) return;
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();
    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        ScheduleSearch();
    }

    private LauncherItem? SelectedItem => SearchBox.Text.Trim().Length > 0
        ? SearchResults.SelectedItem as LauncherItem
        : RecentList.SelectedItem as LauncherItem ?? PinnedList.SelectedItem as LauncherItem;

    private void RefreshItems()
    {
        _refreshTimer.Stop();
        var pendingLaunch = _launchPendingQuery;
        if (_closed) return;
        _ = EnsureSearchIndexAsync();
        if (!IsVisible) return;
        if (SearchBox.Text.Trim().Length == 0) ShowHomeItems();
        else
        {
            ScheduleSearch();
            if (pendingLaunch is not null && pendingLaunch == SearchBox.Text.Trim())
            {
                _launchPendingQuery = pendingLaunch;
                StartSearch();
            }
        }
    }

    private void OnContentMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ContentScroll.ScrollableHeight <= 0 || e.Delta == 0) return;
        // 统一处理内层 ListBox 的滚轮，使鼠标停留在应用上也能滚动整个内容区。
        ContentScroll.ScrollToVerticalOffset(ContentScroll.VerticalOffset - e.Delta * 0.4);
        e.Handled = true;
    }
    private void OnPinnedExpand(object sender, RoutedEventArgs e) { _pinnedExpanded = !_pinnedExpanded; ShowHomeItems(); }
    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();
    private void OnOpenMainPanelClick(object sender, RoutedEventArgs e)
    {
        Dismiss();
        MainPanelRequested?.Invoke();
    }
    private void Launch(LauncherItem item) { Dismiss(); _data.Launch(item.Path, item.OriginalName ?? item.Name); }
    private void OnTileClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox list && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(list, source) is ListBoxItem { DataContext: LauncherItem item })
        {
            e.Handled = true;
            if (ReferenceEquals(list, SearchResults)
                && (!SearchResults.IsEnabled || _catalogDirty || _displayedQuery != SearchBox.Text.Trim())) return;
            Launch(item);
        }
    }
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || e.AddedItems.Count == 0) return;
        if (ReferenceEquals(sender, SearchResults)) return;
        if (ReferenceEquals(sender, RecentList)) PinnedList.SelectedIndex = -1;
        else RecentList.SelectedIndex = -1;
    }
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_imeComposing)
        {
            if (e.Key == Key.Escape)
            {
                _imeComposing = false;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                { if (IsVisible && !_closed) ScheduleSearch(); }));
            }
            return; // 先由输入法完成选词或取消。
        }
        if (e.Key == Key.ImeProcessed || Environment.TickCount64 < _imeGraceUntil || _menuOpen) return;
        if (e.Key == Key.Escape)
        {
            if (SearchBox.Text.Length > 0) { SearchBox.Clear(); SearchBox.Focus(); }
            else Dismiss();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; return; }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.Button) return;
        if (SearchBox.Text.Trim().Length > 0)
        {
            var query = SearchBox.Text.Trim();
            if (e.Key == Key.Enter)
            {
                if (!SearchResults.IsEnabled || _displayedQuery != query || _catalogDirty)
                {
                    _launchPendingQuery = query;
                    StartSearch();
                }
                else if (SearchResults.SelectedItem is LauncherItem result) Launch(result);
                e.Handled = true;
            }
            else if (e.Key is Key.Down or Key.Up)
            {
                if (SearchResults.IsEnabled && _displayedQuery == query && SearchResults.Items.Count > 0)
                {
                    SearchResults.SelectedIndex = Math.Clamp(SearchResults.SelectedIndex + (e.Key == Key.Down ? 1 : -1),
                        0, SearchResults.Items.Count - 1);
                    SearchResults.ScrollIntoView(SearchResults.SelectedItem);
                }
                else StartSearch();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Enter)
        {
            if (_refreshTimer.IsEnabled) RefreshItems();
            if (SelectedItem is { } item) Launch(item);
            e.Handled = true;
            return;
        }
        var step = e.Key switch
        {
            Key.Down => TileColumns, Key.Up => -TileColumns,
            Key.Right when !SearchBox.IsKeyboardFocusWithin => 1,
            Key.Left when !SearchBox.IsKeyboardFocusWithin => -1, _ => 0
        };
        if (step == 0) return;
        if (_refreshTimer.IsEnabled) RefreshItems();
        var total = RecentList.Items.Count + (PinnedSection.IsVisible ? PinnedList.Items.Count : 0);
        if (total == 0) return;
        var index = RecentList.SelectedIndex >= 0 ? RecentList.SelectedIndex : RecentList.Items.Count + PinnedList.SelectedIndex;
        index = SearchBox.IsKeyboardFocusWithin ? 0 : Math.Clamp(index + step, 0, total - 1);
        var list = index < RecentList.Items.Count ? RecentList : PinnedList;
        list.SelectedIndex = ReferenceEquals(list, RecentList) ? index : index - RecentList.Items.Count;
        if (list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex) is ListBoxItem container)
        { container.BringIntoView(); container.Focus(); }
        e.Handled = true;
    }
    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_imeComposing)
        {
            _imeComposing = false;
            _imeGraceUntil = Environment.TickCount64 + 120;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            { if (IsVisible && !_closed) ScheduleSearch(); }));
        }
        if (SearchBox.IsKeyboardFocusWithin || _menuOpen || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text.Length;
        SearchBox.SelectedText = e.Text;
        SearchBox.CaretIndex = SearchBox.Text.Length;
        e.Handled = true;
    }
    private void OnTileContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: LauncherItem item, ContextMenu: { } menu }
            || menu.Items.Count < 2 || menu.Items[0] is not MenuItem launch || menu.Items[1] is not MenuItem pin) return;

        // Setter.Value 内的菜单事件不交给 XAML 生成连接器，避免连接 ID 被用于样式或主面板。
        // 样式菜单会被重复打开，先解绑再绑定，确保每次操作只执行一次。
        menu.Opened -= OnMenuOpened;
        menu.Opened += OnMenuOpened;
        menu.Closed -= OnMenuClosed;
        menu.Closed += OnMenuClosed;
        launch.Click -= OnMenuLaunch;
        launch.Click += OnMenuLaunch;
        pin.Click -= OnMenuPin;
        pin.Click += OnMenuPin;
        pin.Header = _data.IsPinnedPath(item.Path) ? "取消固定" : "固定到「已固定」";
    }
    private void OnMenuOpened(object sender, RoutedEventArgs e)
    {
        _menuOpen = true; _openMenu = sender as ContextMenu; _refreshTimer.Stop();
        CancelSearch();
    }
    private void OnMenuClosed(object sender, RoutedEventArgs e)
    {
        _menuOpen = false; _openMenu = null;
        QueueRefresh();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { if (IsVisible && !IsActive) Dismiss(); }));
    }
    private void OnMenuLaunch(object sender, RoutedEventArgs e)
    { if (sender is MenuItem { DataContext: LauncherItem item }) Launch(item); }
    private void OnMenuPin(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: LauncherItem item }) return;
        if (_data.IsPinnedPath(item.Path)) _data.UnpinPath(item.Path);
        else _data.PinPath(item.OriginalName ?? item.Name, item.Path);
        QueueRefresh();
    }
}
