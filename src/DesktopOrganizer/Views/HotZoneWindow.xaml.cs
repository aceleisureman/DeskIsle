using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Core;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using ContextMenuEventArgs = System.Windows.Controls.ContextMenuEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace DesktopOrganizer.Views;

/// <summary>
/// 仿造任务栏按钮：叠在开始左侧任务栏区域上（不注入 explorer）。
/// 图标本身由本进程矢量绘制，因此支持运行时替换（热注入）。
/// </summary>
public partial class HotZoneWindow : Window
{
    private static readonly Color AccentColor = Color.FromRgb(0xF5, 0xA6, 0x23);

    private bool _chromeApplied;
    private IntPtr _nativeHandle;
    private bool _positionQueued;
    public bool NeedsRecreation => _nativeHandle != IntPtr.Zero && !NativeMethods.IsWindow(_nativeHandle);
    public event Action? PositionInvalidated;
    private bool _isActive;
    private bool _isHover;
    private bool _lightTaskbar;
    private TaskbarIconStyle _style = TaskbarIconStyle.Tiles;

    public event Action? PointerEnteredHotZone;
    public event Action? PointerExitedHotZone;
    public event Action? Clicked;

    /// <summary>右键菜单操作。</summary>
    public event Action? ShowClicked;
    public event Action? SettingsClicked;
    public event Action<bool>? ExperimentalEmbedToggled;
    public event Action? ExitClicked;

    /// <summary>请求重新解析图标（主题 / 外部文件）。</summary>
    public event Action? IconReloadRequested;

    /// <summary>用户切换图标样式。</summary>
    public event Action<TaskbarIconStyle>? IconStyleRequested;

