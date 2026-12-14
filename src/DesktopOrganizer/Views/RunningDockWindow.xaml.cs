using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using MouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using Point = System.Windows.Point;
using SystemColors = System.Windows.SystemColors;

namespace DesktopOrganizer.Views;

public partial class RunningDockWindow : Window
{
    private const double TileWidth = 56;
    // 启动器与工作目录是固定按钮（比应用图标略宽），其余是运行中的应用。
    private const double LauncherWidth = 62;
    private const double FoldersWidth = 62;
    private const double DockHeight = 88;
    private const double OuterPadding = 16;
    private const double DividerWidth = 8;
    private const double ScreenMargin = 10;
    private const uint MonitorDefaultToPrimary = 1;

    private readonly RunningWindowCatalog _catalog = new();
    private readonly ObservableCollection<Tile> _apps = new();
    private readonly Dictionary<string, RunningDockApp> _remainingApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _refreshTimer;
    private bool _refreshPending;
    private bool _refreshInProgress;
    private bool _trayNeedsApps = true;
    private int _visibilityVersion;
    private bool _positionPending;
    private long _nextPositionCheck;
    private (IntPtr Monitor, int Left, int Top, int Right, int Bottom, double Scale,
        int Apps, int Tray, bool TrayVisible, double TrayWidth)? _layoutKey;
    private int _layoutPixelWidth;
    private int _layoutPixelHeight;
    private double _appCellStep = TileWidth;
    private bool _closed;
    private bool _suppressedTopmost;
    private ContextMenu? _windowMenu;
    private (bool Light, double Opacity, bool HighContrast)? _theme;
    // 与主面板共用的调色板；为空时退回默认深色玻璃。
    private PanelPalette? _palette;
    // 托盘图标镜像：只在 Dock 可见时采样，藏起来就停，别空转。
    private readonly TrayStripViewModel _trayStrip;

    internal event Action? MainPanelRequested;
    internal bool IsDockVisible => IsVisible;

