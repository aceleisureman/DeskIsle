using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using ImageSource = System.Windows.Media.ImageSource;

namespace DesktopOrganizer.Views;

/// <summary>工作目录卡片里的一项：显示名 + 真实路径 + 资源管理器里的真实图标。</summary>
public sealed class DockFolder : System.ComponentModel.INotifyPropertyChanged
{
    private ImageSource? _icon;

    public DockFolder(string name, string path)
    {
        Name = name;
        Path = path;
    }

    public string Name { get; }
    public string Path { get; }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>真实图标（含自定义图标）；未就绪或取不到时为 null，界面回落到线条图标。</summary>
    public ImageSource? Icon
    {
        get => _icon;
        internal set
        {
            if (ReferenceEquals(_icon, value)) return;
            _icon = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Icon)));
        }
    }

    /// <summary>Home 目录用 ~ 缩短显示，其余保留原路径便于辨认盘符。</summary>
    public string DisplayPath
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return !string.IsNullOrEmpty(home) && Path.StartsWith(home + "\\", StringComparison.OrdinalIgnoreCase)
                ? "~" + Path[home.Length..]
                : Path;
        }
    }
}

public partial class RunningDockWindow
{
    // 悬停打开前留一点延迟，避免鼠标扫过 Dock 时连续弹窗；关闭延迟略长，
    // 让指针从按钮移进卡片的过程中不会闪断。
    private static readonly TimeSpan OpenDelay = TimeSpan.FromMilliseconds(180);
    // 关闭延迟放宽到 600ms：指针从按钮移到卡片、或点击瞬间轻微抖动时不会把卡片关掉。
    private static readonly TimeSpan CloseDelay = TimeSpan.FromMilliseconds(600);
    // 单层最多列出的条目数，避免超大目录把卡片撑爆。
    private const int MaxEntriesPerLevel = 200;
    private const int FolderCacheLifetimeMs = 30_000;
    private const int MaxCachedFolders = 24;
    private const int ErrorFileNotFound = 2;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidName = 123;
    private const int ErrorBadNetName = 67;
    private const int ErrorNotReady = 21;
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const int FindFirstExLargeFetch = 2;

    private sealed record FolderCacheEntry(IReadOnlyList<DockFolder> Entries, long LoadedAt);
    // 只在 UI 线程访问；缓存保留条目对象和已完成的图标，打开与切换时可立即复用。
    private readonly Dictionary<string, FolderCacheEntry> _folderCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folderLoads = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherOperation? _pendingFolderSwitch;
    private bool _updatingRoots;

    private DispatcherTimer? _folderTimer;
    private bool _closeFolderOnTimer;
    // 左栏当前选中的一级目录；null 表示还没选中任何一项。
    private DockFolder? _selectedRoot;
    // 每条路径只有一个在途扫描，返回时只允许当前标签更新卡片。
    private string? _visibleFolderPath;

    /// <summary>由 App 注入的一级目录来源。</summary>
    internal Func<IReadOnlyList<DockFolder>>? FolderProvider { get; set; }

    /// <summary>请求在资源管理器中打开某个目录。</summary>
    internal event Action<string>? FolderOpenRequested;

    private bool IsFoldersFlyoutOpen => FoldersFlyout.IsOpen;

