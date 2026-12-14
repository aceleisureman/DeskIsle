using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace DesktopOrganizer.Views;

public partial class ClipboardHistoryWindow : Window
{
    private const double DefaultWidth = 448;
    private const double DefaultHeight = 600;

    private readonly ClipboardHistoryService _service;
    private readonly ObservableCollection<ClipboardEntry> _filtered = new();
    private readonly DispatcherTimer _toastTimer;
    private PanelPalette? _palette;
    private double _backgroundOpacity = 1.0;
    private bool _closed;
    private int _showVersion;

    internal ClipboardHistoryWindow(ClipboardHistoryService service)
    {
        _service = service;
        InitializeComponent();

        HistoryList.ItemsSource = _filtered;

        _toastTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(550),
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
            Dismiss();
        };

        _service.HistoryChanged += OnHistoryChanged;
        _service.PausedChanged += UpdatePauseBadge;
        UpdatePauseBadge(_service.IsPaused);

        Deactivated += (_, _) => DismissWhenInactive();
        Closed += (_, _) =>
        {
            _closed = true;
            _toastTimer.Stop();
            _service.HistoryChanged -= OnHistoryChanged;
            _service.PausedChanged -= UpdatePauseBadge;
        };
    }

    internal void SetHotKeyLabel(string? comboText)
    {
        if (string.IsNullOrWhiteSpace(comboText))
        {
            HotKeyBadge.Visibility = Visibility.Collapsed;
            return;
        }
        HotKeyBadgeText.Text = comboText;
        HotKeyBadge.Visibility = Visibility.Visible;
    }

    internal void ShowWindow()
    {
        if (_closed) return;
        ++_showVersion;
        _toastTimer.Stop();
        ToastBanner.Visibility = Visibility.Collapsed;
        SearchBox.Text = string.Empty;
        _service.RefreshRelativeTimes();
        RebuildFiltered();

        Opacity = 0;
        Show();
        PositionOnCurrentMonitor();
        Opacity = 1;
        Activate();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);

        if (_filtered.Count > 0)
        {
            HistoryList.SelectedIndex = 0;
            HistoryList.ScrollIntoView(_filtered[0]);
        }

        Surface.RenderTransform.BeginAnimation(TranslateTransform.YProperty, null);
        if (SystemParameters.ClientAreaAnimation)
        {
            Surface.RenderTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(130))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop,
                });
        }
    }

    internal void Dismiss()
    {
        if (_closed || !IsVisible) return;
        ++_showVersion;
        _toastTimer.Stop();
        ToastBanner.Visibility = Visibility.Collapsed;
        Hide();
    }

    internal void ApplyPalette(PanelPalette palette, double backgroundOpacity = 1.0)
    {
        _palette = palette;
        _backgroundOpacity = Math.Clamp(backgroundOpacity, 0.3, 1.0);
        ThemeApplier.Apply(this, palette, _backgroundOpacity);
        ApplyReadableSurface();
    }

    internal void SetBackgroundOpacity(double opacity)
    {
        _backgroundOpacity = Math.Clamp(opacity, 0.3, 1.0);
        ThemeApplier.ApplyBackgroundOpacity(this, _backgroundOpacity);
        ApplyReadableSurface();
    }

    private void ApplyReadableSurface()
    {
        if (_palette is null) return;
        var surface = new SolidColorBrush(_palette.Surface) { Opacity = 0.88 + 0.12 * _backgroundOpacity };
        surface.Freeze();
        Resources["BrushBg"] = surface;
    }

    private void DismissWhenInactive()
    {
        if (_closed || !IsVisible) return;
        var version = _showVersion;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_closed && version == _showVersion && IsVisible && !IsActive)
                Dismiss();
        }));
    }

    private void PositionOnCurrentMonitor()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        var monitor = NativeMethods.GetCursorPos(out var cursor)
            ? NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return;

        var scale = NativeMethods.GetWindowScale(hwnd);
        if (scale <= 0) scale = 1.0;

        var workLeft = info.rcWork.Left / scale;
        var workTop = info.rcWork.Top / scale;
        var workWidth = (info.rcWork.Right - info.rcWork.Left) / scale;
        var workHeight = (info.rcWork.Bottom - info.rcWork.Top) / scale;

        Width = Math.Min(DefaultWidth, Math.Max(360, workWidth - 24));
        Height = Math.Min(DefaultHeight, Math.Max(380, workHeight - 36));
        Left = Math.Round(workLeft + (workWidth - Width) / 2);
        Top = Math.Round(workTop + (workHeight - Height) * 0.42);
    }

    private void OnHistoryChanged()
    {
        if (_closed || !IsVisible) return;
        RebuildFiltered();
    }

    private void RebuildFiltered()
    {
        var query = SearchBox.Text.Trim();
        var selected = HistoryList.SelectedItem as ClipboardEntry;

        _filtered.Clear();
        foreach (var entry in _service.Entries)
        {
            if (!MatchesActiveFilter(entry)) continue;
            if (!entry.MatchesQuery(query)) continue;
            _filtered.Add(entry);
        }

        CountLabel.Text = _filtered.Count > 0 ? $"{_filtered.Count} 条" : string.Empty;

        var empty = _filtered.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            if (!string.IsNullOrEmpty(query))
            {
                EmptyTitle.Text = "未找到匹配记录";
                EmptySubtitle.Text = "尝试换个关键词或切换上方分类筛选";
            }
            else if (FilterPinned.IsChecked == true)
            {
                EmptyTitle.Text = "还没有收藏的记录";
                EmptySubtitle.Text = "点击任意记录右上角的图钉即可置顶收藏";
            }
            else
            {
                EmptyTitle.Text = "暂无剪贴板记录";
                EmptySubtitle.Text = "复制文字、截图或表情包后会自动出现在这里";
            }
            return;
        }

        if (selected is not null && _filtered.Contains(selected))
            HistoryList.SelectedItem = selected;
        else
            HistoryList.SelectedIndex = 0;
    }

    private bool MatchesActiveFilter(ClipboardEntry entry)
    {
        if (FilterText.IsChecked == true) return entry.Kind == ClipboardEntryKind.Text;
        if (FilterImage.IsChecked == true) return entry.Kind == ClipboardEntryKind.Image;
        if (FilterEmoji.IsChecked == true) return entry.Kind == ClipboardEntryKind.Emoji;
        if (FilterPinned.IsChecked == true) return entry.Pinned;
        return true;
    }

    private void CopyAndDismiss(ClipboardEntry entry)
    {
        if (!_service.CopyToClipboard(entry))
        {
            ToastText.Text = "剪贴板正忙，请重试";
            ToastBanner.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(900);
            _toastTimer.Start();
            return;
        }

        ToastText.Text = entry.Kind switch
        {
            ClipboardEntryKind.Image => "已复制图片",
            ClipboardEntryKind.Emoji => "已复制表情",
            ClipboardEntryKind.Files => "已复制文件",
            _ => "已复制到剪贴板",
        };
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(360);
        _toastTimer.Start();
    }

    private void OnEntryClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<System.Windows.Controls.Button>(source) is not null)
            return;
        if (e.OriginalSource is DependencyObject src
            && FindAncestor<ListBoxItem>(src)?.DataContext is ClipboardEntry entry)
        {
            CopyAndDismiss(entry);
        }
    }

    private void OnPinEntryClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipboardEntry entry })
        {
            _service.TogglePin(entry);
            RebuildFiltered();
        }
    }

    private void OnDeleteEntryClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipboardEntry entry })
        {
            _service.Remove(entry);
            RebuildFiltered();
        }
    }

    private void OnTogglePauseClick(object sender, RoutedEventArgs e) =>
        _service.IsPaused = !_service.IsPaused;

    private void UpdatePauseBadge(bool paused)
    {
        PauseButtonText.Text = paused ? "已暂停" : "记录中";
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _service.ClearUnpinned();
        RebuildFiltered();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        RebuildFiltered();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RebuildFiltered();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Clear();
                return;
            }
            Dismiss();
            return;
        }

        if (e.Key == Key.Down && _filtered.Count > 0)
        {
            e.Handled = true;
            var next = Math.Min(_filtered.Count - 1, Math.Max(0, HistoryList.SelectedIndex + 1));
            HistoryList.SelectedIndex = next;
            HistoryList.ScrollIntoView(_filtered[next]);
            return;
        }

        if (e.Key == Key.Up && _filtered.Count > 0)
        {
            e.Handled = true;
            var prev = Math.Max(0, HistoryList.SelectedIndex - 1);
            HistoryList.SelectedIndex = prev;
            HistoryList.ScrollIntoView(_filtered[prev]);
            return;
        }

        if (e.Key == Key.Enter && HistoryList.SelectedItem is ClipboardEntry selected)
        {
            e.Handled = true;
            CopyAndDismiss(selected);
            return;
        }

        if (e.Key == Key.Delete && string.IsNullOrEmpty(SearchBox.Text) && HistoryList.SelectedItem is ClipboardEntry victim)
        {
            e.Handled = true;
            _service.Remove(victim);
            RebuildFiltered();
            return;
        }

        // Ctrl+1..9 快速复制列表前 9 条
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is >= Key.D1 and <= Key.D9)
        {
            var index = e.Key - Key.D1;
            if (index >= 0 && index < _filtered.Count)
            {
                e.Handled = true;
                CopyAndDismiss(_filtered[index]);
            }
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
