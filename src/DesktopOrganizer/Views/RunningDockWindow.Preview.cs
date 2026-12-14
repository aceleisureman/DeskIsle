using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using Button = System.Windows.Controls.Button;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace DesktopOrganizer.Views;

/// <summary>
/// 预览卡片里的一项：对应某个应用的一个顶层窗口。
/// 缩略图分两段到达（先占位、后图片），所以每一项都要能通知界面刷新。
/// </summary>
internal sealed class WindowPreviewItem : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private string _placeholder = "正在读取预览…";
    private bool _isStale;
    private string _staleHint = "";

    internal WindowPreviewItem(RunningWindow window, ImageSource? icon, bool isActive)
    {
        Window = window;
        Title = window.Title;
        Icon = icon;
        IsActive = isActive;
    }

    internal RunningWindow Window { get; }
    public IntPtr Handle => Window.Id.Handle;
    public string Title { get; }
    public ImageSource? Icon { get; }
    public bool IsActive { get; }

    /// <summary>缩略图；为空时界面显示占位说明。</summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        internal set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            Notify(nameof(Thumbnail));
            Notify(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    /// <summary>占位文字：抓不到图时说明原因，而不是一直写着“正在读取”。</summary>
    public string Placeholder
    {
        get => _placeholder;
        private set
        {
            if (_placeholder == value) return;
            _placeholder = value;
            Notify(nameof(Placeholder));
        }
    }

    internal void Apply(ThumbnailResult result)
    {
        if (result.Bitmap is not null)
        {
            Thumbnail = result.Bitmap;
            IsStale = result.IsStale;
            StaleHint = result.IsStale ? (result.Reason ?? "显示上次画面") : "";
            return;
        }
        IsStale = false;
        StaleHint = "";
        MarkUnavailable(result.Reason);
    }

    internal void MarkUnavailable(string? reason = null)
    {
        if (_thumbnail is not null) return;
        Placeholder = string.IsNullOrWhiteSpace(reason)
            ? "该窗口暂时无法预览\n点击仍可切换"
            : $"{reason}\n点击仍可切换";
    }

    /// <summary>显示的是缓存画面（窗口最小化 / 抓不到当前帧），界面会压暗并标注。</summary>
    public bool IsStale
    {
        get => _isStale;
        private set
        {
            if (_isStale == value) return;
            _isStale = value;
            Notify(nameof(IsStale));
        }
    }

    /// <summary>缓存画面的说明，例如“窗口已最小化”。</summary>
    public string StaleHint
    {
        get => _staleHint;
        private set
        {
            if (_staleHint == value) return;
            _staleHint = value;
            Notify(nameof(StaleHint));
            Notify(nameof(HasStaleHint));
        }
    }

    public bool HasStaleHint => _staleHint.Length > 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Dock 上的多窗口预览：悬停图标列出该程序所有窗口的缩略图，点哪张就切到哪个窗口，
/// 右上角 × 关掉那一个窗口。行为对齐 Windows 任务栏的窗口预览。
/// </summary>
public partial class RunningDockWindow
{
    private const double PreviewTileWidth = 230;
    private const double PreviewTileHeight = 180;
    private const double PreviewCellGap = 6;
    private const double PreviewPadding = 8;
    private const int MaxPreviewColumns = 4;
    private const int MaxPreviewItems = 12;
    // 缩略图轮询间隔：任务栏是 DWM 实时画面，这里用静态抓图，900ms 一次已足够“像在动”。
    private const int PreviewRefreshMs = 900;

    private static readonly TimeSpan PreviewOpenDelay = TimeSpan.FromMilliseconds(320);
    private static readonly TimeSpan PreviewCloseDelay = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan PreviewClickCloseDelay = TimeSpan.FromMilliseconds(480);

    private readonly ObservableCollection<WindowPreviewItem> _previews = new();
    private DispatcherTimer? _previewTimer;
    private Button? _previewAnchor;
    private Tile? _previewOwner;
    private bool _closePreviewOnTimer;
    private bool _previewOpenedByClick;
    // 预览会话版本号：关掉/换一个应用后，旧的后台抓图任务据此自行退出。
    private int _previewVersion;

    private void InitializePreviewFlyout()
    {
        PreviewItems.ItemsSource = _previews;
        WindowPreviewFlyout.PlacementTarget = this;
        // 指针移进卡片就撤销“准备关闭”，离开卡片再重新计时：和任务栏预览一样，
        // 可以停在卡片上看缩略图，移开才收起。
        WindowPreviewFlyout.MouseEnter += (_, _) =>
        {
            _previewOpenedByClick = false;
            _previewTimer?.Stop();
        };
        WindowPreviewFlyout.MouseLeave += (_, _) => SchedulePreview(null, open: false);
        // Popup 被外部关掉（例如 Dock 隐藏）时，让后台抓图循环停下。
        WindowPreviewFlyout.Closed += (_, _) =>
        {
            _previewOpenedByClick = false;
            _previewVersion++;
        };
    }

    private void OnDockTileEnter(object sender, MouseEventArgs e)
    {
        if (_closed || sender is not Button button || button.DataContext is not Tile tile) return;
        // 单窗口也弹预览：用户希望点开就能先看一眼画面，而不是只有多窗口才有资格。
        if (tile.Windows.Count == 0) return;
        if (WindowPreviewFlyout.IsOpen && ReferenceEquals(_previewOwner, tile))
        {
            _previewTimer?.Stop();
            return;
        }
        SchedulePreview(button, open: true);
    }

    private void ToggleMultiWindowPreview(Tile tile, Button button)
    {
        if (_closed || tile.Windows.Count <= 1) return;
        if (_windowMenu is not null) _windowMenu.IsOpen = false;
        CloseFoldersFlyout();

        if (WindowPreviewFlyout.IsOpen && ReferenceEquals(_previewOwner, tile))
        {
            // 若是悬停刚弹出时用户立刻点击，保持展开不闪退；再次点击同一图标才收起。
            if (_previewOpenedByClick)
            {
                ClosePreview();
                return;
            }
            _previewOpenedByClick = true;
            _previewTimer?.Stop();
            return;
        }

        _previewTimer?.Stop();
        OpenPreview(tile, button);
        _previewOpenedByClick = true;
    }

    private void OnDockTileLeave(object sender, MouseEventArgs e) => SchedulePreview(null, open: false);

    /// <summary>用一次性短定时器合并连续的进出事件，避免鼠标扫过 Dock 时连续弹窗。</summary>
    private void SchedulePreview(Button? anchor, bool open)
    {
        if (_closed) return;
        _closePreviewOnTimer = !open;
        if (open) _previewAnchor = anchor;
        _previewTimer ??= new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _previewTimer.Stop();
        _previewTimer.Interval = open
            ? PreviewOpenDelay
            : (_previewOpenedByClick ? PreviewClickCloseDelay : PreviewCloseDelay);
        _previewTimer.Tick -= OnPreviewTimerTick;
        _previewTimer.Tick += OnPreviewTimerTick;
        _previewTimer.Start();
    }

    private void OnPreviewTimerTick(object? sender, EventArgs e)
    {
        _previewTimer?.Stop();
        if (_closed) return;
        if (_closePreviewOnTimer)
        {
            // 指针已经移进卡片（或还停在图标上）就不要关。
            if (WindowPreviewFlyout.IsMouseOver || _previewAnchor?.IsMouseOver == true) return;
            ClosePreview();
            return;
        }
        if (_previewAnchor is { } button && button.IsMouseOver
            && button.DataContext is Tile tile && tile.Windows.Count > 0)
            OpenPreview(tile, button);
    }

    private void OpenPreview(Tile tile, Button button)
    {
        if (_closed || tile.Windows.Count == 0) return;
        var windows = tile.Windows;
        var count = Math.Min(windows.Count, MaxPreviewItems);
        _previews.Clear();
        for (var i = 0; i < count; i++)
        {
            // 窗口列表已按“前台优先”排好，第一项就是当前活动窗口。
            _previews.Add(new WindowPreviewItem(windows[i], tile.Icon, tile.IsActive && i == 0));
        }
        _previewOwner = tile;
        _previewAnchor = button;
        ApplyPreviewLayout();
        PlacePreview();
        WindowPreviewFlyout.IsOpen = true;
        var version = ++_previewVersion;
        _ = RefreshPreviewThumbnailsAsync(version);
    }

    /// <summary>按窗口数量排成 1~2 行：4 个以内单行，多了就两行，再多的分页由 Dock 图标自己轮换。</summary>
    private void ApplyPreviewLayout()
    {
        var count = Math.Max(1, _previews.Count);
        var columns = count <= MaxPreviewColumns ? count : (int)Math.Ceiling(count / 2.0);
        columns = Math.Min(columns, MaxPreviewColumns);
        var rows = (int)Math.Ceiling(count / (double)columns);
        // ItemsControl 外边距为 (8, 8, 2, 2)，每格右侧/下方自带 6px 间隔，配合居中呈现对称留白。
        // 额外加上外框 2px 边框 + 2px 取整余量，避免最后一格被 WrapPanel 误判折行。
        var trailingPadding = PreviewPadding - PreviewCellGap;
        PreviewCard.Width = PreviewPadding + trailingPadding + columns * (PreviewTileWidth + PreviewCellGap) + 4;
        PreviewCard.Height = PreviewPadding + trailingPadding + rows * (PreviewTileHeight + PreviewCellGap) + 4;
    }

    /// <summary>
    /// 把卡片摆到图标正上方并限制在工作区内；Dock 贴在屏幕顶部时翻到下方。
    /// 全程用物理像素计算再按 DPI 折算成 Popup 的偏移量，避免 150% 缩放下卡片跑偏。
    /// </summary>
    private void PlacePreview()
    {
        if (_previewAnchor is not { } button || !button.IsVisible) return;
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var dock)) return;
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info)) return;

        var scale = NativeMethods.GetWindowScale(hwnd);
        var point = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), this);
        var work = info.rcWork;
        int width = (int)Math.Ceiling(PreviewCard.Width * scale);
        int height = (int)Math.Ceiling(PreviewCard.Height * scale);
        int anchorX = dock.Left + (int)Math.Round(point.X * scale);
        int left = Math.Clamp(anchorX - width / 2, work.Left + 8,
            Math.Max(work.Left + 8, work.Right - width - 8));
        int top = dock.Top - height - (int)Math.Round(12 * scale);
        if (top < work.Top + 8) top = dock.Bottom + (int)Math.Round(12 * scale);

        WindowPreviewFlyout.HorizontalOffset = (left - dock.Left) / scale;
        WindowPreviewFlyout.VerticalOffset = (top - dock.Top) / scale;
    }

    /// <summary>
    /// 顺序抓图并持续刷新：一次只占用一个后台线程，避免同时 PrintWindow 十几个窗口。
    /// 每次抓回来都重新赋值，界面就是“近实时”的画面而不是一张定格的截图。
    /// </summary>
    private async Task RefreshPreviewThumbnailsAsync(int version)
    {
        while (!_closed && version == _previewVersion && WindowPreviewFlyout.IsOpen)
        {
            foreach (var item in _previews.ToArray())
            {
                if (_closed || version != _previewVersion || !WindowPreviewFlyout.IsOpen) return;
                var handle = item.Handle;
                var result = await Task.Run(() => WindowThumbnailService.Capture(handle));
                if (_closed || version != _previewVersion) return;
                item.Apply(result);
            }
            if (_closed || version != _previewVersion || !WindowPreviewFlyout.IsOpen) return;
            try { await Task.Delay(PreviewRefreshMs); }
            catch (TaskCanceledException) { return; }
        }
    }

    /// <summary>点缩略图：先收卡片，再切到对应的窗口（含最小化恢复与前台提升）。</summary>
    private void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WindowPreviewItem item }) return;
        e.Handled = true;
        ClosePreview();
        Activate(item.Window);
    }

    /// <summary>点缩略图右上角的 ×：只关掉这一个窗口，卡片里其余窗口继续显示。</summary>
    private void OnPreviewClose(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WindowPreviewItem item }) return;
        e.Handled = true;
        RunningWindowCatalog.Close(item.Window);
        _previews.Remove(item);
        if (_previews.Count == 0)
        {
            ClosePreview();
            return;
        }
        ApplyPreviewLayout();
        PlacePreview();
        QueueRefresh();
    }

    private void ClosePreview()
    {
        _previewTimer?.Stop();
        _previewOpenedByClick = false;
        _previewVersion++;
        if (WindowPreviewFlyout.IsOpen) WindowPreviewFlyout.IsOpen = false;
        _previews.Clear();
        _previewOwner = null;
    }

    /// <summary>Dock 快照变化后，图标已经消失/换组时把卡片一并收起，避免预览指向死窗口。</summary>
    private void PrunePreview(IReadOnlyList<RunningDockApp> apps)
    {
        if (_previewOwner is null || _closed) return;
        if (_apps.Contains(_previewOwner)) return;
        ClosePreview();
    }
}
