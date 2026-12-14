using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DesktopOrganizer.ViewModels;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace DesktopOrganizer.Views;

/// <summary>托盘图标条。左键转发到真实托盘图标，右键弹出真实托盘菜单。</summary>
public partial class TrayStripView : System.Windows.Controls.UserControl
{
    public const double CellWidth = 44;
    private double _cellStep = CellWidth;
    private bool _compact;
    private bool _normalizingOffset;

    internal event Action<ContextMenu>? MenuRequested;

    public TrayStripView()
    {
        InitializeComponent();
        // 图标多到超出宽度时（常驻 + 隐藏十几枚），滚动条是隐藏的，滚轮默认也不横向滚，
        // 排在后面的图标就会彻底点不到。这里把竖向滚轮映射成横向滚动。
        PreviewMouseWheel += OnStripMouseWheel;
    }

    // Dock 传入扣除固定入口和应用区后的宽度。按单个单元的实际像素取整，避免缩放后逐枚累积误差。
    internal void FitToWidth(double availableWidth, double scale)
    {
        double Rounded(double width) => Math.Round(width * scale) / scale;
        var firstVisible = (int)Math.Round(StripScroll.HorizontalOffset / _cellStep);
        _cellStep = Rounded(CellWidth);
        var space = availableWidth - Rounded(Margin.Left + Margin.Right)
            - Rounded(StripDivider.Width) - Rounded(StripDivider.Margin.Right);
        var count = TrayItems.Items.Count;
        var arrows = Rounded(PreviousIcons.Width) + Rounded(NextIcons.Width);
        var showArrows = count * _cellStep > space + 0.01 && space + 0.01 >= arrows + _cellStep;
        // 放不下翻页箭头和一枚图标时使用菜单，始终给剩余图标提供可见入口。
        _compact = count > 0 && count * _cellStep > space + 0.01
            && space + 0.01 < arrows + _cellStep;
        MoreIcons.Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
        MoreIcons.Width = Math.Max(0, Math.Min(Rounded(22), space));
        StripScroll.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        PreviousIcons.Visibility = NextIcons.Visibility = showArrows ? Visibility.Visible : Visibility.Collapsed;
        if (showArrows) space -= arrows;

        var slots = _compact ? 0 : Math.Max(0, (int)Math.Floor((space + 0.01) / _cellStep));
        StripScroll.MaxWidth = slots * _cellStep;
        var index = Math.Clamp(firstVisible, 0, Math.Max(0, count - slots));
        if (Math.Abs(StripScroll.HorizontalOffset - index * _cellStep) > 0.01)
            StripScroll.ScrollToHorizontalOffset(index * _cellStep);
    }

    private void OnStripScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_normalizingOffset && !_compact && (e.ExtentWidthChange != 0 || e.ViewportWidthChange != 0))
        {
            var offset = Math.Clamp(Math.Round(StripScroll.HorizontalOffset / _cellStep) * _cellStep,
                0, StripScroll.ScrollableWidth);
            if (Math.Abs(offset - StripScroll.HorizontalOffset) > 0.01)
            {
                _normalizingOffset = true;
                StripScroll.ScrollToHorizontalOffset(offset);
                _normalizingOffset = false;
            }
        }
        PreviousIcons.IsEnabled = StripScroll.HorizontalOffset > 0.5;
        NextIcons.IsEnabled = StripScroll.ScrollableWidth - StripScroll.HorizontalOffset > 0.5;
    }

    private void ScrollIcons(int direction)
    {
        var index = Math.Round(StripScroll.HorizontalOffset / _cellStep) + direction;
        StripScroll.ScrollToHorizontalOffset(Math.Clamp(index * _cellStep, 0, StripScroll.ScrollableWidth));
    }

    private void OnPreviousIcons(object sender, RoutedEventArgs e) => ScrollIcons(-1);
    private void OnNextIcons(object sender, RoutedEventArgs e) => ScrollIcons(1);

    private void OnMoreIconsClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreIcons,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top, MaxHeight = 380 };
        foreach (var item in TrayItems.Items.OfType<TrayStripItem>())
        {
            var entry = new MenuItem { Header = item.Name, Command = item.InvokeCommand };
            if (item.Icon is { } icon) entry.Icon = new System.Windows.Controls.Image { Source = icon, Width = 20, Height = 20 };
            entry.PreviewMouseRightButtonUp += (_, args) =>
            {
                menu.IsOpen = false;
                item.ContextMenuCommand.Execute(null);
                args.Handled = true;
            };
            menu.Items.Add(entry);
        }
        if (MenuRequested is { } openMenu) openMenu(menu);
        else menu.IsOpen = true;
    }

    private void OnStripMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (StripScroll.ScrollableWidth <= 0.5) return;
        ScrollIcons(-Math.Sign(e.Delta));
        e.Handled = true;
    }

    private void OnIconLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrayStripItem item })
        {
            item.InvokeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnIconRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrayStripItem item })
        {
            item.ContextMenuCommand.Execute(null);
            e.Handled = true;
        }
    }
}
