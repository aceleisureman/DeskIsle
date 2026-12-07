using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace DesktopOrganizer.Views;

public partial class ShellPanelWindow : Window
{
    public event Action? PointerEnteredPanel;
    public event Action? PointerExitedPanel;
    public event Action? EscapePressed;
    public event Action? SettingsRequested;

    public bool IsChildDialogOpen { get; private set; }
    public bool IsContextMenuOpen =>
        _isContextMenuOpen || BrowserBookmarksProfiles?.IsDropDownOpen == true
        || Environment.TickCount64 < _contextMenuGraceUntil;
    public bool IsSearchInteractionActive =>
        IsSettingsPageOpen || _isImeComposing
        || ((SearchBox.IsKeyboardFocusWithin || BrowserBookmarksSearch.IsKeyboardFocusWithin)
            && Mouse.LeftButton == MouseButtonState.Pressed)
        || Environment.TickCount64 < _searchInputGraceUntil;

    private ShellPanelViewModel? _viewModel;
    private bool _isImeComposing;
    private bool _isContextMenuOpen;
    private long _contextMenuGraceUntil;
    private ContextMenu? _trackedContextMenu;
    private long _searchInputGraceUntil;
    private long _imeCommandGraceUntil;

    private enum FadeState { None, Showing, Hiding }
    private const int ContextMenuGraceMs = 250;
    private const int SearchInputGraceMs = 400;
    private const double FadeOutMs = 180;
    private const double SlideInMs = 200;
    private const double SlideDistance = 24;
    private FadeState _fadeState;
    private double _targetTop = double.NaN;
    private bool _opensDownward;
    private int _animationVersion;
    private double _panelOpacity = 1.0;
    private PanelPalette? _palette;
    private bool _isLight;
    private WpfColor _accent = WpfColor.FromRgb(0x0D, 0x94, 0x88);

    public ShellPanelWindow() : this(new ChromeBookmarkService()) { }