    private void InitializeFoldersFlyout()
    {
        FoldersButton.MouseEnter += (_, _) => QueueFoldersFlyout(open: true);
        FoldersButton.MouseLeave += (_, _) => QueueFoldersFlyout(open: false);
        FoldersFlyout.MouseEnter += (_, _) => QueueFoldersFlyout(open: true);
        FoldersFlyout.MouseLeave += (_, _) => QueueFoldersFlyout(open: false);

        // 保底：Popup 是独立窗口，某些环境下 Button.Click 会被吞掉。
        // 在卡片级再监听一次抬起事件，命中哪个磁贴就打开哪个，保证点击一定生效。
        CardRoot.PreviewMouseLeftButtonUp += OnCardPreviewClick;
        // 一级胶囊：按下即显式改选中项。不依赖 ListBox 内部的选择逻辑，
        // 避免 Popup 里焦点行为异常时“点了标签但二级不刷新”。
        RootList.PreviewMouseLeftButtonDown += OnRootPressed;
        IsVisibleChanged += (_, _) => { if (!IsVisible) CloseFoldersFlyout(); };

        // 键盘用户：按钮获得焦点或用键盘激活时同样能打开。
        FoldersButton.GotKeyboardFocus += (_, _) => QueueFoldersFlyout(open: true);
        FoldersButton.LostKeyboardFocus += (_, _) =>
        {
            if (!FoldersFlyout.IsMouseOver) QueueFoldersFlyout(open: false);
        };
        KeyDown += (_, e) =>
        {
            if (!IsFoldersFlyoutOpen) return;
            switch (e.Key)
            {
                case Key.Escape:
                    CloseFoldersFlyout();
                    e.Handled = true;
                    break;
                case Key.Enter:
                    // 回车打开左栏选中的一级目录。
                    if (_selectedRoot is { } root) OpenFolder(root.Path);
                    e.Handled = true;
                    break;
            }
        };
    }

    /// <summary>
    /// 卡片级的点击兜底：从命中元素向上找是否有磁贴按钮或一级列表项。
    /// 这样即使 Popup 内部按钮的 Click 没有触发，点击依然能落到正确目标。
    /// </summary>
    private void OnCardPreviewClick(object sender, MouseButtonEventArgs e)
    {
        // 已经由按钮自身处理过就不再重复（避免打开两次）。
        if (e.Handled) return;
        var source = e.OriginalSource as DependencyObject;
        if (source is null) return;
        // 一级胶囊里的点击只切换下方网格，不打开目录——必须最先排除。
        if (IsInsideRootList(source)) return;
        var element = source;
        while (element is not null)
        {
            if (element is FrameworkElement { DataContext: DockFolder folder })
            {
                OpenVisibleSubfolder(folder);
                e.Handled = true;
                return;
            }
            element = VisualTreeHelper.GetParent(element);
        }
    }

    /// <summary>命中元素是否位于一级胶囊列表内。</summary>
    private bool IsInsideRootList(DependencyObject source)
    {
        var element = source;
        while (element is not null)
        {
            if (ReferenceEquals(element, RootList) || element is ListBoxItem) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    /// <summary>一级胶囊按下：直接改选中项，保证二级网格必定刷新。</summary>
    private void OnRootPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(RootList, source) is not ListBoxItem item) return;
        if (item.DataContext is not DockFolder folder) return;
        if (ReferenceEquals(_selectedRoot, folder)) return;
        // 改选中项后由 SelectionChanged 统一加载二级目录，避免重复加载两次。
        RootList.SelectedItem = folder;
        e.Handled = true;
    }