    internal RunningDockWindow()
    {
        // AllowsTransparency 必须在句柄创建前设定，因此不在 XAML 里声明。
        // Dock 保持分层透明窗口：自绘的白色玻璃底已经能透出壁纸，
        // 相比 DWM Acrylic 更能保证深色文字与图标的对比度。
        AllowsTransparency = true;
        // 在 InitializeComponent 解析 DynamicResource 之前预填充默认调色板，消除启动时的 Resource not found 警告。
        ApplyPalette(light: false, opacity: 1.0);
        InitializeComponent();
        LoadFixedTileIcons();
        _trayStrip = new TrayStripViewModel(Dispatcher);
        DockTrayStrip.DataContext = _trayStrip;
        DockTrayStrip.MenuRequested += OpenDockMenu;
        // 托盘图标的增删会改变托盘条宽度，Dock 要跟着重新量宽、重新居中。
        _trayStrip.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TrayStripViewModel.HasItems) or nameof(TrayStripViewModel.Items))
                QueueReposition();
        };
        AppItems.ItemsSource = _apps;
        InitializeFoldersFlyout();
        InitializePreviewFlyout();
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            // 125ms 太激进：每次 tick 都要枚举一遍所有顶层窗口并在 UI 线程更新 Dock 集合。
            // Dock 图标的增删对用户来说是秒级感知，400ms 完全够，UI 线程的争用降三倍。
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _refreshTimer.Tick += OnRefresh;
        SourceInitialized += (_, _) => WindowChrome.ApplyToolWindow(this);
        DpiChanged += (_, _) => { _layoutKey = null; QueueReposition(); };
        SystemParameters.StaticPropertyChanged += OnSystemDisplayChanged;
    }

    private void LoadFixedTileIcons()
    {
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-v2.ico");
            if (File.Exists(iconPath))
            {
                using var stream = File.OpenRead(iconPath);
                var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
                    stream,
                    System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                var best = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth)
                    .FirstOrDefault();
                if (best is not null)
                {
                    if (best.CanFreeze) best.Freeze();
                    LauncherIconImage.Source = AppIconFrames.Normalize(best) ?? best;
                }
            }
        }
        catch { }

        FoldersIconImage.Source = ShellFolderIcons.ForDefaultFolder(64);
    }

    internal void ApplyPalette(bool light, double opacity, PanelPalette? palette = null)
    {
        opacity = Math.Clamp(opacity, .3, 1);
        var theme = (Light: light, Opacity: opacity, HighContrast: SystemParameters.HighContrast);
        // 调色板变了也要重算（主题模式/配色风格/强调色在设置里切换）。
        if (_theme == theme && _palette == palette) return;
        _theme = theme;
        _palette = palette;

        if (theme.HighContrast)
        {
            Resources["RunningDockSurface"] = SystemColors.WindowBrush;
            Resources["RunningDockCardSurface"] = SystemColors.WindowBrush;
            Resources["RunningDockCardStroke"] = SystemColors.WindowTextBrush;
            Resources["RunningDockCardHeaderSurface"] = Resources["RunningDockCardFooterSurface"] = SystemColors.WindowBrush;
            Resources["RunningDockCardInk"] = SystemColors.WindowTextBrush;
            Resources["RunningDockCardMuted"] = SystemColors.WindowTextBrush;
            Resources["RunningDockCardLine"] = SystemColors.WindowTextBrush;
            Resources["RunningDockSheen"] = System.Windows.Media.Brushes.Transparent;
            Resources["RunningDockInk"] = Resources["RunningDockMuted"] = SystemColors.WindowTextBrush;
            Resources["RunningDockStroke"] = SystemColors.WindowTextBrush;
            Resources["RunningDockActive"] = Resources["RunningDockHover"] = SystemColors.WindowBrush;
            Resources["RunningDockIconTile"] = Resources["RunningDockIconTileHover"] = SystemColors.WindowBrush;
            Resources["RunningDockIconInk"] = SystemColors.WindowTextBrush;
            Resources["RunningDockBadgeFill"] = SystemColors.WindowBrush;
            Resources["RunningDockBadgeStroke"] = SystemColors.WindowTextBrush;
            Resources["RunningDockBadgeInk"] = SystemColors.WindowTextBrush;
            Resources["RunningDockCardTileHover"] = SystemColors.WindowBrush;
            Resources["RunningDockCardTilePressed"] = SystemColors.WindowBrush;
            Resources["RunningDockCardSelected"] = SystemColors.HighlightBrush;
            Resources["RunningDockCardSelectedInk"] = Resources["RunningDockCardSelectedStroke"] = SystemColors.HighlightTextBrush;
            Resources["RunningDockCardSheen"] = Resources["RunningDockCardInnerStroke"] =
                Resources["RunningDockCardSpecular"] = Resources["RunningDockCardGrain"] = System.Windows.Media.Brushes.Transparent;
            Resources["RunningDockFolderTile"] = Resources["RunningDockFolderTileHover"] = SystemColors.WindowBrush;
            Resources["RunningDockFolderGlyph"] = SystemColors.WindowTextBrush;
            Resources["RunningDockPreviewTileSurface"] = System.Windows.Media.Brushes.Transparent;
            Resources["RunningDockPreviewTileStroke"] = System.Windows.Media.Brushes.Transparent;
            Resources["RunningDockPreviewThumbSurface"] = SystemColors.WindowBrush;
            Resources["RunningDockPreviewThumbStroke"] = SystemColors.WindowTextBrush;
            Resources["RunningDockPreviewInk"] = Resources["RunningDockPreviewMuted"] = SystemColors.WindowTextBrush;
            Resources["RunningDockPreviewIconRing"] = SystemColors.WindowBrush;
            Resources["RunningDockPreviewIconRingStroke"] = SystemColors.WindowTextBrush;
            Resources["RunningDockPreviewActiveDot"] = SystemColors.HighlightBrush;
            Resources["RunningDockPreviewTileHover"] = Resources["RunningDockPreviewTilePressed"] = SystemColors.WindowBrush;
            Resources["RunningDockPreviewTileHoverStroke"] = SystemColors.HighlightBrush;
            Resources["RunningDockPreviewActiveStroke"] = SystemColors.WindowTextBrush;
            return;
        }

        var p = _palette ?? PanelPalette.Create(light: light, Color.FromRgb(0x8B, 0x7C, 0xFF), "Adaptive");

        // Dock 条：与主面板、弹出卡片共用同一套调色板，保持通透磨砂感的同时实现全局配色统一。
        var dockAlpha = (byte)Math.Round((p.IsLight ? 156 : 168) + 64 * opacity);
        var dockTop = WithAlpha(Lighten(p.Surface, p.IsLight ? 0.04 : 0.06), dockAlpha);
        var dockBottom = WithAlpha(Darken(p.Surface, 0.03), (byte)Math.Max(0, dockAlpha - 14));
        Put("RunningDockSurface", new LinearGradientBrush(dockTop, dockBottom, 90));
        // 顶缘高光：浅色更清透，深色更克制。
        Put("RunningDockSheen", new LinearGradientBrush(
            Color.FromArgb((byte)Math.Round((p.IsLight ? 56 : 22) * opacity), 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255), 110));
        Put("RunningDockStroke", new SolidColorBrush(WithAlpha(
            p.IsLight ? p.SurfaceStroke : Lighten(p.SurfaceStroke, 0.15),
            (byte)Math.Round((p.IsLight ? 110 : 72) + 46 * opacity))));
        // Dock 上的图标、文字与运行指示点跟随调色板前景，深浅模式均保持清晰对比度。
        Put("RunningDockInk", new SolidColorBrush(p.TextPrimary));
        Put("RunningDockMuted", new SolidColorBrush(p.TextSecondary));
        Put("RunningDockActive", new SolidColorBrush(WithAlpha(p.Hover, p.IsLight ? (byte)0xB0 : (byte)0xA8)));
        Put("RunningDockHover", new SolidColorBrush(WithAlpha(p.Hover, p.IsLight ? (byte)0x84 : (byte)0x78)));
        Put("RunningDockShadow", new SolidColorBrush(p.IsLight
            ? Color.FromArgb(46, 20, 28, 40)
            : Color.FromArgb(110, 0, 0, 0)));
        // 弹出卡片：跟随主面板配色，使用更稳定的底色承托目录内容。
        ApplyCardPalette(opacity);
    }

    /// <summary>
    /// 卡片配色：直接取主面板的调色板，做到“设置里改一次，全局统一”。
    /// 用细微渐变与分区底色区分层次，减少底层窗口对目录内容的干扰。
    /// </summary>
    private void ApplyCardPalette(double opacity)
    {
        var p = _palette ?? PanelPalette.Create(light: false, Color.FromRgb(0x8B, 0x7C, 0xFF), "Adaptive");
        // 主体跟随“背景透明度”设置：opacity 从 0.3 到 1，卡片 alpha 走 84%→98%。
        // 之前是 244+7*opacity，全程贴在 96% 以上，设置里拖动完全看不出变化。
        var baseAlpha = (byte)Math.Round((p.IsLight ? 200 : 196) + 55 * opacity);
        var top = WithAlpha(Lighten(p.Surface, p.IsLight ? 0.02 : 0.035), baseAlpha);
        var bottom = WithAlpha(Darken(p.Surface, 0.025), (byte)(baseAlpha - 2));
        Put("RunningDockCardSurface", new LinearGradientBrush(top, bottom, 90));
        Put("RunningDockCardStroke", new SolidColorBrush(p.SurfaceStroke));
        Put("RunningDockCardHeaderSurface", new SolidColorBrush(WithAlpha(p.Raised, 96)));
        Put("RunningDockCardFooterSurface", new SolidColorBrush(WithAlpha(p.Rail, 110)));

        Put("RunningDockCardInk", new SolidColorBrush(p.TextPrimary));
        Put("RunningDockCardMuted", new SolidColorBrush(p.TextSecondary));
        Put("RunningDockCardLine", new SolidColorBrush(p.Divider));
        // 顶部高光：浅色主题用白光，深色主题也用白光但更淡。
        Put("RunningDockCardSheen", new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb((byte)Math.Round((p.IsLight ? 42 : 14) * opacity), 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), p.IsLight ? 0.38 : 0.5),
                new GradientStop(Color.FromArgb((byte)Math.Round((p.IsLight ? 6 : 3) * opacity), 255, 255, 255), 1),
            },
        });
        Put("RunningDockCardInnerStroke", new SolidColorBrush(WithAlpha(
            p.IsLight ? Colors.White : p.SurfaceStroke,
            (byte)Math.Round((p.IsLight ? 110 : 22) * opacity))));
        Put("RunningDockCardSpecular", new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 0),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb((byte)Math.Round((p.IsLight ? 130 : 46) * opacity), 255, 255, 255), 0.45),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
            },
        });
        Put("RunningDockCardGrain", CreateGrainBrush(dark: p.IsLight));
        // 悬停与选中：都用调色板里的强调色系，不再是硬编码的白/紫。
        Put("RunningDockCardTileHover", new SolidColorBrush(WithAlpha(p.Hover, 0xA0)));
        Put("RunningDockCardTilePressed", new SolidColorBrush(WithAlpha(p.Accent, 0x38)));
        Put("RunningDockCardSelected", new SolidColorBrush(WithAlpha(p.Accent, 0x34)));
        Put("RunningDockCardSelectedInk", new SolidColorBrush(p.TextPrimary));
        Put("RunningDockCardSelectedStroke", new SolidColorBrush(WithAlpha(p.Accent, 0x58)));
        Put("RunningDockIconTile", new SolidColorBrush(WithAlpha(p.Accent, 0x2E)));
        Put("RunningDockIconTileHover", new SolidColorBrush(WithAlpha(p.Accent, 0x4A)));
        Put("RunningDockIconInk", new SolidColorBrush(p.Accent));
        Put("RunningDockBadgeFill", new SolidColorBrush(p.Accent));
        Put("RunningDockBadgeStroke", new SolidColorBrush(WithAlpha(p.OnAccent, 0xD2)));
        Put("RunningDockBadgeInk", new SolidColorBrush(p.OnAccent));

        // 窗口预览卡片：单层外卡承载内容，常态不画内卡片底色与内框，悬停时再浮现轻柔底色；
        // 缩略图仅保留极细轮廓，占位态沿用调色板柔和覆层色，全主题一致。
        Put("RunningDockPreviewTileSurface", new SolidColorBrush(Colors.Transparent));
        Put("RunningDockPreviewTileStroke", new SolidColorBrush(Colors.Transparent));
        Put("RunningDockPreviewThumbSurface", new SolidColorBrush(p.OverlayFill));
        Put("RunningDockPreviewThumbStroke", new SolidColorBrush(p.IsLight
            ? Color.FromArgb(0x18, 0x0F, 0x17, 0x2A)
            : Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)));
        Put("RunningDockPreviewInk", new SolidColorBrush(p.TextPrimary));
        Put("RunningDockPreviewMuted", new SolidColorBrush(p.TextSecondary));
        Put("RunningDockPreviewIconRing", new SolidColorBrush(p.OverlayFill));
        Put("RunningDockPreviewIconRingStroke", new SolidColorBrush(p.OverlayStroke));
        Put("RunningDockPreviewActiveDot", new SolidColorBrush(p.Accent));
        Put("RunningDockPreviewTileHover", new SolidColorBrush(WithAlpha(p.Hover, p.IsLight ? (byte)0x9E : (byte)0x6E)));
        Put("RunningDockPreviewTileHoverStroke", new SolidColorBrush(Colors.Transparent));
        Put("RunningDockPreviewTilePressed", new SolidColorBrush(WithAlpha(p.Hover, p.IsLight ? (byte)0xCC : (byte)0x9A)));
        Put("RunningDockPreviewActiveStroke", new SolidColorBrush(WithAlpha(p.Accent, 0x8C)));
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Lighten(Color color, double amount) => Color.FromRgb(
        (byte)Math.Min(255, color.R + (255 - color.R) * amount),
        (byte)Math.Min(255, color.G + (255 - color.G) * amount),
        (byte)Math.Min(255, color.B + (255 - color.B) * amount));

    private static Color Darken(Color color, double amount) => Color.FromRgb(
        (byte)Math.Max(0, color.R * (1 - amount)),
        (byte)Math.Max(0, color.G * (1 - amount)),
        (byte)Math.Max(0, color.B * (1 - amount)));


    private void Put(string key, Freezable brush)
    {
        brush.Freeze();
        Resources[key] = brush;
    }

    // 使用固定种子的稀疏噪点，保证每次渲染的颗粒完全一致。
    private static System.Windows.Media.Brush CreateGrainBrush(bool dark)
    {
        var drawing = new DrawingGroup();
        using (var ctx = drawing.Open())
        {
            var random = new Random(20261211);
            for (var i = 0; i < 90; i++)
            {
                var x = random.Next(0, 48);
                var y = random.Next(0, 48);
                var alpha = (byte)random.Next(8, 26);
                // 深底用白色颗粒，浅底用暗色颗粒，才能看出“磨砂”而不是脏点。
                var color = dark ? Color.FromArgb(alpha, 40, 52, 70) : Color.FromArgb(alpha, 255, 255, 255);
                ctx.DrawRectangle(new SolidColorBrush(color), null, new Rect(x, y, 1, 1));
            }
        }
        drawing.Freeze();
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 48, 48),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    private void OnSystemDisplayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast) && _theme is { } theme)
            ApplyPalette(theme.Light, theme.Opacity);

        // 屏幕分辨率、缩放比例、工作区和任务栏位置变化时，SystemParameters
        // 会触发静态属性通知。把重定位合并到一次 UI 调度，避免 Explorer
        // 重建任务栏期间连续 SetWindowPos 造成 Dock 抖动。
        _layoutKey = null;
        QueueReposition();
    }

    private void QueueReposition()
    {
        if (_closed || !IsVisible || _positionPending || Dispatcher.HasShutdownStarted)
            return;

        _positionPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _positionPending = false;
            if (!_closed && IsVisible)
                PositionDock();
        }));
    }

    internal void SetDockVisible(bool visible)
    {
        if (_closed) return;
        if (visible)
        {
            if (IsVisible)
            {
                // Shell 通知也会走到这里。位置通常由尺寸、DPI 和工作区事件更新，仅低频兜底。
                if (Environment.TickCount64 >= _nextPositionCheck) QueueReposition();
                return;
            }
            PositionDock();
            _trayStrip.Start();
            Show();
            QueueReposition();
            // 首屏没有应用时立即开始后台枚举，后续窗口事件仍由计时器合并。
            if (_apps.Count == 0 && !_refreshInProgress) _ = RefreshAppsAsync();
            else QueueRefresh();
        }
        else if (IsVisible)
        {
            _visibilityVersion++;
            _trayNeedsApps = true;
            _refreshTimer.Stop();
            _refreshPending = false;
            _trayStrip.Stop();
            if (_windowMenu is not null) _windowMenu.IsOpen = false;
            ClosePreview();
            Hide();
        }
    }

    internal void ResetTray()
    {
        _layoutKey = null;
        QueueReposition();
        _trayStrip.ResetShell();
    }

    internal void QueueRefresh()
    {
        if (_closed || !IsVisible) return;
        _refreshPending = true;
        if (!_refreshInProgress && !_refreshTimer.IsEnabled) _refreshTimer.Start();
    }

    private void OnRefresh(object? sender, EventArgs e) => _ = RefreshAppsAsync();

    private async Task RefreshAppsAsync()
    {
        _refreshTimer.Stop();
        if (_closed || !IsVisible || _refreshInProgress) return;
        _refreshPending = false;
        _refreshInProgress = true;
        var version = _visibilityVersion;
        try
        {
            SyncTopmostForOverlay();
            var apps = await Task.Run(_catalog.Capture);
            if (!_closed && IsVisible && version == _visibilityVersion) ApplySnapshot(apps);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"读取桌面 Dock 窗口失败：{ex}");
        }
        finally
        {
            _refreshInProgress = false;
            if (_refreshPending) QueueRefresh();
        }
    }

    private void ApplySnapshot(IReadOnlyList<RunningDockApp> apps)
    {
        _remainingApps.Clear();
        foreach (var app in apps) _remainingApps.Add(app.Key, app);
        int oldCount = _apps.Count;
        var trayChanged = _trayNeedsApps || oldCount != apps.Count;
        for (int i = _apps.Count - 1; i >= 0; i--)
        {
            var tile = _apps[i];
            if (_remainingApps.Remove(tile.Key, out var app)) trayChanged |= tile.Update(app);
            else
            {
                _apps.RemoveAt(i);
                trayChanged = true;
            }
        }
        if (_remainingApps.Count > 0)
        {
            foreach (var app in apps)
                if (_remainingApps.ContainsKey(app.Key)) _apps.Add(new Tile(app));
            _remainingApps.Clear();
        }

        if (trayChanged)
        {
            _trayStrip.UpdateRunningApps(apps);
            _trayNeedsApps = false;
        }
        if (oldCount != _apps.Count) QueueReposition();
        PrunePreview(apps);
    }

    private void PositionDock()
    {
        var tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
        var monitor = tray != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(tray, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(IntPtr.Zero, MonitorDefaultToPrimary);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info)) return;
        var work = info.rcWork;
        int workWidth = work.Right - work.Left;
        int workHeight = work.Bottom - work.Top;
        if (workWidth <= 0 || workHeight <= 0) return;
        _nextPositionCheck = Environment.TickCount64 + 6000;

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        bool onTargetMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST) == monitor;
        double dpiScale = NativeMethods.GetWindowScale(!onTargetMonitor && tray != IntPtr.Zero ? tray : hwnd);
        _trayStrip.SetDpiScale(dpiScale);
        int margin = (int)Math.Round(ScreenMargin * dpiScale);

        int maxPixels = Math.Max(1, workWidth - 2 * margin);
        var layoutKey = (monitor, work.Left, work.Top, work.Right, work.Bottom, dpiScale,
            _apps.Count, _trayStrip.Items.Count, DockTrayStrip.Visibility == Visibility.Visible,
            double.IsNaN(DockTrayStrip.Width) ? -1 : DockTrayStrip.Width);
        int pixelWidth;
        int pixelHeight;
        if (_layoutKey == layoutKey)
        {
            pixelWidth = _layoutPixelWidth;
            pixelHeight = _layoutPixelHeight;
        }
        else
        {
            double Rounded(double width) => Math.Round(width * dpiScale) / dpiScale;
            var fixedWidth = Rounded(OuterPadding) + Rounded(LauncherWidth) + Rounded(FoldersWidth);
            if (_apps.Count > 0) fixedWidth += Rounded(DividerWidth);
            var available = Math.Max(0, maxPixels / dpiScale - fixedWidth);
            var tileWidth = Rounded(TileWidth);
            var firstApp = (int)Math.Round(AppViewport.HorizontalOffset / _appCellStep);
            _appCellStep = tileWidth;
            var appsWidth = _apps.Count * tileWidth;

            // 空间足够时展示全部图标。两组都很长时给应用区留出一半，避免托盘挤掉应用。
            var trayWidth = 0.0;
            if (DockTrayStrip.Visibility == Visibility.Visible)
            {
                var reserved = Math.Min(appsWidth, available / 2);
                DockTrayStrip.FitToWidth(available - reserved, dpiScale);
                DockTrayStrip.Measure(new System.Windows.Size(double.PositiveInfinity, DockHeight));
                trayWidth = DockTrayStrip.DesiredSize.Width;
            }

            var appSpace = Math.Max(0, available - trayWidth);
            bool scrolls = appsWidth > appSpace + 0.01;
            var arrows = Rounded(PreviousApps.Width) + Rounded(NextApps.Width);
            bool compact = _apps.Count > 0 && scrolls && appSpace + 0.01 < arrows + tileWidth;
            var slots = _apps.Count;
            if (compact)
            {
                slots = 0;
                MoreApps.Width = Math.Min(Rounded(22), appSpace);
                appsWidth = MoreApps.Width;
            }
            else if (scrolls)
            {
                slots = Math.Max(1, (int)Math.Floor((appSpace - arrows + 0.01) / tileWidth));
                appsWidth = arrows + slots * tileWidth;
            }
            AppViewport.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            AppViewport.MaxWidth = slots * tileWidth;
            MoreApps.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            var desiredWidth = fixedWidth + appsWidth + trayWidth;
            pixelWidth = Math.Max(1, Math.Min(maxPixels, (int)Math.Ceiling(desiredWidth * dpiScale)));
            pixelHeight = Math.Min(workHeight, (int)Math.Ceiling(DockHeight * dpiScale));

            AppDivider.Visibility = _apps.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            PreviousApps.Visibility = NextApps.Visibility = scrolls && !compact ? Visibility.Visible : Visibility.Collapsed;
            var index = scrolls && !compact ? Math.Clamp(firstApp, 0, Math.Max(0, _apps.Count - slots)) : 0;
            AppViewport.ScrollToHorizontalOffset(index * tileWidth);
            _layoutKey = layoutKey;
            _layoutPixelWidth = pixelWidth;
            _layoutPixelHeight = pixelHeight;
        }
        int left = work.Left + (workWidth - pixelWidth) / 2;
        int top = Math.Max(work.Top, work.Bottom - margin - pixelHeight);

        if (NativeMethods.GetWindowRect(hwnd, out var rect)
            && rect.Left == left && rect.Top == top && rect.Right == left + pixelWidth && rect.Bottom == top + pixelHeight)
            return;
        // 固定时始终置顶（截图/全屏浮层激活时临时退让）；取消固定后允许被其它窗口盖住。
        var effectiveTopmost = _pinned && !_suppressedTopmost;
        NativeMethods.SetWindowPos(hwnd,
            new IntPtr(effectiveTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST),
            left, top, pixelWidth, pixelHeight, NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>
    /// 截图工具（微信/QQ/Snipaste/PixPin/系统截图等）或全屏应用位于前台时，
    /// 临时取消 Dock 置顶并收起浮层，避免遮挡截图选区；结束后自动恢复置顶。
    /// </summary>
    private void SyncTopmostForOverlay()
    {
        if (!_pinned) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var suppress = IsFullscreenOverlayActive(hwnd);
        if (suppress == _suppressedTopmost) return;
        _suppressedTopmost = suppress;
        Topmost = !suppress;
        NativeMethods.SetWindowPos(hwnd,
            new IntPtr(suppress ? NativeMethods.HWND_NOTOPMOST : NativeMethods.HWND_TOPMOST),
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (suppress)
        {
            CloseFoldersFlyout();
            ClosePreview();
        }
    }

    private static bool IsFullscreenOverlayActive(IntPtr ownHwnd)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == ownHwnd) return false;
        var className = new System.Text.StringBuilder(64);
        if (NativeMethods.GetClassName(fg, className, className.Capacity) > 0)
        {
            var cls = className.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return false;
        }
        if (!NativeMethods.GetWindowRect(fg, out var rect)) return false;
        var monitor = NativeMethods.MonitorFromWindow(fg, MonitorDefaultToPrimary);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info)) return false;
        var mon = info.rcMonitor;
        return rect.Left <= mon.Left + 2 && rect.Top <= mon.Top + 2
            && rect.Right >= mon.Right - 2 && rect.Bottom >= mon.Bottom - 2;
    }

    private void OnAppScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentWidthChange != 0 || e.ViewportWidthChange != 0)
        {
            var offset = Math.Clamp(Math.Round(AppViewport.HorizontalOffset / _appCellStep) * _appCellStep,
                0, AppViewport.ScrollableWidth);
            if (Math.Abs(offset - AppViewport.HorizontalOffset) > .01)
                AppViewport.ScrollToHorizontalOffset(offset);
        }
        PreviousApps.IsEnabled = AppViewport.HorizontalOffset > .5;
        NextApps.IsEnabled = AppViewport.HorizontalOffset < AppViewport.ScrollableWidth - .5;
    }

    private void OnAppMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (AppViewport.ScrollableWidth <= .5) return;
        ScrollApps(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
    }

    private void ScrollApps(int direction)
    {
        var index = Math.Round(AppViewport.HorizontalOffset / _appCellStep) + direction * 3;
        AppViewport.ScrollToHorizontalOffset(Math.Clamp(index * _appCellStep, 0, AppViewport.ScrollableWidth));
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e) => ScrollApps(-1);
    private void OnNextClick(object sender, RoutedEventArgs e) => ScrollApps(1);
    private void OnMainPanelClick(object sender, RoutedEventArgs e) => MainPanelRequested?.Invoke();

    private void OnMoreAppsClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Top, PlacementTarget = MoreApps, MaxHeight = 380 };
        foreach (var tile in _apps)
        {
            var app = new MenuItem { Header = tile.Hint };
            foreach (var window in tile.Windows)
            {
                var item = new MenuItem { Header = window.Title };
                item.Click += (_, _) => Activate(window);
                app.Items.Add(item);
            }
            menu.Items.Add(app);
        }
        OpenDockMenu(menu);
    }

    private void OnDockBackgroundRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? source = e.OriginalSource as DependencyObject; source is not null;)
        {
            if (source is Button or TrayStripView) return;
            if (ReferenceEquals(source, DockRoot)) break;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        var refresh = new MenuItem { Header = "刷新托盘图标" };
        refresh.Click += (_, _) => _trayStrip.RefreshNow();
        menu.Items.Add(refresh);
        OpenDockMenu(menu);
        e.Handled = true;
    }

    private void OpenDockMenu(ContextMenu menu)
    {
        if (_windowMenu is not null) _windowMenu.IsOpen = false;
        CloseFoldersFlyout();
        ClosePreview();
        menu.Closed += (_, _) => { if (ReferenceEquals(_windowMenu, menu)) _windowMenu = null; };
        _windowMenu = menu;
        menu.IsOpen = true;
    }

    private void OnAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Tile tile } button) return;
        // 多窗口应用左键直接弹出窗口预览供选择，避免重复激活当前前台窗口造成“点击无反应”。
        if (tile.Windows.Count > 1)
        {
            ToggleMultiWindowPreview(tile, button);
            return;
        }
        ClosePreview();
        if (tile.Windows.Count == 1) Activate(tile.Windows[0]);
    }

    /// <summary>切换窗口的落点；测试用它可以记录“点到了哪个窗口”，不必真的抢前台。</summary>
    internal Action<RunningWindow>? WindowActivator { get; set; }

    private void Activate(RunningWindow window)
    {
        if (_windowMenu is not null) _windowMenu.IsOpen = false;
        (WindowActivator ?? RunningWindowCatalog.Activate)(window);
        QueueRefresh();
    }

    private void OnAppRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { DataContext: Tile tile } button) return;
        e.Handled = true;
        if (_windowMenu is not null) _windowMenu.IsOpen = false;
        CloseFoldersFlyout();
        ClosePreview();
        if (tile.Windows.Count == 0) return;

        var menu = new ContextMenu
        {
            DataContext = tile,
            Placement = PlacementMode.Top,
            PlacementTarget = button,
            MaxHeight = 380,
        };
        foreach (var window in tile.Windows)
        {
            var title = new TextBlock { Text = window.Title, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };
            var item = new MenuItem { Header = title };
            System.Windows.Automation.AutomationProperties.SetName(item, window.Title);
            item.Click += (_, _) => Activate(window);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => { if (ReferenceEquals(_windowMenu, menu)) _windowMenu = null; };
        _windowMenu = menu;
        menu.IsOpen = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefresh;
        DockTrayStrip.MenuRequested -= OpenDockMenu;
        _trayStrip.Dispose();
        SystemParameters.StaticPropertyChanged -= OnSystemDisplayChanged;
        if (_windowMenu is not null) _windowMenu.IsOpen = false;
        ClosePreview();
        base.OnClosed(e);
    }

    private sealed class Tile : INotifyPropertyChanged
    {
        private RunningDockApp _app;

        internal Tile(RunningDockApp app) => _app = app;
        internal string Key => _app.Key;
        internal IReadOnlyList<RunningWindow> Windows => _app.Windows;
        public ImageSource? Icon => _app.Icon;
        public string Initial => StringInfo.GetNextTextElement(_app.Name);
        public bool IsActive => _app.IsActive;
        public string Hint => Windows.Count > 1 ? $"{_app.Name} · {Windows.Count} 个窗口" : _app.Name;
        /// <summary>多窗口时 Dock 图标改为弹预览卡片，不再显示文字提示。</summary>
        public bool HasMultipleWindows => _app.Windows.Count > 1;

        public event PropertyChangedEventHandler? PropertyChanged;

        // 返回托盘高清图的匹配依据是否变化。切换前台窗口无需重新排序并发送应用列表。
        internal bool Update(RunningDockApp app)
        {
            var previous = _app;
            _app = app;
            var iconChanged = !ReferenceEquals(previous.Icon, app.Icon);
            // 同一批窗口顺序或标题变化时仅替换快照，图标控件继续复用。
            if (previous.Name != app.Name || previous.Windows.Count != app.Windows.Count || iconChanged)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            else if (previous.IsActive != app.IsActive)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            return iconChanged || previous.ExecutablePath != app.ExecutablePath || previous.DisplayName != app.DisplayName;
        }
    }
}