    internal ShellPanelWindow(ChromeBookmarkService bookmarkService)
    {
        _browserBookmarkService = bookmarkService;
        InitializeComponent();
        TextCompositionManager.AddPreviewTextInputStartHandler(BrowserBookmarksSearch, OnSearchCompositionStarted);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(BrowserBookmarksSearch, OnSearchCompositionUpdated);
        BrowserBookmarksSearch.AddHandler(
            TextCompositionManager.PreviewTextInputEvent,
            new TextCompositionEventHandler(OnSearchCompositionCompleted),
            handledEventsToo: true);
        TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, OnSearchCompositionStarted);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(SearchBox, OnSearchCompositionUpdated);
        SearchBox.AddHandler(
            TextCompositionManager.PreviewTextInputEvent,
            new TextCompositionEventHandler(OnSearchCompositionCompleted),
            handledEventsToo: true);
        SearchBox.PreviewKeyDown += OnSearchPreviewKeyDown;
        PreviewKeyDown += OnPanelPreviewKeyDown;
        PreviewTextInput += OnPanelPreviewTextInput;
        Activated += (_, _) => QueueSearchFocus();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { CloseSettingsPage(); CloseBrowserBookmarksFlyout(); }
        };
        Closed += (_, _) => CloseBrowserBookmarksFlyout();
        AddHandler(
            ContextMenuService.ContextMenuOpeningEvent,
            new ContextMenuEventHandler(OnAnyContextMenuOpening),
            handledEventsToo: true);
        ShowInTaskbar = false;
        SourceInitialized += (_, _) =>
        {
            WindowChrome.ApplyToolWindow(this);
            // 白色玻璃使用 WPF 半透明材质，避免 Mica 跟随系统深色覆盖面板。
        };
        ApplyAdaptiveSize();
        PlaceOnPrimaryCenter();
    }

    /// <summary>重新计算尺寸并居中（用于显示前调用）。</summary>
    public void ApplyLayout()
    {
        ApplyAdaptiveSize();
        PlaceOnPrimaryCenter();
    }

    internal void SetViewModel(ShellPanelViewModel vm)
    {
        _viewModel = vm;
        DataContext = vm;

        // 监听 ViewModel 事件
        vm.RequestAddDirectory += OnRequestAddDirectory;
        vm.RequestToast += ShowToast;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellPanelViewModel.ActiveDirectory))
            {
                CloseFoldersFlyout();
                CloseSettingsPage();
                CloseBrowserBookmarksFlyout();
            }
            if (e.PropertyName is nameof(ShellPanelViewModel.CurrentView) or nameof(ShellPanelViewModel.SearchText))
                ScrollRecentAppsToTop();
            if (e.PropertyName is nameof(ShellPanelViewModel.CurrentView)
                or nameof(ShellPanelViewModel.ActiveDirectory)
                or nameof(ShellPanelViewModel.IsSearchVisible)) QueueSearchFocus();
        };

        vm.Initialize();
        vm.SetDirectoryViewportWidth(DirectoryItems.ActualWidth - SystemParameters.VerticalScrollBarWidth);
        vm.SetAppViewportWidth(AppsList.ActualWidth - SystemParameters.VerticalScrollBarWidth);
        vm.SetRecentAppViewportWidth(RecentAppsScroll.ActualWidth - SystemParameters.VerticalScrollBarWidth);
    }

    /// <summary>启动阶段在隐藏状态创建窗口并预先完成一次布局。</summary>
    public void WarmUp()
    {
        if (IsVisible)
        {
            return;
        }

        // Opacity=0 时 WPF 会跳过实际栅格化，导致「第一次真正打开」仍要付
        // 200~300ms 的冷渲染代价。这里把窗口挪到屏幕外、用可见状态渲染一帧，
        // 把渲染管线、字形缓存和合成面预热，再隐藏并复位。
        // 数据加载完成后（OnInstalledAppsLoaded）会再调一次，把新列表一起预热。
        var warmProbe = System.Diagnostics.Stopwatch.StartNew();
        var previousOpacity = Opacity;
        var previousShowActivated = ShowActivated;
        var previousLeft = Left;
        var previousTop = Top;
        try
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowState = WindowState.Normal;
            Opacity = 1.0;
            Left = -20000;
            Top = -20000;
            if (!IsLoaded || !IsVisible)
            {
                Show();
            }

            UpdateLayout();

            // 强制走完一帧渲染（Render 优先级高于后续布局）
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        }
        finally
        {
            Hide();
            Left = previousLeft;
            Top = previousTop;
            Opacity = previousOpacity;
            ShowActivated = previousShowActivated;
            App.LogPerf("warmup", warmProbe.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>
    /// 根据屏幕工作区尺寸自适应设置面板大小。
    /// 宽度 = 工作区宽 × 62%（下限 900，上限 2200）
    /// 高度 = 工作区高 × 70%（下限 600，上限 1400）
    /// </summary>
    private void ApplyAdaptiveSize()
    {
        var work = SystemParameters.WorkArea;

        double targetWidth = work.Width * 0.62;
        double targetHeight = work.Height * 0.70;

        // 约束范围，避免极端屏幕下失控
        Width = Math.Clamp(targetWidth, 900, 2200);
        Height = Math.Clamp(targetHeight, 600, 1400);
    }

    /// <summary>
    /// 水平居中，底部贴任务栏（类似 Win11 开始菜单）。
    /// </summary>
    public void PlaceOnPrimaryCenter()
    {
        var work = SystemParameters.WorkArea;

        // 水平：严格屏幕居中
        var screenWidth = SystemParameters.FullPrimaryScreenWidth;
        Left = (screenWidth - Width) / 2;

        // 垂直：底部贴任务栏（工作区底部），留 8px 间隙
        Top = work.Bottom - Height - 8;

        // 边界保护
        if (Left < 0) Left = 0;
        if (Left + Width > screenWidth) Left = screenWidth - Width;
        if (Top < work.Top) Top = work.Top + 8;
    }

    /// <summary>
    /// 移动面板到指定位置（只更新位置，不覆盖尺寸）。
    /// 尺寸由 ApplyAdaptiveSize() 或外部设置，避免被 TaskbarAnchor 硬编码值覆盖。
    /// </summary>
    public void PrepareTaskbarLayout(ScreenRect workPx, double dpiScale)
    {
        var scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1;
        var workWidth = workPx.Width / scale;
        var workHeight = workPx.Height / scale;
        Width = Math.Min(Math.Clamp(workWidth * 0.62, 900, 2200), Math.Max(1, workWidth - 16));
        Height = Math.Min(Math.Clamp(workHeight * 0.70, 600, 1400), Math.Max(1, workHeight - 16));
    }

    private ScreenRect? _lastPanelPixels;

    public void MoveTo(ScreenRect panelPx, ScreenRect? hotZonePx = null)
    {
        _opensDownward = hotZonePx is { } hotZone && hotZone.CenterY < panelPx.CenterY;
        // 相同的周期定位不打断滑入；实际移动使用物理像素，不再按主屏工作区二次夹紧。
        if (_lastPanelPixels == panelPx) return;
        BeginAnimation(TopProperty, null);
        var handle = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        if (NativeMethods.SetWindowPos(handle, IntPtr.Zero, panelPx.Left, panelPx.Top, panelPx.Width, panelPx.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER))
        {
            _lastPanelPixels = panelPx;
            _targetTop = Top;
            if (_fadeState == FadeState.Showing) _fadeState = FadeState.None;
        }
    }
    public void ApplyTheme(string hex)
    {
        if (!ThemePalette.TryNormalize(hex, out var norm)) return;
        ApplyAccent((WpfColor)WpfColorConverter.ConvertFromString(norm));
    }

    /// <summary>手动指定强调色（设置面板里选色时用）。</summary>
    public void ApplyAccent(WpfColor accent)
    {
        _accent = accent;
        ApplyPalette(PanelPalette.Create(_isLight, accent, _palette?.Appearance));
    }

    /// <summary>
    /// 应用整套主题：明暗来自系统 AppsUseLightTheme，强调色默认取系统强调色。
    /// 所有画刷在 Resources 里就地替换，XAML 侧用 DynamicResource 引用即可热切换。
    /// </summary>
    public void ApplyPalette(PanelPalette palette)
    {
        _palette = palette;
        _isLight = palette.IsLight;
        _accent = palette.Accent;

        ThemeApplier.Apply(this, palette, _panelOpacity);
        _dockSettingsPage?.ApplyPalette(palette, _panelOpacity);
        Resources["BrushBg"] = ThemeApplier.CreatePanelSurface(palette, _panelOpacity);
    }

    private void SetBrush(string key, WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }

    public void SetPanelOpacity(double opacity)
    {
        _panelOpacity = Math.Clamp(opacity, 0.3, 1.0);
        ApplyPanelSurfaceOpacity();
    }

    private void ApplyPanelSurfaceOpacity()
    {
        if (_palette is null)
        {
            return;
        }

        ThemeApplier.ApplyBackgroundOpacity(this, _panelOpacity);
        _dockSettingsPage?.SetBackgroundOpacity(_panelOpacity);
    }

    public void SetPanelVisible(bool visible)
    {
        if (visible) ShowPanel();
        else HidePanel();
    }

    private void ShowPanel()
    {
        // 关闭途中重新悬停：从当前显示状态接续，旧回调不能再次隐藏窗口。
        if (_fadeState == FadeState.Hiding)
        {
            var fromOpacity = Opacity;
            var resumeTop = Top;
            var version = ++_animationVersion;
            BeginAnimation(OpacityProperty, null);
            BeginAnimation(TopProperty, null);
            Top = resumeTop;
            Opacity = 1.0;
            _fadeState = FadeState.Showing;
            if (!IsVisible)
            {
                Show();
            }

            if (SystemParameters.ClientAreaAnimation)
            {
                var restore = FadeAnim(fromOpacity, 1.0, SlideInMs, EasingMode.EaseOut);
                restore.FillBehavior = FillBehavior.Stop;
                BeginAnimation(OpacityProperty, restore);
                BeginSlideIn(resumeTop, version);
            }
            else
            {
                Top = _targetTop;
                _fadeState = FadeState.None;
            }

            if (!IsActive)
            {
                Activate();
            }

            return;
        }

        if (IsVisible) return;

        _viewModel?.RefreshAppUsage();
        var probe = System.Diagnostics.Stopwatch.StartNew();

        WindowState = WindowState.Normal;
        // 常规展开只移动窗口，不对整个大面板叠加透明度动画。
        BeginAnimation(OpacityProperty, null);
        BeginAnimation(TopProperty, null);
        Opacity = 1.0;
        var showVersion = ++_animationVersion;
        if (double.IsNaN(_targetTop)) _targetTop = Top;
        var animate = SystemParameters.ClientAreaAnimation;
        var fromTop = animate ? GetSlideStartTop() : _targetTop;
        _fadeState = animate ? FadeState.Showing : FadeState.None;
        Top = fromTop;
        ShowInTaskbar = false;

        if (!IsLoaded)
            _ = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();

        Show();
        if (animate) BeginSlideIn(fromTop, showVersion);
        App.LogPerf("panel.Show()", probe.Elapsed.TotalMilliseconds);

        if (!IsActive)
        {
            Activate();
        }

        App.LogPerf("panel.show()→activate", probe.Elapsed.TotalMilliseconds);

        // 虚拟化自检：打开 4s 后采样一次「已实例化分组 / 分组总数」
        if (App.PerfLogEnabled)
        {
            var check = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(4),
            };
            check.Tick += (_, _) =>
            {
                check.Stop();
                var vmText = _viewModel is null
                    ? "vm=null"
                    : $"vm grouped={_viewModel.GroupedApps.Count} installed={_viewModel.InstalledApps.Count}";
                App.LogPerf(
                    $"virtualize apps {CountRealized(AppsList)}/{AppsList.Items.Count} groups | dirs {CountRealized(DirectoryItems)}/{DirectoryItems.Items.Count} | {vmText}",
                    0);
            };
            check.Start();
        }
    }

    private double GetSlideStartTop()
    {
        // 使用所在屏幕的边界，避免工作区仅有 8px 留白导致滑动几乎不可见。
        // 短距离靠近任务栏，配合收起时淡出；静止位置仍由工作区约束。
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
        var screenTop = bounds.Top / scaleY;
        var screenBottom = bounds.Bottom / scaleY;
        var available = _opensDownward
            ? _targetTop - screenTop
            : screenBottom - (_targetTop + Height);
        var distance = Math.Min(SlideDistance, Math.Max(0, available));
        return _targetTop + (_opensDownward ? -distance : distance);
    }

    private void BeginSlideIn(double fromTop, int version)
    {
        Top = _targetTop;
        var slide = new DoubleAnimation(fromTop, _targetTop, TimeSpan.FromMilliseconds(SlideInMs))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        slide.Completed += (_, _) =>
        {
            if (_animationVersion != version || _fadeState != FadeState.Showing) return;
            BeginAnimation(TopProperty, null);
            Top = _targetTop;
            _fadeState = FadeState.None;
        };
        BeginAnimation(TopProperty, slide, HandoffBehavior.SnapshotAndReplace);
    }

    private static int CountRealized(System.Windows.Controls.ListBox list)
    {
        var count = 0;
        for (var i = 0; i < list.Items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not null)
            {
                count++;
            }
        }

        return count;
    }

    private void HidePanel()
    {
        if (!IsVisible || _fadeState == FadeState.Hiding) return;
        CloseFoldersFlyout();
        CloseBrowserBookmarksFlyout();
        CloseSettingsPage();

        var from = Opacity;
        var currentTop = Top;
        var version = ++_animationVersion;
        if (double.IsNaN(_targetTop)) _targetTop = currentTop;
        BeginAnimation(TopProperty, null);
        Top = currentTop;
        BeginAnimation(OpacityProperty, null);
        _fadeState = FadeState.Hiding;

        if (!SystemParameters.ClientAreaAnimation)
        {
            CompleteHide(version);
            return;
        }

        var fadeOut = FadeAnim(from, 0.0, FadeOutMs, EasingMode.EaseIn);
        var slideOut = new DoubleAnimation(currentTop, GetSlideStartTop(),
            TimeSpan.FromMilliseconds(FadeOutMs))
        {
            FillBehavior = FillBehavior.HoldEnd,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fadeOut.Completed += (_, _) =>
        {
            CompleteHide(version);
        };
        BeginAnimation(TopProperty, slideOut, HandoffBehavior.SnapshotAndReplace);
        BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    private void CompleteHide(int version)
    {
        if (_animationVersion != version || _fadeState != FadeState.Hiding) return;
        Hide();
        BeginAnimation(OpacityProperty, null);
        BeginAnimation(TopProperty, null);
        Top = _targetTop;
        Opacity = 1.0;
        _fadeState = FadeState.None;
        _isImeComposing = false;
        _searchInputGraceUntil = 0;
        _imeCommandGraceUntil = 0;
    }

    private static DoubleAnimation FadeAnim(double from, double to, double ms, EasingMode mode)
    {
        return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            FillBehavior = FillBehavior.HoldEnd,
            EasingFunction = new QuadraticEase { EasingMode = mode },
        };
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (_fadeState == FadeState.Hiding && !double.IsNaN(_targetTop))
        {
            // 滑出的窗口可能扫过原本在外部的鼠标，不把这种情况当作主动移回。
            var pointer = Mouse.GetPosition(this);
            var stationaryY = pointer.Y + Top - _targetTop;
            if (stationaryY < 0 || stationaryY >= ActualHeight) return;
        }
        PointerEnteredPanel?.Invoke();
        // 提前建立 TextBox 的输入法上下文，不等首个中文按键到达才转移焦点。
        if (!CanFocusSearch(requireActive: false)) return;
        if (!IsActive) Activate();
        FocusSearch();
    }
    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        // 即使有弹窗也更新鼠标位置；是否允许隐藏由控制器的保护条件决定。
        PointerExitedPanel?.Invoke();
    }

    private void OnAnyContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        ContextMenu? menu = null;
        while (source is not null)
        {
            if (source is FrameworkElement element && element.ContextMenu is not null)
            {
                menu = element.ContextMenu;
                break;
            }

            source = source is Visual || source is System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        if (menu is null)
        {
            return;
        }

        if (!ReferenceEquals(_trackedContextMenu, menu))
        {
            if (_trackedContextMenu is not null)
            {
                _trackedContextMenu.Closed -= OnTrackedContextMenuClosed;
            }

            _trackedContextMenu = menu;
            _trackedContextMenu.Closed += OnTrackedContextMenuClosed;
        }

        _isContextMenuOpen = true;
        _contextMenuGraceUntil = 0;
    }

    private void OnTrackedContextMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            menu.Closed -= OnTrackedContextMenuClosed;
        }

        _trackedContextMenu = null;
        _isContextMenuOpen = false;
        _contextMenuGraceUntil = Environment.TickCount64 + ContextMenuGraceMs;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || IsChildDialogOpen || IsContextMenuOpen)
        {
            return;
        }

        if (_isImeComposing)
        {
            ExtendSearchInputGracePeriod();
            return;
        }

        if (Environment.TickCount64 < _imeCommandGraceUntil)
        {
            e.Handled = true;
            return;
        }

        if (IsSettingsPageOpen)
        {
            CloseSettingsPage();
            SettingsDockButton.Focus();
            e.Handled = true;
            return;
        }

        if (BrowserBookmarksFlyout.Visibility == Visibility.Visible)
        {
            if (BrowserBookmarksSearch.Text.Length > 0) BrowserBookmarksSearch.Clear();
            else
            {
                CloseBrowserBookmarksFlyout();
                BrowserBookmarksDockButton.Focus();
            }
            e.Handled = true;
            return;
        }

        if (FoldersFlyout.Visibility == Visibility.Visible)
        {
            CloseFoldersFlyout();
            FoldersDockButton.Focus();
            e.Handled = true;
            return;
        }

        if (SearchBox.IsVisible && SearchBox.Text.Length > 0)
        {
            ClearSearch();
            e.Handled = true;
            return;
        }
        EscapePressed?.Invoke();
        e.Handled = true;
    }

    private bool CanFocusSearch(bool requireActive = true)
        => IsVisible && IsEnabled && IsMouseOver && (!requireActive || IsActive)
           && _fadeState != FadeState.Hiding && !IsChildDialogOpen && !IsContextMenuOpen
           && FoldersFlyout.Visibility != Visibility.Visible
           && BrowserBookmarksFlyout.Visibility != Visibility.Visible
           && !IsSettingsPageOpen
           && SearchBox.IsVisible && SearchBox.IsEnabled && !_isImeComposing
           && Mouse.LeftButton != MouseButtonState.Pressed
           && Mouse.RightButton != MouseButtonState.Pressed
           && (Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase editor
               || ReferenceEquals(editor, SearchBox))
           && Keyboard.FocusedElement is not PasswordBox;

    private void QueueSearchFocus()
        => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() => FocusSearch()));

    private bool FocusSearch(bool selectAll = false)
    {
        if (!CanFocusSearch()) return false;
        if (!SearchBox.IsKeyboardFocusWithin)
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }
        if (selectAll) SearchBox.SelectAll();
        return SearchBox.IsKeyboardFocusWithin;
    }

    private void OnPanelPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsBookmarksPageOpen && Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F
            && !_isImeComposing && !IsContextMenuOpen)
        {
            BrowserBookmarksSearch.Focus();
            BrowserBookmarksSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (!CanFocusSearch()) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            e.Handled = FocusSearch(selectAll: true);
            return;
        }
        if (SearchBox.IsKeyboardFocusWithin) return;
        // 保留 Tab、方向键、回车、功能键和系统快捷键；只把文字输入交给搜索。
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var isTextKey = key is >= Key.A and <= Key.Z
            or >= Key.D0 and <= Key.D9 or >= Key.NumPad0 and <= Key.NumPad9
            or >= Key.Multiply and <= Key.Divide
            or >= Key.Oem1 and <= Key.OemBackslash
            or Key.Space or Key.Back or Key.ImeProcessed;
        if (!isTextKey || !FocusSearch()) return;
        ExtendSearchInputGracePeriod();
        if (key == Key.Back)
        {
            System.Windows.Documents.EditingCommands.Backspace.Execute(null, SearchBox);
            e.Handled = true;
        }
        else if (key == Key.Space)
        {
            InsertSearchText(" ");
            e.Handled = true;
        }
        // 普通字符和输入法由 WPF 按当前键盘布局处理，不把 Key 枚举转换成字符。
    }

    private void OnPanelPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if ((e.OriginalSource is DependencyObject source
                && (ReferenceEquals(source, SearchBox) || SearchBox.IsAncestorOf(source)))
            || !CanFocusSearch()
            || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;
        if (!FocusSearch()) return;
        InsertSearchText(e.Text);
        e.Handled = true;
    }

    private void InsertSearchText(string text)
    {
        var insertionStart = SearchBox.SelectionStart;
        SearchBox.SelectedText = text;
        SearchBox.CaretIndex = insertionStart + text.Length;
        SearchBox.SelectionLength = 0;
        ExtendSearchInputGracePeriod();
    }

    private void ClearSearch()
    {
        SearchBox.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, string.Empty);
        SearchBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        FocusSearch();
        ExtendSearchInputGracePeriod();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e) => ClearSearch();

    private void OnSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ExtendSearchInputGracePeriod();
        if (e.Key == Key.Enter && !_isImeComposing && Keyboard.Modifiers == ModifierKeys.None
            && Environment.TickCount64 >= _imeCommandGraceUntil
            && !IsChildDialogOpen && !IsContextMenuOpen)
        {
            _viewModel?.LaunchFirstSearchResult();
            e.Handled = true;
        }
    }

    private void OnSearchCompositionStarted(object sender, TextCompositionEventArgs e)
    {
        _isImeComposing = true;
        ExtendSearchInputGracePeriod();
    }

    private void OnSearchCompositionUpdated(object sender, TextCompositionEventArgs e)
    {
        _isImeComposing = true;
        ExtendSearchInputGracePeriod();
    }

    private void OnSearchCompositionCompleted(object sender, TextCompositionEventArgs e)
    {
        if (_isImeComposing) _imeCommandGraceUntil = Environment.TickCount64 + 100;
        _isImeComposing = false;
        ExtendSearchInputGracePeriod();
    }

    private void ExtendSearchInputGracePeriod()
        => _searchInputGraceUntil = Environment.TickCount64 + SearchInputGraceMs;

    // ═══ 目录条目（左键打开，右键定位） ═══
    private void OnEntryClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is DirectoryEntry entry)
            _viewModel?.LaunchEntry(entry);
    }

    private void OnEntryRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is DirectoryEntry entry)
        {
            _viewModel?.RevealEntry(entry);
            e.Handled = true;
        }
    }

    private void OnEntryMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 2)
        {
            return;
        }

        if (sender is FrameworkElement { Tag: DirectoryEntry entry })
        {
            _viewModel?.LaunchEntry(entry);
            e.Handled = true;
        }
    }

    private void OnEntryContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DirectoryEntry entry, ContextMenu: { } menu })
        {
            return;
        }

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is string target)
            {
                item.IsEnabled = target switch
                {
                    "file" => !entry.IsDirectory,
                    "directory" => entry.IsDirectory,
                    _ => true,
                };
            }
        }
    }

    private void OnOpenEntryFileClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DirectoryEntry { IsDirectory: false } entry)
            _viewModel?.LaunchEntry(entry);
    }

    private void OnOpenEntryDirectoryClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DirectoryEntry { IsDirectory: true } entry)
            _viewModel?.LaunchEntry(entry);
    }

    private void OnOpenEntryLocationClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DirectoryEntry entry)
            _viewModel?.OpenEntryLocation(entry);
    }

    private void OnRevealEntryClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DirectoryEntry entry)
            _viewModel?.RevealEntry(entry);
    }

    private void OnCopyEntryPathClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DirectoryEntry entry) return;
        try
        {
            WpfClipboard.SetText(entry.FullPath);
        }
        catch
        {
            // Clipboard may be temporarily owned by another process.
        }
    }

    private void OnDirectoryListSizeChanged(object sender, SizeChangedEventArgs e)
        => _viewModel?.SetDirectoryViewportWidth(e.NewSize.Width - SystemParameters.VerticalScrollBarWidth);

    private void OnAppListSizeChanged(object sender, SizeChangedEventArgs e)
        => _viewModel?.SetAppViewportWidth(e.NewSize.Width - SystemParameters.VerticalScrollBarWidth);

    private void OnCollapseRecentAppsClick(object sender, RoutedEventArgs e)
        => ScrollRecentAppsToTop();

    private void ScrollRecentAppsToTop()
    {
        if (RecentAppsScroll.Items.Count > 0) RecentAppsScroll.ScrollIntoView(RecentAppsScroll.Items[0]);
    }

    private void LoadVisibleDirectoryRowIcons(object sender)
    {
        if (sender is FrameworkElement { IsLoaded: true, IsVisible: true, DataContext: DirectoryEntryGroup row } element)
            _viewModel?.LoadDirectoryRowIcons(row, () => element.IsLoaded && element.IsVisible
                && ReferenceEquals(element.DataContext, row));
    }

    private void OnDirectoryRowLoaded(object sender, RoutedEventArgs e) => LoadVisibleDirectoryRowIcons(sender);

    private void OnDirectoryRowChanged(object sender, DependencyPropertyChangedEventArgs e) => LoadVisibleDirectoryRowIcons(sender);

    private void OnDirectoryRowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) LoadVisibleDirectoryRowIcons(sender);
    }

    private void OnRecentRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecentAppRow row }) _viewModel?.LoadRecentRowIcons(row);
    }

    private void OnRecentRowChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement { IsLoaded: true } && e.NewValue is RecentAppRow row)
            _viewModel?.LoadRecentRowIcons(row);
    }

    private void OnRecentAppsViewportSizeChanged(object sender, SizeChangedEventArgs e)
        => _viewModel?.SetRecentAppViewportWidth(e.NewSize.Width - SystemParameters.VerticalScrollBarWidth);

    private void OnDirectoryLetterClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || sender is not FrameworkElement { Tag: string letter }) return;

        var target = _viewModel.DirectoryRows.FirstOrDefault(row => row.GroupKey == letter);
        if (target == null) return;

        // 虚拟化列表里未实现的分组没有容器，必须用 ScrollIntoView 让它先实现
        DirectoryItems.ScrollIntoView(target);
        DirectoryItems.UpdateLayout();
        if (DirectoryItems.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement container)
        {
            container.BringIntoView();
        }
    }

    // ═══ 应用程序点击 ═══
    private void OnAppClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is InstalledApp app)
            _viewModel?.LaunchApp(app);
    }

    // ═══ 固定应用点击 ═══
    private void OnPinnedAppClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is PinnedApp app)
        {
            // PinnedApp 没有 Launch 方法，直接启动
            if (!string.IsNullOrWhiteSpace(app.ExePath))
            {
                _viewModel?.LaunchApp(new InstalledApp { Name = app.Name, ExePath = app.ExePath });
            }
        }
    }

    // ═══ 最近使用点击 ═══
    private void OnRecentAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is RecentApp app)
        {
            if (!string.IsNullOrWhiteSpace(app.ExePath))
            {
                _viewModel?.LaunchApp(new InstalledApp { Name = app.Name, ExePath = app.ExePath });
            }
        }
    }

    // ═══ 显示全部应用 ═══
    private void OnShowAllAppsClick(object sender, RoutedEventArgs e)
    {
        // 滚动到"全部"区域
        // 由于布局是 StackPanel，这里直接滚动到底部
        // 实际实现可以滚动到指定位置
    }

    // ═══ 快捷启动点击 ═══
    private void OnQuickLaunchClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is ShortcutItem item)
            _viewModel?.LaunchQuickItem(item);
    }

    // ═══ 右键菜单 ═══

    /// <summary>打开前按当前固定状态切换菜单标题（固定 / 取消固定）。</summary>
    private void OnItemMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.ContextMenu is null)
        {
            return;
        }

        var toggle = fe.ContextMenu.Items
            .OfType<MenuItem>()
            .FirstOrDefault(m => m.Tag as string is "pin" or "unpin" or "pinToggle");

        if (toggle is null || fe.DataContext is not InstalledApp app)
        {
            return;
        }

        var pinned = _viewModel?.IsPinnedPath(app.ExePath) == true;
        toggle.Header = pinned ? "从「已固定」移除" : "固定到「已固定」";
        toggle.Tag = pinned ? "unpin" : "pin";
    }

    /// <summary>磁贴/列表项右键动作（按 Tag 分发，DataContext 决定对象类型）。</summary>
    private void OnItemMenuAction(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string action)
        {
            return;
        }

        switch (item.DataContext)
        {
            case InstalledApp app:
                HandleAppAction(action, app.Name, app.ExePath);
                break;
            case PinnedApp pinned:
                HandleAppAction(action, pinned.Name, pinned.ExePath);
                break;
            case RecentApp recent:
                HandleRecentAction(action, recent);
                break;
            case ShortcutItem quick:
                HandleQuickAction(action, quick);
                break;
        }
    }

    private void HandleAppAction(string action, string name, string? path)
    {
        switch (action)
        {
            case "open":
                _viewModel?.LaunchPath(name, path);
                break;
            case "admin":
                _viewModel?.RunAsAdmin(path);
                break;
            case "reveal":
                _viewModel?.RevealPath(path);
                break;
            case "copyPath":
                CopyToClipboard(path);
                break;
            case "pin":
                _viewModel?.PinPath(name, path);
                break;
            case "unpin":
                _viewModel?.UnpinPath(path);
                break;
            case "quick":
                _viewModel?.AddPathToQuickLaunch(path ?? string.Empty);
                break;
        }
    }

    private void HandleRecentAction(string action, RecentApp recent)
    {
        switch (action)
        {
            case "open":
                _viewModel?.LaunchPath(recent.Name, recent.ExePath);
                break;
            case "reveal":
                _viewModel?.RevealPath(recent.ExePath);
                break;
            case "copyPath":
                CopyToClipboard(recent.ExePath);
                break;
            case "pin":
                _viewModel?.PinPath(recent.Name, recent.ExePath);
                break;
            case "removeRecent":
                _viewModel?.RemoveRecentApp(recent);
                break;
        }
    }

    private void HandleQuickAction(string action, ShortcutItem quick)
    {
        switch (action)
        {
            case "open":
                _viewModel?.LaunchPath(quick.Name, quick.TargetPath);
                break;
            case "reveal":
                _viewModel?.RevealPath(quick.TargetPath);
                break;
            case "copyPath":
                CopyToClipboard(quick.TargetPath);
                break;
            case "removeQuick":
                _viewModel?.RemoveQuickItem(quick);
                break;
        }
    }

    /// <summary>空白区右键：刷新 / 切换视图 / 设置。</summary>
    private void OnPanelMenuAction(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string action)
        {
            return;
        }

        switch (action)
        {
            case "refresh":
                _viewModel?.RefreshCurrentView();
                break;
            case "viewApps":
                _viewModel?.SwitchView(ActiveViewType.InstalledApps);
                break;
            case "viewFrequent":
                _viewModel?.SwitchView(ActiveViewType.FrequentApps);
                break;
            case "viewDir":
                _viewModel?.SwitchView(ActiveViewType.Directory);
                break;
            case "viewQuick":
                _viewModel?.SwitchView(ActiveViewType.QuickLaunch);
                break;
            case "settings":
                SettingsRequested?.Invoke();
                break;
        }
    }

    /// <summary>测试钩子：打开第一个已实现磁贴的右键菜单（DSH_SELFTEST_MENU=1）。</summary>
    internal bool OpenFirstTileMenuForTest()
    {
        AppsList.UpdateLayout();
        for (var i = 0; i < AppsList.Items.Count; i++)
        {
            if (AppsList.ItemContainerGenerator.ContainerFromIndex(i) is not DependencyObject container)
            {
                continue;
            }

            var tile = FindDescendantWithMenu(container);
            if (tile?.ContextMenu is not { } menu)
            {
                continue;
            }

            menu.PlacementTarget = tile;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
            return true;
        }

        return false;
    }

    private static FrameworkElement? FindDescendantWithMenu(DependencyObject root)
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement { ContextMenu: not null } fe)
            {
                return fe;
            }

            if (FindDescendantWithMenu(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void CopyToClipboard(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            WpfClipboard.SetText(text);
        }
        catch
        {
            // 剪贴板可能被其他进程占用
        }
    }

    // ═══ 拖放支持 ═══
    private void OnDropZoneDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(WpfDataFormats.FileDrop))
        {
            e.Effects = WpfDragDropEffects.Link;
            if (sender is Border border)
                border.BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#A78BFA"));
        }
        else
        {
            e.Effects = WpfDragDropEffects.None;
        }
    }

    private void OnDropZoneDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is Border border)
            border.BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#24FFFFFF"));
    }

    private void OnDropZoneDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is Border border)
            border.BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#24FFFFFF"));

        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop)) return;
        if (e.Data.GetData(WpfDataFormats.FileDrop) is not string[] files) return;

        foreach (var file in files)
        {
            var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".exe" or ".lnk")
                _viewModel?.AddPathToQuickLaunch(file);
        }
    }

    private void OnDropZoneClick(object sender, MouseButtonEventArgs e)
    {
        // 点击虚线区域，打开文件选择器
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择程序添加到快捷启动",
            Filter = "可执行文件|*.exe;*.lnk|所有文件|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            foreach (var file in dlg.FileNames)
                _viewModel?.AddPathToQuickLaunch(file);
        }
    }

    // ═══ 底部 Dock · 工作目录浮层 ═══
    private void OnFoldersDockClick(object sender, RoutedEventArgs e)
    {
        CloseSettingsPage();
        CloseBrowserBookmarksFlyout();
        if (FoldersFlyout.Visibility == Visibility.Visible)
        {
            CloseFoldersFlyout();
            QueueSearchFocus();
            return;
        }

        FoldersFlyout.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
        {
            FoldersFlyout.BeginAnimation(OpacityProperty,
                FadeAnim(0, 1, 160, EasingMode.EaseOut));
            FoldersFlyout.RenderTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
        }
        FoldersFlyout.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void CloseFoldersFlyout()
    {
        FoldersFlyout.Visibility = Visibility.Collapsed;
        FoldersFlyout.BeginAnimation(OpacityProperty, null);
        FoldersFlyout.RenderTransform.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void OnPanelPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (FoldersFlyout.Visibility == Visibility.Visible
            && !FoldersFlyout.IsMouseOver && !FoldersDockButton.IsMouseOver)
            CloseFoldersFlyout();
    }

    private void OnBuiltinDockClick(object sender, RoutedEventArgs e)
    {
        CloseSettingsPage();
        CloseBrowserBookmarksFlyout();
        QueueSearchFocus();
    }

    private void OnFlyoutDirectoryClick(object sender, RoutedEventArgs e)
    {
        CloseFoldersFlyout();
        QueueSearchFocus();
    }

    private void OnOpenCustomDirectoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: UserDirectory dir })
            _viewModel?.OpenDirectory(dir);
    }

    private void OnRemoveCustomDirectoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: UserDirectory dir } && !dir.IsBuiltin)
            _viewModel?.RemoveDirectoryCommand.Execute(dir);
    }

    // ═══ 添加目录 ═══
    private void OnAddDirClick(object sender, RoutedEventArgs e)
        => OnRequestAddDirectory();

    private void OnCopyCustomDirectoryPathClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UserDirectory dir }) return;
        try
        {
            WpfClipboard.SetText(dir.Path);
        }
        catch
        {
            // Clipboard may be temporarily owned by another process.
        }
    }

    private void OnRequestAddDirectory()
    {
        CloseSettingsPage();
        CloseFoldersFlyout();
        CloseBrowserBookmarksFlyout();
        var dialog = new AddDirectoryDialog
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        IsChildDialogOpen = true;
        try
        {
            if (dialog.ShowDialog() == true && _viewModel != null)
            {
                _viewModel.AddDirectoryConfirmed(dialog.DirectoryName, dialog.DirectoryPath);
            }
        }
        finally
        {
            IsChildDialogOpen = false;
            Activate();
            Focus();
        }
    }

    // ═══ 设置 ═══
    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (IsSettingsPageOpen) return;
        DockSettingsRequested?.Invoke();
    }

    // ═══ Toast ═══
    private void ShowToast(string message)
    {
        // 简单实现：暂不显示 Toast，后续可加
    }
}
