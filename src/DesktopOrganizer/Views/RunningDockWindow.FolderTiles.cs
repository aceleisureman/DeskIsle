using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public partial class RunningDockWindow
{
    // 队列和在途集合仅由 UI 线程访问。不要给每个磁贴都创建一个等待并发名额的任务。
    private const int MaxFolderIconLoads = 2;
    private readonly Dictionary<string, DockFolder> _visibleIconTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingFolderIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _pendingFolderIcons = new();
    private DispatcherOperation? _folderIconUpdate;
    private DockFolderPanel? _folderViewport;

    private void OnFolderViewportLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DockFolderPanel panel) return;
        _folderViewport = panel;
        panel.VisibleRangeChanged += QueueVisibleFolderIcons;
        QueueVisibleFolderIcons();
    }

    private void OnFolderViewportUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DockFolderPanel panel) return;
        panel.VisibleRangeChanged -= QueueVisibleFolderIcons;
        if (!ReferenceEquals(panel, _folderViewport)) return;
        _folderViewport = null;
        CancelFolderIcons();
    }

    private void CancelFolderIcons()
    {
        _folderIconUpdate?.Abort();
        _folderIconUpdate = null;
        _pendingFolderIcons.Clear();
        _visibleIconTargets.Clear();
    }

    private void QueueVisibleFolderIcons()
    {
        if (_closed || _visibleFolderPath is null || _folderIconUpdate is not null) return;
        // 合并滚动、绑定和初次布局通知，等面板算出最终可见范围再排队。
        _folderIconUpdate = Dispatcher.InvokeAsync(UpdateVisibleFolderIcons, DispatcherPriority.Background);
    }

    private void UpdateVisibleFolderIcons()
    {
        _folderIconUpdate = null;
        _visibleIconTargets.Clear();
        _pendingFolderIcons.Clear();
        if (_closed || !FoldersFlyout.IsOpen || _folderViewport is not { IsVisible: true } panel ||
            panel.Entries is not { } entries || !ReferenceEquals(entries, FolderItems.ItemsSource)) return;

        for (var i = panel.FirstVisible; i < Math.Min(entries.Count, panel.VisibleEnd); i++)
        {
            var folder = entries[i];
            // 目录快照可长期复用，图标仍按 ShellFolderIcons 的过期时间重新读取。
            // 过期时保留已有图标，新图标返回后再替换，避免闪回占位图。
            if (ShellFolderIcons.TryGetCached(folder.Path, out var cached))
                folder.Icon = cached;
            else if (_visibleIconTargets.TryAdd(folder.Path, folder) && !_loadingFolderIcons.Contains(folder.Path))
                _pendingFolderIcons.Enqueue(folder.Path);
        }
        StartFolderIconLoads();
    }

    private void StartFolderIconLoads()
    {
        while (_folderIconUpdate is null && _loadingFolderIcons.Count < MaxFolderIconLoads &&
               _pendingFolderIcons.TryDequeue(out var path))
        {
            if (_loadingFolderIcons.Add(path)) _ = LoadFolderIconAsync(path);
        }
    }

    private async Task LoadFolderIconAsync(string path)
    {
        ImageSource? icon = null;
        try { icon = await Task.Run(() => ShellFolderIcons.ForPath(path)).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"读取目录图标失败：{path}：{ex.Message}"); }

        // Shell 调用开始后不能强行中断。切走后只留系统缓存，切回来时复用同一路径的在途结果。
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _loadingFolderIcons.Remove(path);
            if (_closed || !FoldersFlyout.IsOpen || _folderIconUpdate is not null) return;
            if (icon is not null && _visibleIconTargets.Remove(path, out var folder)) folder.Icon = icon;
            StartFolderIconLoads();
        }));
    }
}