    /// <summary>点击右栏空白处（不是磁贴）时，打开左栏选中的一级目录。</summary>
    private void OnSecondPaneClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        if (_selectedRoot is { } root) OpenFolder(root.Path);
        e.Handled = true;
    }

    /// <summary>打开目录：优先走外部订阅（App 可统一处理），没有订阅时自己启动资源管理器。</summary>
    private void OpenFolder(string path)
    {
        CloseFoldersFlyout();
        if (FolderOpenRequested is { } handler)
        {
            handler(path);
            return;
        }
        try
        {
            if (Directory.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"打开目录失败：{ex.Message}");
        }
    }

    /// <summary>用一次性的短定时器合并连续的进出事件。</summary>
    private void QueueFoldersFlyout(bool open)
    {
        if (_closed) return;
        _closeFolderOnTimer = !open;
        _folderTimer ??= new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _folderTimer.Stop();
        _folderTimer.Interval = open ? OpenDelay : CloseDelay;
        _folderTimer.Tick -= OnFolderTimerTick;
        _folderTimer.Tick += OnFolderTimerTick;
        _folderTimer.Start();
    }

    private void OnFolderTimerTick(object? sender, EventArgs e)
    {
        _folderTimer?.Stop();
        if (_closed) return;
        if (_closeFolderOnTimer)
        {
            // 指针已移进卡片时不要关闭。
            if (!FoldersFlyout.IsMouseOver && !FoldersButton.IsMouseOver) CloseFoldersFlyout();
            return;
        }
        OpenFoldersFlyout();
    }

    private void OpenFoldersFlyout()
    {
        if (_closed || FoldersFlyout.IsOpen) return;
        var roots = RootFolders();
        // 重新打开时保留上次的选择，没有就选第一个。
        _selectedRoot = roots.FirstOrDefault(root => root.Path == _selectedRoot?.Path) ?? roots.FirstOrDefault();
        // 统一在下方加载一次，避免 ItemsSource / SelectedItem 同时触发重复扫描。
        _updatingRoots = true;
        try
        {
            RootList.ItemsSource = roots;
            RootList.SelectedItem = _selectedRoot;
        }
        finally
        {
            _updatingRoots = false;
        }
        FolderCount.Text = roots.Count == 0 ? "没有工作目录" : $"{roots.Count} 个目录";
        LoadSecondLevel();
        FoldersFlyout.IsOpen = true;
        _ = PreloadOtherRootsAsync(roots);
    }

    private void CloseFoldersFlyout()
    {
        _folderTimer?.Stop();
        _pendingFolderSwitch?.Abort();
        _pendingFolderSwitch = null;
        CancelFolderIcons();
        _visibleFolderPath = null;
        if (FoldersFlyout.IsOpen) FoldersFlyout.IsOpen = false;
    }

    /// <summary>切换一级目录时优先显示缓存，再按需异步读取子目录。</summary>
    private void OnRootSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingRoots || _closed || !FoldersFlyout.IsOpen) return;
        if (RootList.SelectedItem is not DockFolder root) return;
        _selectedRoot = root;
        // 先让 WPF 画出选中状态。连续选择共用一次调度，执行时只取最后的标签。
        _visibleFolderPath = null;
        CancelFolderIcons();
        _pendingFolderSwitch ??= Dispatcher.InvokeAsync(() =>
        {
            _pendingFolderSwitch = null;
            if (_closed || !FoldersFlyout.IsOpen) return;
            if (FolderScroll.VerticalOffset > 0) FolderScroll.ScrollToTop();
            LoadSecondLevel();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 目录缓存有效时直接显示；过期时保留已有内容，并合并同一路径的后台扫描。
    /// </summary>
    private void LoadSecondLevel()
    {
        _visibleFolderPath = _selectedRoot is null ? null : Path.TrimEndingDirectorySeparator(_selectedRoot.Path);
        if (_visibleFolderPath is not { } path)
        {
            ApplySecondLevel(Array.Empty<DockFolder>());
            return;
        }

        if (_folderCache.TryGetValue(path, out var cached))
        {
            ApplySecondLevel(cached.Entries);
            if (Environment.TickCount64 - cached.LoadedAt < FolderCacheLifetimeMs) return;
        }
        else
        {
            FolderItems.Visibility = Visibility.Collapsed;
            FolderItems.ItemsSource = null;
            FolderEmpty.Text = "正在加载目录…";
            FolderEmpty.Visibility = Visibility.Visible;
            UpdateFolderCaption("加载中…");
        }

        _ = ReadFolderAsync(path);
    }

    // 预读过程中点击同一路径时，正在进行的扫描会直接把结果交给当前标签。
    private async Task ReadFolderAsync(string path)
    {
        if (!_folderLoads.Add(path)) return;
        try
        {
            _folderCache.TryGetValue(path, out var previous);
            var entries = await Task.Run(() => SubDirectories(path, previous?.Entries));
            if (_closed) return;
            StoreFolderCache(path, entries);
            if (StringComparer.OrdinalIgnoreCase.Equals(path, _visibleFolderPath)
                && !ReferenceEquals(FolderItems.ItemsSource, entries)) ApplySecondLevel(entries);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"读取工作目录失败：{path}：{ex.Message}");
            if (!_closed && StringComparer.OrdinalIgnoreCase.Equals(path, _visibleFolderPath))
            {
                // 只说“无法读取”等于没说：用户既不知道是这个目录没了，还是没权限。
                // 按错误码给出能指导下一步的文案。
                var reason = DescribeFolderError(ex);
                if (FolderItems.ItemsSource is null) FolderEmpty.Text = reason;
                UpdateFolderCaption(FolderItems.ItemsSource is null ? "读取失败" : "刷新失败，显示缓存");
            }
        }
        finally
        {
            _folderLoads.Remove(path);
        }
    }

    /// <summary>把读取失败翻译成用户能行动的说明；错误码取自 <see cref="Win32Exception.NativeErrorCode"/>。</summary>
    private static string DescribeFolderError(Exception ex)
    {
        if (ex is Win32Exception win32)
        {
            return win32.NativeErrorCode switch
            {
                ErrorFileNotFound or ErrorPathNotFound => "目录不存在或已被移动",
                ErrorAccessDenied => "没有访问该目录的权限",
                ErrorInvalidName or ErrorBadNetName => "目录路径无效",
                ErrorNotReady => "该磁盘当前不可用（可能是移动硬盘或网络盘未连接）",
                _ => $"无法读取此目录（错误码 {win32.NativeErrorCode}）",
            };
        }

        return ex switch
        {
            UnauthorizedAccessException => "没有访问该目录的权限",
            DirectoryNotFoundException => "目录不存在或已被移动",
            IOException => $"读取目录时出错：{ex.Message}",
            _ => "无法读取此目录",
        };
    }

    private void ApplySecondLevel(IReadOnlyList<DockFolder> entries)
    {
        // 面板只改绑可见范围内发生变化的内容。后台刷新保留当前滚动位置。
        if (!ReferenceEquals(FolderItems.ItemsSource, entries)) FolderItems.ItemsSource = entries;
        var empty = entries.Count == 0;
        if (empty) CancelFolderIcons();
        else QueueVisibleFolderIcons();
        FolderItems.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        FolderEmpty.Text = "这个目录下没有子目录";
        FolderEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        UpdateFolderCaption(empty ? "空" : $"{entries.Count} 个");
    }

    private void UpdateFolderCaption(string count)
    {
        var rootName = _selectedRoot?.Name ?? "未选择目录";
        SecondLevelCaption.Text = _selectedRoot is null ? rootName : $"{rootName} 的子目录";
        SecondLevelCount.Text = count;
        // 底部入口固定为“在资源管理器中打开当前一级目录”。
        FolderFooterText.Text = "在资源管理器中打开";
    }

    private IReadOnlyList<DockFolder> RootFolders() => FolderProvider?.Invoke() ?? Array.Empty<DockFolder>();

    /// <summary>一次只预读一个标签。用户点击时直接读取，不必等待此前的预读队列。</summary>
    private async Task PreloadOtherRootsAsync(IReadOnlyList<DockFolder> roots)
    {
        foreach (var root in roots.Take(MaxCachedFolders))
        {
            if (_closed || !FoldersFlyout.IsOpen || !ReferenceEquals(RootList.ItemsSource, roots)) return;
            var path = Path.TrimEndingDirectorySeparator(root.Path);
            if (StringComparer.OrdinalIgnoreCase.Equals(path, _visibleFolderPath) || _folderLoads.Contains(path)) continue;
            // 网络共享仅在用户选中时访问，避免离线共享拖延后续本地标签的预热。
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            if (_folderCache.TryGetValue(path, out var cached)
                && Environment.TickCount64 - cached.LoadedAt < FolderCacheLifetimeMs) continue;
            await ReadFolderAsync(path);
        }
    }

    private void StoreFolderCache(string path, IReadOnlyList<DockFolder> entries)
    {
        _folderCache[path] = new FolderCacheEntry(entries, Environment.TickCount64);
        if (_folderCache.Count > MaxCachedFolders)
        {
            var oldest = _folderCache.OrderBy(item => item.Value.LoadedAt).First().Key;
            _folderCache.Remove(oldest);
        }
    }

    /// <summary>
    /// 通过 FindFirstFileEx 一次取得目录名、属性和修改时间，按修改时间倒序（最近动过的排前面），
    /// 避免逐个查询元数据。读取失败交由加载入口处理，保留已有缓存并显示必要的状态。
    /// </summary>
    private static IReadOnlyList<DockFolder> SubDirectories(string path, IReadOnlyList<DockFolder>? previous)
    {
        // 后台只读旧快照中的不可变路径，不访问 UI 线程上的图标或绑定。
        var byPath = previous?.ToDictionary(folder => folder.Path, StringComparer.Ordinal);
        var found = new List<(DockFolder Folder, DateTime Modified)>();
        var pattern = System.IO.Path.Combine(path, "*");
        var handle = FindFirstFileEx(pattern, FindExInfoBasic, out var data, FindExSearchNameMatch,
            IntPtr.Zero, FindFirstExLargeFetch);
        if (handle.IsInvalid && Marshal.GetLastWin32Error() == ErrorInvalidParameter)
        {
            handle.Dispose();
            handle = FindFirstFileEx(pattern, FindExInfoBasic, out data, FindExSearchNameMatch, IntPtr.Zero, 0);
        }
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == ErrorFileNotFound) return Array.Empty<DockFolder>();
            throw new Win32Exception(error);
        }

        using (handle)
        {
            do
            {
                var attributes = (FileAttributes)data.Attributes;
                if ((attributes & FileAttributes.Directory) != 0
                    && (attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0
                    && data.FileName is { Length: > 0 } name && name is not "." and not "..")
                {
                    var childPath = System.IO.Path.Combine(path, name);
                    var timestamp = ((long)data.LastWriteTime.High << 32) | data.LastWriteTime.Low;
                    var modified = DateTime.FromFileTimeUtc(timestamp);
                    var folder = byPath is not null && byPath.TryGetValue(childPath, out var existing)
                        ? existing : new DockFolder(name, childPath);
                    found.Add((folder, modified));
                    if (found.Count >= MaxEntriesPerLevel * 2) break;
                }
            }
            while (FindNextFile(handle, out data));

            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNoMoreFiles && found.Count < MaxEntriesPerLevel * 2)
                throw new Win32Exception(error);
        }
        var entries = found
            .OrderByDescending(item => item.Modified)
            .ThenBy(item => item.Folder.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxEntriesPerLevel)
            .Select(item => item.Folder)
            .ToArray();
        return previous is not null && entries.SequenceEqual(previous) ? previous : entries;
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFindHandle FindFirstFileEx(string fileName, int infoLevel, out Win32FindData findData,
        int searchOperation, IntPtr searchFilter, int additionalFlags);

    [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFile(SafeFindHandle findHandle, out Win32FindData findData);

    [DllImport("kernel32.dll", EntryPoint = "FindClose", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findHandle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
    {
        public uint Attributes;
        public Win32FileTime CreationTime;
        public Win32FileTime LastAccessTime;
        public Win32FileTime LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string? AlternateFileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileTime
    {
        public uint Low;
        public uint High;
    }

    private sealed class SafeFindHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeFindHandle() : base(true) { }
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    /// <summary>点击右栏的二级目录：直接在资源管理器中打开。</summary>
    private void OnFolderOpen(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DockFolder folder })
            OpenVisibleSubfolder(folder);
    }

    private void OpenVisibleSubfolder(DockFolder folder)
    {
        // 高亮已切换但下一帧尚未换完内容时，旧按钮不能打开上一个目录。
        if (_pendingFolderSwitch is null && FoldersFlyout.IsOpen &&
            FolderItems.ItemsSource is IReadOnlyList<DockFolder> entries && entries.Contains(folder))
            OpenFolder(folder.Path);
    }

    private void OnFoldersClick(object sender, RoutedEventArgs e)
    {
        // 点击只负责展开/收起卡片，不跳转主窗口——一级目录在卡片内切换即可。
        if (FoldersFlyout.IsOpen) CloseFoldersFlyout();
        else OpenFoldersFlyout();
    }

    private void OnFoldersPageClick(object sender, RoutedEventArgs e)
    {
        // 底部入口：在资源管理器中打开当前一级目录。
        if (_selectedRoot is { } root) OpenFolder(root.Path);
        else CloseFoldersFlyout();
    }
}
