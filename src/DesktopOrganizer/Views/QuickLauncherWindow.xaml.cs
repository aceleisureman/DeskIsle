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
    // 与 XAML 的 92px 卡片和上下各 2px 间距保持一致。
    private const double LauncherWidth = 852;
    private const double LauncherMaxHeight = 634;
    // 外边距与边框 14 + 搜索区 68 + 分隔线 1 + 内容边距 20 + 最近标题 36。
    private const double LauncherHomeChromeHeight = 139;
    // 外边距 12 + 边框 2 + 内容边距 28 + 预留滚动条 8。
    private const double LauncherHorizontalInset = 50;
    private const double LauncherTileMinWidth = 100;
    private const double LauncherTileRowHeight = 96;
    private bool _recentExpanded;
    private int _recentWheelDelta;
    private bool _launcherSizeUpdateQueued, _positioningLauncher;
    private bool _ready, _refreshing, _menuOpen, _imeComposing;
    private int? _imeEnterTimestamp;
    private ContextMenu? _openMenu;
    private double _backgroundOpacity = 1.0;
    private PanelPalette? _palette;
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
        Deactivated += (_, _) => DismissWhenInactive();
        SizeChanged += (_, _) =>
        {
            var columns = GetTileColumns(ActualWidth);
            if (columns == TileColumns) return;
            TileColumns = columns;
            if (SearchBox.Text.Trim().Length == 0) ShowHomeItems();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(this, (_, e) =>
        {
            if (!IsVisible) return;
            // 普通字符由 WPF 在同一个输入事件中自动提交，无需进入选词状态。
            if (e.TextComposition.AutoComplete == TextCompositionAutoComplete.On) return;
            _imeComposing = true;
            _imeEnterTimestamp = null;
            CancelSearch();
        });
        // 有的输入法会处理 KeyUp，只要它经过窗口就应解除这一次选词按键的保护。
        AddHandler(Keyboard.PreviewKeyUpEvent, new System.Windows.Input.KeyEventHandler(OnImeKeyUp), handledEventsToo: true);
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
        _imeComposing = false;
        _imeEnterTimestamp = null;
        _recentExpanded = false;
        _recentWheelDelta = 0;
        _ready = false;
        try { SearchBox.Clear(); }
        finally { _ready = true; }
        _refreshTimer.Stop();
        ShowHomeItems();
        // 先以透明状态建立 HWND，再按鼠标所在显示器的物理坐标定位。
        Opacity = 0;
        Show();
        PositionOnCurrentMonitor();
        Opacity = 1;
        ContentScroll.ScrollToTop();
        PinnedScroll.ScrollToLeftEnd();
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
        _palette = palette;
        _backgroundOpacity = Math.Clamp(backgroundOpacity, 0.3, 1.0);
        ThemeApplier.Apply(this, palette, _backgroundOpacity);
        ApplyReadableSurface();
    }

    public void SetBackgroundOpacity(double opacity)
    {
        _backgroundOpacity = Math.Clamp(opacity, 0.3, 1.0);
        ThemeApplier.ApplyBackgroundOpacity(this, _backgroundOpacity);
        ApplyReadableSurface();
    }

    private void ApplyReadableSurface()
    {
        if (_palette is null) return;
        // 快捷搜索没有背景模糊：增加底色遮罩，减少背后文字干扰。
        // 仍随透明度设置按比例变化，只影响背景画刷，不降低文字和图标的不透明度。
        var surface = new SolidColorBrush(_palette.Surface) { Opacity = 0.85 + 0.15 * _backgroundOpacity };
        surface.Freeze();
        Resources["BrushBg"] = surface;
    }

    internal void Dismiss() => DismissCore(null, null);

    private void LaunchAndDismiss(LauncherItem item) => DismissCore(item.Path, item.OriginalName);

    private void DismissCore(string? launchPath, string? launchName)
    {
        if (_closed || !IsVisible) return;
        ++_showVersion;
        Hide();
        // 窗口已经隐藏；让后台启动和下方的搜索、图标清理并行。
        if (launchPath is not null) _data.Launch(launchPath, launchName);
        if (_openMenu is not null) _openMenu.IsOpen = false;
        _refreshTimer.Stop();
        CancelSearch();
        RenewIconRequests();
        _imeComposing = false;
        _imeEnterTimestamp = null;
    }

    private void DismissWhenInactive()
    {
        if (_closed || !IsVisible || _menuOpen) return;
        var version = _showVersion;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_closed && version == _showVersion && IsVisible && !IsActive && !_menuOpen)
                Dismiss();
        }));
    }

    private double GetLauncherHeight(double width, double availableHeight)
    {
        var maximum = Math.Min(LauncherMaxHeight, availableHeight);
        // 搜索期间保持稳定高度，避免每输入一个字符都改变窗口大小。
        if (SearchBox.Text.Trim().Length > 0) return maximum;
        var chrome = LauncherHomeChromeHeight + PinnedSection.Height;
        var itemRows = Math.Max(1, (int)Math.Ceiling(RecentList.Items.Count / (double)GetTileColumns(width)));
        var availableRows = Math.Max(1, (int)Math.Floor((maximum - chrome) / LauncherTileRowHeight));
        var rows = Math.Min(Math.Min(itemRows, 4), availableRows);
        return Math.Min(maximum, chrome + rows * LauncherTileRowHeight);
    }

    private void QueueLauncherSizeUpdate()
    {
        if (!_ready || _closed || !IsVisible || _positioningLauncher || _launcherSizeUpdateQueued) return;
        _launcherSizeUpdateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _launcherSizeUpdateQueued = false;
            if (_closed || !IsVisible) return;
            PositionOnCurrentMonitor(centerOnCursor: false);
        }));
    }

    private void PositionOnCurrentMonitor(bool centerOnCursor = true)
    {
        if (_positioningLauncher) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = centerOnCursor && NativeMethods.GetCursorPos(out var cursor)
            ? NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return;
        _positioningLauncher = true;
        try
        {
            // 跨屏移动后再读一次窗口 DPI，适应不同缩放的显示器。
            for (var pass = 0; pass < 2; pass++)
            {
                var scale = NativeMethods.GetWindowScale(hwnd);
                var work = info.rcWork;
                var width = Math.Max(1, Math.Min((int)Math.Round(LauncherWidth * scale), work.Right - work.Left));
                var desiredHeight = GetLauncherHeight(width / scale, (work.Bottom - work.Top) / scale);
                var height = Math.Max(1, Math.Min((int)Math.Ceiling(desiredHeight * scale), work.Bottom - work.Top));
                var left = work.Left + (work.Right - work.Left - width) / 2;
                var top = work.Top + (work.Bottom - work.Top - height) / 2;
                if (NativeMethods.GetWindowRect(hwnd, out var current))
                {
                    // 展开、收起及固定项变化时保持搜索栏位置，仅在超出工作区时上移。
                    if (!centerOnCursor)
                    {
                        left = Math.Clamp(current.Left, work.Left, work.Right - width);
                        top = Math.Clamp(current.Top, work.Top, work.Bottom - height);
                    }
                    if (current.Left == left && current.Top == top
                        && current.Right - current.Left == width && current.Bottom - current.Top == height) continue;
                }
                WindowChrome.MoveWindowPixels(this, left, top, width, height, topmost: true);
            }
        }
        finally { _positioningLauncher = false; }
    }

    private static int GetTileColumns(double width)
        => Math.Clamp((int)Math.Floor((width - LauncherHorizontalInset) / LauncherTileMinWidth), 1, 8);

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
        if (_ready) ScheduleSearch();
    }

    private LauncherItem? SelectedItem => PinnedList.IsKeyboardFocusWithin ? PinnedList.SelectedItem as LauncherItem
        : SearchBox.Text.Trim().Length > 0
        ? SearchResults.SelectedItem as LauncherItem
        : RecentList.SelectedItem as LauncherItem ?? PinnedList.SelectedItem as LauncherItem;

    private void RefreshItems()
    {
        _refreshTimer.Stop();
        if (_closed || _menuOpen) return;
        if (!IsVisible || SearchBox.Text.Trim().Length == 0)
        {
            if (IsVisible) ShowHomeItems();
            _ = EnsureSearchIndexAsync();
            return;
        }
        ScheduleSearch(immediate: true);
        if (IsVisible) RefreshPinnedItems();
    }

    private void OnContentMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ReferenceEquals(sender, PinnedScroll))
        {
            if (PinnedScroll.ScrollableWidth > 0 && e.Delta != 0)
                PinnedScroll.ScrollToHorizontalOffset(PinnedScroll.HorizontalOffset - e.Delta * 0.8);
            e.Handled = true;
            return;
        }
        if (sender is not ScrollViewer scroll || scroll.ScrollableHeight <= 0 || e.Delta == 0) return;
        // 累积高精度滚轮的增量，一次移动完整一行，避免停在半行图标上。
        _recentWheelDelta += e.Delta;
        var rows = _recentWheelDelta / Mouse.MouseWheelDeltaForOneLine;
        _recentWheelDelta %= Mouse.MouseWheelDeltaForOneLine;
        if (rows != 0)
            scroll.ScrollToVerticalOffset((Math.Round(scroll.VerticalOffset / LauncherTileRowHeight) - rows) * LauncherTileRowHeight);
        e.Handled = true;
    }
    private void OnRecentViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ContentScroll is null) return;
        var available = Math.Max(0, e.NewSize.Height);
        // DPI 舍入可能令边框占用多出不足 1 DIP，避免因此误少显示整整一行。
        var rows = Math.Floor((available + 1) / LauncherTileRowHeight);
        var height = rows > 0 ? Math.Min(available, rows * LauncherTileRowHeight) : available;
        // 留出的不足一行空间不再露出被切断的图标，低分辨率显示器按实际空间缩小。
        if (double.IsNaN(ContentScroll.Height) || Math.Abs(ContentScroll.Height - height) > 0.5)
            ContentScroll.Height = height;
    }
    private void UpdatePinnedNavigation()
    {
        if (PinnedPrevious is null || PinnedNext is null) return;
        PinnedPrevious.IsEnabled = PinnedScroll.HorizontalOffset > 0.5;
        PinnedNext.IsEnabled = PinnedScroll.HorizontalOffset < PinnedScroll.ScrollableWidth - 0.5;
        PinnedPrevious.Opacity = PinnedPrevious.IsEnabled ? 1 : 0.3;
        PinnedNext.Opacity = PinnedNext.IsEnabled ? 1 : 0.3;
    }
    private void OnPinnedPrevious(object sender, RoutedEventArgs e)
        => PinnedScroll.ScrollToHorizontalOffset(PinnedScroll.HorizontalOffset - Math.Max(132, PinnedScroll.ViewportWidth * 0.8));
    private void OnPinnedNext(object sender, RoutedEventArgs e)
        => PinnedScroll.ScrollToHorizontalOffset(PinnedScroll.HorizontalOffset + Math.Max(132, PinnedScroll.ViewportWidth * 0.8));
    private void AnimateRecentLayout()
    {
        RecentList.RenderTransform.BeginAnimation(TranslateTransform.YProperty, null);
        if (!SystemParameters.ClientAreaAnimation) return;
        RecentList.RenderTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(4, 0, TimeSpan.FromMilliseconds(140))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
    }
    private void OnRecentMore(object sender, RoutedEventArgs e)
    {
        _recentExpanded = true;
        _recentWheelDelta = 0;
        ShowHomeItems();
        ContentScroll.ScrollToTop();
        RecentCollapse.Focus();
        AnimateRecentLayout();
    }
    private void OnRecentCollapse(object sender, RoutedEventArgs e)
    {
        _recentExpanded = false;
        _recentWheelDelta = 0;
        ShowHomeItems();
        ContentScroll.ScrollToTop();
        if (RecentMore.IsVisible) RecentMore.Focus();
        else SearchBox.Focus();
        AnimateRecentLayout();
    }
    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();
    private void OnOpenMainPanelClick(object sender, RoutedEventArgs e)
    {
        Dismiss();
        MainPanelRequested?.Invoke();
    }
    private void OnTileClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox list && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(list, source) is ListBoxItem { DataContext: LauncherItem item })
        {
            e.Handled = true;
            if (ReferenceEquals(list, SearchResults) && !HasCurrentResults(SearchBox.Text.Trim())) return;
            LaunchAndDismiss(item);
        }
    }
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || e.AddedItems.Count == 0) return;
        if (ReferenceEquals(sender, PinnedList)) ClearPendingLaunch();
        if (ReferenceEquals(sender, SearchResults) && HasCurrentResults(SearchBox.Text.Trim()))
            _manualSearchSelection = e.AddedItems[0] as LauncherItem;
        if (!ReferenceEquals(sender, RecentList)) RecentList.SelectedIndex = -1;
        if (!ReferenceEquals(sender, PinnedList)) PinnedList.SelectedIndex = -1;
        if (!ReferenceEquals(sender, SearchResults)) SearchResults.SelectedIndex = -1;
    }
    private void FocusLauncherItem(ListBox list, int index)
    {
        if (list.Items.Count == 0) return;
        list.SelectedIndex = Math.Clamp(index, 0, list.Items.Count - 1);
        list.ScrollIntoView(list.SelectedItem);
        if (list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex) is ListBoxItem container)
        { container.BringIntoView(); container.Focus(); }
        else
        {
            var selected = list.SelectedItem;
            var requestedFocus = Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!_closed && IsVisible && list.IsVisible && ReferenceEquals(list.SelectedItem, selected)
                    && ReferenceEquals(Keyboard.FocusedElement, requestedFocus)
                    && list.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem realized)
                { realized.BringIntoView(); realized.Focus(); }
            }));
        }
    }
    private void OnImeKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.Enter) _imeEnterTimestamp = null;
    }

    private void EndLauncherComposition(int timestamp)
    {
        _imeComposing = false;
        if (Keyboard.IsKeyDown(Key.Enter) && _imeEnterTimestamp is null)
        {
            // TSF 可能先提交通知，再把同一条 WM_KEYDOWN 交给 WPF。
            const int wmKeyDown = 0x0100, wmSysKeyDown = 0x0104, wmImeKeyDown = 0x0290;
            const int vkReturn = 0x0D, vkProcessKey = 0xE5;
            var message = ComponentDispatcher.CurrentKeyboardMessage;
            var confirmingKey = (message.message is wmKeyDown or wmSysKeyDown or wmImeKeyDown)
                && (message.wParam.ToInt64() is vkReturn or vkProcessKey);
            _imeEnterTimestamp = confirmingKey ? message.time : timestamp;
        }

        // TextBox 通常会在随后的 TextChanged 安排搜索；选词结果未改变文字时再补一次。
        var searchVersion = _searchVersion;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (searchVersion == _searchVersion && IsVisible && !_closed && !_imeComposing && !_menuOpen
                && _launchPendingQuery is null)
                ScheduleSearch();
        }));
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsVisible) return;
        var inputKey = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (_imeComposing || e.Key == Key.ImeProcessed)
        {
            if (inputKey == Key.Enter) _imeEnterTimestamp = e.Timestamp;
            if (_imeComposing && inputKey == Key.Escape) EndLauncherComposition(e.Timestamp);
            return; // 先由输入法完成选词或取消。
        }
        if (_menuOpen) return;
        if (e.Key == Key.Enter)
        {
            // 即使输入法截走 KeyUp，下一次带新时间戳的按下也会直接放行。
            var imeConfirmation = _imeEnterTimestamp == e.Timestamp;
            _imeEnterTimestamp = null;
            if (imeConfirmation || e.IsRepeat) { e.Handled = true; return; }
        }
        if (e.Key == Key.Escape)
        {
            if (SearchBox.Text.Length > 0) { SearchBox.Clear(); SearchBox.Focus(); }
            else Dismiss();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        { ClearPendingLaunch(); SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; return; }
        if (e.Key == Key.Tab) ClearPendingLaunch();
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.Button) return;
        if (PinnedList.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Enter)
            {
                if (PinnedList.SelectedItem is LauncherItem pinned) LaunchAndDismiss(pinned);
                e.Handled = true;
                return;
            }
            var pinnedIndex = Math.Max(0, PinnedList.SelectedIndex);
            if (e.Key == Key.Up)
            {
                var mainList = SearchSection.IsVisible ? SearchResults : RecentList;
                if (mainList.IsEnabled && mainList.Items.Count > 0)
                {
                    var lastVisibleRow = Math.Max(0, (int)Math.Ceiling(
                        (ContentScroll.VerticalOffset + ContentScroll.ViewportHeight) / LauncherTileRowHeight) - 1);
                    var targetIndex = ReferenceEquals(mainList, SearchResults) ? mainList.Items.Count - 1
                        : lastVisibleRow * TileColumns + pinnedIndex % TileColumns;
                    FocusLauncherItem(mainList, targetIndex);
                }
                else SearchBox.Focus();
                e.Handled = true;
            }
            else if (e.Key is Key.Left or Key.Right)
            {
                FocusLauncherItem(PinnedList, pinnedIndex + (e.Key == Key.Right ? 1 : -1));
                e.Handled = true;
            }
            else if (e.Key == Key.Down) e.Handled = true;
            return;
        }
        if (SearchBox.Text.Trim().Length > 0)
        {
            var query = SearchBox.Text.Trim();
            if (e.Key == Key.Enter)
            {
                ScheduleSearch(immediate: true, launchWhenReady: true);
                e.Handled = true;
            }
            else if (e.Key is Key.Down or Key.Up)
            {
                ClearPendingLaunch();
                if (!HasCurrentResults(query)) ScheduleSearch(immediate: true);
                var current = HasCurrentResults(query);
                if (current && SearchResults.Items.Count > 0)
                {
                    if (e.Key == Key.Down && SearchResults.SelectedIndex == SearchResults.Items.Count - 1 && PinnedList.Items.Count > 0)
                        FocusLauncherItem(PinnedList, 0);
                    else
                    {
                        SearchResults.SelectedIndex = Math.Clamp(SearchResults.SelectedIndex + (e.Key == Key.Down ? 1 : -1),
                            0, SearchResults.Items.Count - 1);
                        SearchResults.ScrollIntoView(SearchResults.SelectedItem);
                    }
                }
                else if (e.Key == Key.Down && current && PinnedList.Items.Count > 0)
                    FocusLauncherItem(PinnedList, 0);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Enter)
        {
            if (SelectedItem is { } item) LaunchAndDismiss(item);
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
        if (!SearchBox.IsKeyboardFocusWithin && RecentList.SelectedIndex >= 0
            && e.Key == Key.Down && RecentList.SelectedIndex + TileColumns >= RecentList.Items.Count
            && PinnedList.Items.Count > 0)
        {
            FocusLauncherItem(PinnedList, RecentList.SelectedIndex % TileColumns);
            e.Handled = true;
            return;
        }
        var total = RecentList.Items.Count + (PinnedSection.IsVisible ? PinnedList.Items.Count : 0);
        if (total == 0) return;
        var index = RecentList.SelectedIndex >= 0 ? RecentList.SelectedIndex : RecentList.Items.Count + PinnedList.SelectedIndex;
        index = SearchBox.IsKeyboardFocusWithin ? 0 : Math.Clamp(index + step, 0, total - 1);
        var list = index < RecentList.Items.Count ? RecentList : PinnedList;
        FocusLauncherItem(list, ReferenceEquals(list, RecentList) ? index : index - RecentList.Items.Count);
        e.Handled = true;
    }
    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!IsVisible) return;
        if (_imeComposing) EndLauncherComposition(e.Timestamp);
        if (SearchBox.IsKeyboardFocusWithin || _menuOpen || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text.Length;
        SearchBox.SelectedText = e.Text;
        SearchBox.CaretIndex = SearchBox.Text.Length;
        e.Handled = true;
    }
    private void OnTileContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (!IsVisible) { e.Handled = true; return; }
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
        pin.Header = _data.IsPinnedPath(item.Path) ? "从底部取消固定" : "固定到底部快捷启动";
    }
    private void OnMenuOpened(object sender, RoutedEventArgs e)
    {
        _menuOpen = true; _openMenu = sender as ContextMenu; _refreshTimer.Stop();
        CancelSearch();
    }
    private void OnMenuClosed(object sender, RoutedEventArgs e)
    {
        _menuOpen = false; _openMenu = null;
        // 仅关闭菜单没有改变应用目录；恢复被菜单暂停的刷新即可。
        if (!_closed && IsVisible) _refreshTimer.Start();
        DismissWhenInactive();
    }
    private void OnMenuLaunch(object sender, RoutedEventArgs e)
    { if (sender is MenuItem { DataContext: LauncherItem item }) LaunchAndDismiss(item); }
    private void OnMenuPin(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: LauncherItem item }) return;
        if (_data.IsPinnedPath(item.Path)) _data.UnpinPath(item.Path);
        else _data.PinPath(item.OriginalName ?? item.Name, item.Path);
        QueueRefresh();
    }
}
