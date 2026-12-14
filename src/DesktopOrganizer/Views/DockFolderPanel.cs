using System.Windows;
using System.Windows.Controls;
using Panel = System.Windows.Controls.Panel;
using Size = System.Windows.Size;

namespace DesktopOrganizer.Views;

/// <summary>外层 ScrollViewer 负责像素滚动。复用视口和相邻行所需的磁贴，保留完整滚动高度。</summary>
public sealed class DockFolderPanel : Panel
{
    // FolderTileSmall 尺寸加两侧 Margin。
    private const double CellWidth = 112 + 2 * 3;
    private const double CellHeight = 118 + 2 * 4;
    private int _columns = 1;
    private int _first;
    private int _end;

    public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
        nameof(Entries), typeof(IReadOnlyList<DockFolder>), typeof(DockFolderPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public IReadOnlyList<DockFolder>? Entries
    {
        get => (IReadOnlyList<DockFolder>?)GetValue(EntriesProperty);
        set => SetValue(EntriesProperty, value);
    }

    internal int FirstVisible { get; private set; }
    internal int VisibleEnd { get; private set; }
    internal event Action? VisibleRangeChanged;
    private IReadOnlyList<DockFolder>? _measuredEntries;

    public static readonly DependencyProperty VerticalOffsetProperty = DependencyProperty.Register(
        nameof(VerticalOffset), typeof(double), typeof(DockFolderPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ViewportHeightProperty = DependencyProperty.Register(
        nameof(ViewportHeight), typeof(double), typeof(DockFolderPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double VerticalOffset
    {
        get => (double)GetValue(VerticalOffsetProperty);
        set => SetValue(VerticalOffsetProperty, value);
    }

    public double ViewportHeight
    {
        get => (double)GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var entries = Entries ?? Array.Empty<DockFolder>();
        var count = entries.Count;
        _columns = double.IsFinite(availableSize.Width)
            ? Math.Max(1, (int)(availableSize.Width / CellWidth)) : 8;
        var rows = (count + _columns - 1) / _columns;
        var height = rows * CellHeight;
        // 首次测量早于 ScrollViewer 回报视口大小，此时按卡片的三行估算。
        var viewport = ViewportHeight > 0 ? ViewportHeight : 3 * CellHeight;
        var offset = Math.Clamp(VerticalOffset, 0, Math.Max(0, height - viewport));
        var firstVisible = (int)(offset / CellHeight) * _columns;
        var visibleEnd = Math.Min(count, (int)Math.Ceiling((offset + viewport) / CellHeight) * _columns);
        if (FirstVisible != firstVisible || VisibleEnd != visibleEnd || !ReferenceEquals(entries, _measuredEntries))
        {
            FirstVisible = firstVisible;
            VisibleEnd = visibleEnd;
            _measuredEntries = entries;
            VisibleRangeChanged?.Invoke();
        }
        _first = Math.Max(0, FirstVisible - _columns);
        _end = Math.Min(count, VisibleEnd + _columns);

        // 同一位置始终落在同一个槽位，滚动一行只需改绑进入视口附近的那一行。
        var children = InternalChildren;
        while (children.Count < _end - _first)
        {
            children.Add(new ContentPresenter { ContentTemplate = ((ItemsControl)TemplatedParent).ItemTemplate });
        }
        for (var i = _first; i < _first + children.Count; i++)
        {
            var tile = (ContentPresenter)children[i % children.Count];
            if (i >= _end)
            {
                if (tile.Visibility != Visibility.Collapsed)
                {
                    tile.Visibility = Visibility.Collapsed;
                    tile.Content = null;
                }
                continue;
            }
            if (!ReferenceEquals(tile.Content, entries[i])) tile.Content = entries[i];
            if (tile.Visibility != Visibility.Visible) tile.Visibility = Visibility.Visible;
            tile.Measure(new Size(CellWidth, CellHeight));
        }
        return new Size(Math.Min(count, _columns) * CellWidth, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (var index = _first; index < _end; index++)
        {
            var tile = InternalChildren[index % InternalChildren.Count];
            tile.Arrange(new Rect(index % _columns * CellWidth, index / _columns * CellHeight, CellWidth, CellHeight));
        }
        return finalSize;
    }
}