    public HotZoneWindow()
    {
        InitializeComponent();
        // 绝不出现在任务栏 / Alt-Tab / 托盘
        ShowInTaskbar = false;
        SourceInitialized += (_, _) =>
        {
            _nativeHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            ApplyChrome();
            System.Windows.Interop.HwndSource.FromHwnd(_nativeHandle)?.AddHook(OnWindowMessage);
        };
        ApplyIcon(_style, lightTaskbar: false, overrideImage: null);
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is NativeMethods.WM_DPICHANGED or NativeMethods.WM_DISPLAYCHANGE or NativeMethods.WM_SETTINGCHANGE)
        {
            if (!_positionQueued)
            {
                _positionQueued = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _positionQueued = false;
                    PositionInvalidated?.Invoke();
                }));
            }
        }
        return IntPtr.Zero;
    }

    public void PreparePixelSize(ScreenRect buttonPx)
    {
        ApplyChrome();
        var dpi = VisualTreeHelper.GetDpi(this);
        Width = Math.Max(1, buttonPx.Width) / Math.Max(0.5, dpi.DpiScaleX);
        Height = Math.Max(1, buttonPx.Height) / Math.Max(0.5, dpi.DpiScaleY);
        var iconSize = Math.Max(1, Math.Min(24, Math.Min(Width, Height) - 6));
        IconHost.Width = iconSize;
        IconHost.Height = iconSize;
        UpdateLayout();
    }

    public void MoveTo(ScreenRect buttonPx)
    {
        PreparePixelSize(buttonPx);
        // 原生定位是唯一坐标写入口；不要再用 WPF Left/Top 覆盖物理坐标。
        WindowChrome.MoveWindowPixels(this, buttonPx.Left, buttonPx.Top,
            Math.Max(1, buttonPx.Width), Math.Max(1, buttonPx.Height), topmost: true);
    }

    /// <summary>
    /// 应用图标：矢量样式或外部注入图，并按任务栏明暗选前景色。
    /// </summary>
    public void ApplyIcon(TaskbarIconStyle style, bool lightTaskbar, ImageSource? overrideImage)
    {
        _style = style;
        _lightTaskbar = lightTaskbar;

        var foreground = new SolidColorBrush(lightTaskbar
            ? Color.FromRgb(0x1B, 0x1B, 0x1F)
            : Color.FromRgb(0xF4, 0xF6, 0xFA));
        foreground.Freeze();

        var accent = new SolidColorBrush(AccentColor);
        accent.Freeze();

        var onAccent = new SolidColorBrush(Colors.White);
        onAccent.Freeze();

        MarkImage.Source = BuildMark(style, foreground, accent, onAccent);

        if (overrideImage is not null)
        {
            OverrideImageHost.Source = overrideImage;
            OverrideImageHost.Visibility = Visibility.Visible;
            MarkImage.Visibility = Visibility.Collapsed;
        }
        else
        {
            OverrideImageHost.Source = null;
            OverrideImageHost.Visibility = Visibility.Collapsed;
            MarkImage.Visibility = Visibility.Visible;
        }

        SetIconStyleChecked(style);
        UpdateBackground();
    }

    /// <summary>
    /// 生成 24×24 图标的 DrawingImage。
    /// 先在 0..24 加一层透明边界矩形，保证 Stretch=Uniform 按整幅 24 网格等比缩放，
    /// 各图层共享坐标系，强调块不会被单独拉伸。
    /// </summary>
    private static DrawingImage BuildMark(
        TaskbarIconStyle style,
        Brush foreground,
        Brush accent,
        Brush onAccent)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            Brushes.Transparent,
            null,
            new RectangleGeometry(new Rect(0, 0, 24, 24))));

        switch (style)
        {
            case TaskbarIconStyle.Stack:
                group.Children.Add(new GeometryDrawing(foreground, null, IconLibrary.MarkStackBase));
                group.Children.Add(new GeometryDrawing(accent, null, IconLibrary.MarkStackAccent));
                break;

            case TaskbarIconStyle.Brand:
                group.Children.Add(new GeometryDrawing(accent, null, IconLibrary.MarkPlate));
                group.Children.Add(new GeometryDrawing(onAccent, null, IconLibrary.MarkBrandInner));
                break;

            default: // Tiles
                group.Children.Add(new GeometryDrawing(foreground, null, IconLibrary.MarkTilesBase));
                group.Children.Add(new GeometryDrawing(accent, null, IconLibrary.MarkTilesAccent));
                break;
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    public void SetIconStyleChecked(TaskbarIconStyle style)
    {
        StyleTilesItem.IsChecked = style == TaskbarIconStyle.Tiles;
        StyleStackItem.IsChecked = style == TaskbarIconStyle.Stack;
        StyleBrandItem.IsChecked = style == TaskbarIconStyle.Brand;
    }

    /// <summary>把当前图标渲染成 HICON（调用方负责 DestroyIcon）。</summary>
    public IntPtr RenderIconHicon(int pixelSize)
    {
        try
        {
            pixelSize = Math.Clamp(pixelSize, 16, 256);
            IconHost.UpdateLayout();

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var brush = new VisualBrush(IconHost)
                {
                    Stretch = Stretch.Uniform,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center,
                };
                dc.DrawRectangle(brush, null, new Rect(0, 0, pixelSize, pixelSize));
            }

            var target = new RenderTargetBitmap(pixelSize, pixelSize, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var buffer = new MemoryStream();
            encoder.Save(buffer);
            buffer.Position = 0;

            using var bitmap = new System.Drawing.Bitmap(buffer);
            return bitmap.GetHicon();
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public void SetActiveLook(bool active)
    {
        _isActive = active;
        UpdateBackground();
    }

    private void UpdateBackground()
    {
        Color color;
        if (_isActive)
        {
            color = _lightTaskbar
                ? Color.FromArgb(0x2E, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
        }
        else if (_isHover)
        {
            color = _lightTaskbar
                ? Color.FromArgb(0x14, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            color = Colors.Transparent;
        }

        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Btn.Background = brush;
    }

    private void ApplyChrome()
    {
        if (_chromeApplied)
        {
            return;
        }

        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        helper.EnsureHandle();
        WindowChrome.ApplyHotZoneStyles(this);
        _chromeApplied = true;
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        _isHover = true;
        UpdateBackground();
        PointerEnteredHotZone?.Invoke();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _isHover = false;
        _isActive = false;
        UpdateBackground();
        PointerExitedHotZone?.Invoke();
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        Clicked?.Invoke();
        e.Handled = true;
    }

    public void SetExperimentalEmbedChecked(bool enabled)
    {
        EmbedMenuItem.IsChecked = enabled;
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        Btn.ContextMenu.PlacementTarget = Btn;
        Btn.ContextMenu.IsOpen = true;
        e.Handled = true;
    }

    private void OnShowMenuClick(object sender, RoutedEventArgs e) => ShowClicked?.Invoke();

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SettingsClicked?.Invoke();

    private void OnReloadIconClick(object sender, RoutedEventArgs e) => IconReloadRequested?.Invoke();

    private void OnIconStyleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string raw)
        {
            return;
        }

        var style = TaskbarIconService.ParseStyle(raw);
        SetIconStyleChecked(style);
        IconStyleRequested?.Invoke(style);
    }

    private void OnEmbedMenuClick(object sender, RoutedEventArgs e) =>
        ExperimentalEmbedToggled?.Invoke(EmbedMenuItem.IsChecked);

    private void OnExitMenuClick(object sender, RoutedEventArgs e) => ExitClicked?.Invoke();
}
