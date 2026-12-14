using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Core;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.ViewModels;

/// <summary>面板视图模型 — 右侧栏切换 + 左侧动态内容。</summary>
internal sealed partial class ShellPanelViewModel : INotifyPropertyChanged
{
    private readonly PanelDataService _dataService;
    private readonly DispatcherTimer _searchTimer;
    private int _directoryColumns = 1;
    private int _appColumns = 1;
    private bool _appsFilterDirty = true;
    private string? _appliedAppsQuery;

    private IReadOnlyList<DirectoryEntryGroup> _directoryRows = Array.Empty<DirectoryEntryGroup>();
    public IReadOnlyList<DirectoryEntryGroup> DirectoryRows
    {
        get => _directoryRows;
        private set => SetField(ref _directoryRows, value);
    }

    private IReadOnlyList<AppGroup> _appRows = Array.Empty<AppGroup>();
    public IReadOnlyList<AppGroup> AppRows
    {
        get => _appRows;
        private set => SetField(ref _appRows, value);
    }

    // ═══ 右侧栏 ═══
    public ObservableCollection<UserDirectory> BuiltinDirectories { get; } = new();
    public ObservableCollection<UserDirectory> CustomDirectories => _dataService.UserDirectories;

    // ═══ 当前激活 ═══
    private UserDirectory? _activeDirectory;
    public UserDirectory? ActiveDirectory
    {
        get => _activeDirectory;
        set
        {
            if (!SetField(ref _activeDirectory, value)) return;
            OnActiveChanged();
            OnPropertyChanged(nameof(IsWorkDirectoryView));
            OnPropertyChanged(nameof(EmptyStateText));
        }
    }

    /// <summary>当前视图类型。</summary>
    private ActiveViewType _currentView = ActiveViewType.Directory;
    public ActiveViewType CurrentView
    {
        get => _currentView;
        private set
        {
            if (SetField(ref _currentView, value))
            {
                OnPropertyChanged(nameof(IsDirectoryView));
                OnPropertyChanged(nameof(IsWorkDirectoryView));
                OnPropertyChanged(nameof(IsAppsView));
                OnPropertyChanged(nameof(IsFrequentAppsView));
                OnPropertyChanged(nameof(IsQuickLaunchView));
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowLoading));
                OnPropertyChanged(nameof(EmptyStateText));
            }
        }
    }

    // 视图可见性（XAML 绑定）
    public bool IsDirectoryView => CurrentView == ActiveViewType.Directory;
    public bool IsWorkDirectoryView => IsDirectoryView && ActiveDirectory?.IsBuiltin != true;
    public bool IsAppsView => CurrentView == ActiveViewType.InstalledApps;
    public bool IsFrequentAppsView => CurrentView == ActiveViewType.FrequentApps;
    public bool IsQuickLaunchView => CurrentView == ActiveViewType.QuickLaunch;

    // ═══ 左侧内容 ═══
    public ObservableCollection<DirectoryEntry> CurrentEntries { get; private set; } = new();
    public ObservableCollection<DirectoryEntry> VisibleEntries { get; private set; } = new();
    public ObservableCollection<DirectoryEntryGroup> GroupedEntries { get; private set; } = new();
    public ObservableCollection<string> DirectoryLetters { get; private set; } = new();

    private bool _isLoadingEntries;
    public bool IsLoadingEntries
    {
        get => _isLoadingEntries;
        set => SetField(ref _isLoadingEntries, value);
    }

    private bool _entriesEmpty;
    public bool EntriesEmpty
    {
        get => _entriesEmpty;
        set => SetField(ref _entriesEmpty, value);
    }

    /// <summary>当前目录路径（用于标题栏显示）。</summary>
    private string _currentPath = string.Empty;
    public string CurrentPath
    {
        get => _currentPath;
        set => SetField(ref _currentPath, value);
    }

    private string _currentName = string.Empty;
    public string CurrentName
    {
        get => _currentName;
        set => SetField(ref _currentName, value);
    }

    // ═══ 搜索 ═══
    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetField(ref _searchText, value)) return;
            InvalidatePendingFilter();
            _searchTimer.Stop();
            if (string.IsNullOrWhiteSpace(value)) ApplySearchFilter();
            else _searchTimer.Start();
        }
    }

    private string _searchPlaceholder = "在当前目录中搜索…";
    public string SearchPlaceholder
    {
        get => _searchPlaceholder;
        set => SetField(ref _searchPlaceholder, value);
    }

    /// <summary>搜索框是否可见。</summary>
    private bool _isSearchVisible = true;
    public bool IsSearchVisible
    {
        get => _isSearchVisible;
        set => SetField(ref _isSearchVisible, value);
    }

    // ═══ 应用程序视图 ═══
    public ObservableCollection<InstalledApp> InstalledApps => _dataService.InstalledApps;
    public ObservableCollection<PinnedApp> PinnedApps => _dataService.PinnedApps;
    public ObservableCollection<RecentApp> RecentApps => _dataService.RecentApps;
    private IReadOnlyList<RecentApp> _filteredRecentApps = Array.Empty<RecentApp>();
    public IReadOnlyList<RecentApp> FilteredRecentApps
    {
        get => _filteredRecentApps;
        private set => SetField(ref _filteredRecentApps, value);
    }
    private const int RecentAppsPageSize = 24;
    private IReadOnlyList<RecentAppRow> _recentAppRows = Array.Empty<RecentAppRow>();
    public IReadOnlyList<RecentAppRow> RecentAppRows
    {
        get => _recentAppRows;
        private set => SetField(ref _recentAppRows, value);
    }

    public void LoadRecentRowIcons(RecentAppRow row) => _ = _dataService.EnsureRecentAppIconsAsync(row.Apps);

    public void LoadDirectoryRowIcons(DirectoryEntryGroup row, Func<bool> isCurrent)
    {
        // 可见行的 Loaded / DataContextChanged / IsVisibleChanged 都会走到这里，
        // 每次切换能触发八次以上。逐行提交会让图标读取在 gate 上排队（日志里 12 项拖了 130ms），
        // 这里按 30ms 窗口把同一轮请求合并成一次。
        foreach (var entry in row.Entries)
        {
            if (entry.Icon is null) _pendingIconEntries.Add(entry);
        }
        _directoryIconRequests++;
        ScheduleIconFlush();
    }

    private readonly HashSet<DirectoryEntry> _pendingIconEntries = new();
    private DispatcherTimer? _iconFlushTimer;

    private void ScheduleIconFlush()
    {
        if (_pendingIconEntries.Count == 0) return;
        _iconFlushTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(30) };
        _iconFlushTimer.Tick -= OnIconFlushTick;
        _iconFlushTimer.Tick += OnIconFlushTick;
        _iconFlushTimer.Stop();
        _iconFlushTimer.Start();
    }

    private void OnIconFlushTick(object? sender, EventArgs e)
    {
        _iconFlushTimer?.Stop();
        FlushPendingIcons();
    }

    /// <summary>把攒下的图标请求一次性交给数据层；切换目录时旧的批次直接作废。</summary>
    private void FlushPendingIcons()
    {
        if (_pendingIconEntries.Count == 0) return;
        var entries = _pendingIconEntries.ToArray();
        _pendingIconEntries.Clear();
        var generation = _iconGeneration;
        var stamp = PanelEventLog.Stamp();
        PanelEventLog.Event("icons.batch", 0, $"entries={entries.Length} requests={_directoryIconRequests}");
        _ = _dataService.EnsureDirectoryIconsAsync(entries,
            () => generation == _iconGeneration && _activeDirectory is not null).ContinueWith(_ =>
                PanelEventLog.Event("icons.batch.done", PanelEventLog.Elapsed(stamp), $"entries={entries.Length}"));
    }

    /// <summary>本轮切换里图标加载请求的累计次数，诊断用。</summary>
    internal int DirectoryIconRequests => _directoryIconRequests;

    /// <summary>重置图标请求计数（每次切换目录时调用）。</summary>
    internal void ResetIconRequestCounter()
    {
        if (_directoryIconRequests == 0) return;
        PanelEventLog.Mark("icons.requests", $"count={_directoryIconRequests} across switch");
        _directoryIconRequests = 0;
    }

    private int _directoryIconRequests;
    private int _iconGeneration;

    // ═══ UI 线程响应性探针 ═══
    // 页面的数据整理是后台做的，但“回不回来”取决于 UI 线程有没有空：
    // 日志里见过 publish 自身只花 0.003ms、却从发起到落地隔了 989ms 的情况。
    // 这个探针按 100ms 打点，只记录迟到超过 60ms 的间隔，直接指出界面被谁占住了。
    private DispatcherTimer? _responsivenessTimer;
    private long _responsivenessStamp;
    private bool _responsivenessEnabled = true;

    /// <summary>关掉响应性探针（例如批量截图时避免干扰）。</summary>
    internal bool ResponsivenessProbeEnabled
    {
        get => _responsivenessEnabled;
        set
        {
            _responsivenessEnabled = value;
            if (!value) _responsivenessTimer?.Stop();
            else if (_responsivenessTimer is not null) { _responsivenessStamp = PanelEventLog.Stamp(); _responsivenessTimer.Start(); }
        }
    }

    private void StartResponsivenessProbe()
    {
        if (!PanelEventLog.Enabled) return;
        _responsivenessTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _responsivenessTimer.Tick += (_, _) =>
        {
            if (!_responsivenessEnabled) return;
            var late = PanelEventLog.Elapsed(_responsivenessStamp);
            _responsivenessStamp = PanelEventLog.Stamp();
            if (late < 160) return; // 100ms 间隔 + 60ms 容忍
            PanelEventLog.Event("ui.stall", late, $"view={CurrentView} rows={DirectoryRows.Count} loading={IsLoadingEntries}");
        };
        _responsivenessStamp = PanelEventLog.Stamp();
        _responsivenessTimer.Start();
    }

    private void RebuildRecentAppRows()
    {
        if (IsFrequentAppsView) ApplySearchFilter();
    }
    private int _recentAppsVisibleLimit = int.MaxValue;
    private int _recentAppsMatchCount;
    private bool IsSearchingRecentApps => !string.IsNullOrWhiteSpace(_searchText);
    public bool HasMoreRecentApps => !IsSearchingRecentApps && FilteredRecentApps.Count < _recentAppsMatchCount;
    public bool CanCollapseRecentApps => !IsSearchingRecentApps
        && _recentAppsVisibleLimit > RecentAppsPageSize && _recentAppsMatchCount > RecentAppsPageSize;
    public bool ShowRecentAppsFooter => HasMoreRecentApps;
    public string RecentAppsCountLabel => IsSearchingRecentApps
        ? $"{_recentAppsMatchCount} 项匹配" : $"{_recentAppsMatchCount} 个应用";
    public string RecentAppsStatus => IsSearchingRecentApps ? $"找到 {_recentAppsMatchCount} 个匹配程序"
        : FilteredRecentApps.Count == _recentAppsMatchCount ? $"已显示全部 {_recentAppsMatchCount} 个程序"
        : $"已显示 {FilteredRecentApps.Count} 个，共 {_recentAppsMatchCount} 个程序";
    public string ShowMoreRecentAppsLabel => $"查看更多（{Math.Min(RecentAppsPageSize, Math.Max(0, _recentAppsMatchCount - FilteredRecentApps.Count))} 个）";
    public ICommand ShowMoreRecentAppsCommand { get; }
    public ICommand ShowAllRecentAppsCommand { get; }
    public ICommand CollapseRecentAppsCommand { get; }
    public string RecentAppsSourceStatus => _dataService.SystemUsageStatus;
    private int _recentAppColumns = 6;
    public int RecentAppColumns
    {
        get => _recentAppColumns;
        private set => SetField(ref _recentAppColumns, value);
    }
    public ObservableCollection<AppGroup> GroupedApps { get; private set; } = new();

    private ObservableCollection<InstalledApp> _filteredApps = new();
    public ObservableCollection<InstalledApp> FilteredApps
    {
        get => _filteredApps;
        set => SetField(ref _filteredApps, value);
    }

    // ═══ 应用程序视图：可见性控制 ═══
    private bool _hasPinnedApps;
    public bool HasPinnedApps
    {
        get => _hasPinnedApps;
        set => SetField(ref _hasPinnedApps, value);
    }

    private bool _hasRecentApps;
    public bool HasRecentApps
    {
        get => _hasRecentApps;
        set => SetField(ref _hasRecentApps, value);
    }

    // ═══ 空状态 / 加载中 ═══
    public bool ShowEmptyState => (IsDirectoryView || IsFrequentAppsView) && EntriesEmpty && !IsLoadingEntries;
    public bool ShowLoading => IsDirectoryView && IsLoadingEntries;

    private string? _directoryLoadError;
    public string? DirectoryLoadError
    {
        get => _directoryLoadError;
        private set => SetField(ref _directoryLoadError, value);
    }

    public string EmptyStateText => IsFrequentAppsView
        ? (string.IsNullOrWhiteSpace(SearchText) ? "暂无常用程序记录" : "没有匹配的常用程序")
        : IsWorkDirectoryView && ActiveDirectory is null
        ? "还没有工作目录，请点击左侧“添加工作目录”"
        : DirectoryLoadError is not null
        ? "目录暂时无法访问"
        : string.IsNullOrWhiteSpace(SearchText) ? "此目录为空" : "没有匹配的项目";

    // ═══ 快捷启动视图 ═══
    public ObservableCollection<ShortcutItem> QuickLaunchItems => _dataService.QuickLaunchItems;
    public ObservableCollection<ShortcutItem> FilteredQuickLaunchItems { get; private set; } = new();

    // ═══ 命令 ═══
    public ICommand SwitchDirectoryCommand { get; }
    public ICommand AddDirectoryCommand { get; }
    public ICommand RemoveDirectoryCommand { get; }
    public ICommand AddToQuickLaunchCommand { get; }
    public ICommand RemoveFromQuickLaunchCommand { get; }

    public ShellPanelViewModel(PanelDataService dataService)
    {
        _dataService = dataService;
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _searchTimer.Tick += (_, _) => ApplySearchFilter();
        StartResponsivenessProbe();

        SwitchDirectoryCommand = new RelayCommand<UserDirectory>(SwitchDirectory);
        ShowMoreRecentAppsCommand = new RelayCommand<object>(_ =>
        {
            _recentAppsVisibleLimit = (int)Math.Min((long)_recentAppsVisibleLimit + RecentAppsPageSize, int.MaxValue);
            ApplySearchFilter();
        }, _ => HasMoreRecentApps);
        ShowAllRecentAppsCommand = new RelayCommand<object>(_ =>
        {
            _recentAppsVisibleLimit = int.MaxValue;
            ApplySearchFilter();
        }, _ => HasMoreRecentApps);
        CollapseRecentAppsCommand = new RelayCommand<object>(_ =>
        {
            _recentAppsVisibleLimit = RecentAppsPageSize;
            ApplySearchFilter();
        }, _ => CanCollapseRecentApps);
        AddDirectoryCommand = new RelayCommand<object>(_ => RequestAddDirectory?.Invoke());
        RemoveDirectoryCommand = new RelayCommand<UserDirectory>(RemoveDirectory);
        AddToQuickLaunchCommand = new RelayCommand<ShortcutItem>(AddToQuickLaunch);
        RemoveFromQuickLaunchCommand = new RelayCommand<ShortcutItem>(RemoveFromQuickLaunch);

        // 监听目录扫描结果
        _dataService.OnEntriesLoaded += OnEntriesLoaded;
        _dataService.OnInstalledAppsLoaded += OnInstalledAppsLoaded;
        _dataService.OnRecentAppsLoaded += () =>
        {
            if (IsFrequentAppsView) ApplySearchFilter();
        };
        QuickLaunchItems.CollectionChanged += (_, _) =>
        {
            if (IsQuickLaunchView) ApplySearchFilter();
        };
        _dataService.OperationFailed += message => RequestToast?.Invoke(message);
    }

    /// <summary>初始化：加载内置目录列表并默认激活"应用程序"。</summary>
    public void Initialize()
    {
        BuiltinDirectories.Clear();
        foreach (var d in _dataService.GetBuiltinDirectories())
            BuiltinDirectories.Add(d);

        // 默认激活"应用程序"（列表第一项）
        var apps = BuiltinDirectories.FirstOrDefault(d => d.Id == PanelDataService.BuiltinApps);
        if (apps != null)
            SwitchDirectory(apps);
        else
        {
            var first = BuiltinDirectories.FirstOrDefault();
            if (first != null) SwitchDirectory(first);
        }
    }

    /// <summary>请求打开添加目录对话框（由 View 处理）。</summary>
    public event Action? RequestAddDirectory;

    /// <summary>请求显示 toast（由 View 处理）。</summary>
    public event Action<string>? RequestToast;

    /// <summary>启动文件、目录或应用后请求关闭面板。</summary>
    public event Action? RequestPanelClose;

    // ═══ 命令实现 ═══

    private void SwitchDirectory(UserDirectory? dir)
    {
        if (dir == null) return;
        var stamp = PanelEventLog.Stamp();
        var from = _activeDirectory?.Name ?? "(none)";
        ResetIconRequestCounter();
        // 上一轮的图标批次立即作废，别再拿旧目录的结果去填新列表。
        _iconGeneration++;
        _pendingIconEntries.Clear();

        // 取消旧激活
        foreach (var d in BuiltinDirectories) d.IsActive = false;
        foreach (var d in CustomDirectories) d.IsActive = false;

        dir.IsActive = true;
        var setStamp = PanelEventLog.Stamp();
        ActiveDirectory = dir;
        var activeMs = PanelEventLog.Elapsed(setStamp);

        PanelEventLog.Event("panel.switch", PanelEventLog.Elapsed(stamp),
            $"from={from} to={dir.Name} flags={PanelEventLog.Elapsed(setStamp) - activeMs:0.0}ms active={activeMs:0.0}ms entries={CurrentEntries.Count}");
    }

    /// <summary>进入工作目录标签页，默认选中列表中的第一个目录。</summary>
    public void ShowWorkDirectories()
    {
        if (CustomDirectories.FirstOrDefault() is { } first)
            SwitchDirectory(first);
        else if (ActiveDirectory is not null)
            ActiveDirectory = null;
        else
            OnActiveChanged();
        SearchText = string.Empty;
    }

    public void AddDirectoryConfirmed(string name, string path)
    {
        var dir = _dataService.AddUserDirectory(name, path);
        SwitchDirectory(dir);
        RequestToast?.Invoke($"已添加「{name}」");
    }

    public void OpenDirectory(UserDirectory? dir)
    {
        if (dir == null) return;
        LaunchAndClose(dir.Path);
    }

    private void RemoveDirectory(UserDirectory? dir)
    {
        if (dir == null || dir.IsBuiltin) return;
        _dataService.RemoveUserDirectory(dir.Id);

        // 移除当前目录后继续留在工作目录页，选中剩余的第一个目录。
        if (ActiveDirectory?.Id == dir.Id)
            ShowWorkDirectories();

        RequestToast?.Invoke($"已移除「{dir.Name}」");
    }

    private void AddToQuickLaunch(ShortcutItem? item)
    {
        if (item == null) return;
        _dataService.AddToQuickLaunch(item);
        RequestToast?.Invoke($"已添加到快捷启动");
    }

    private void RemoveFromQuickLaunch(ShortcutItem? item)
    {
        if (item == null) return;
        _dataService.RemoveFromQuickLaunch(item);
        RequestToast?.Invoke($"已从快捷启动移除");
    }

    /// <summary>快捷启动：拖放添加（从应用程序列表）。</summary>
    public void AddAppToQuickLaunch(InstalledApp app)
    {
        if (string.IsNullOrWhiteSpace(app.ExePath)) return;

        var item = new ShortcutItem
        {
            Name = app.Name,
            TargetPath = app.ExePath,
            Icon = app.Icon
        };
        _dataService.AddToQuickLaunch(item);
        RequestToast?.Invoke($"已添加「{app.Name}」");
    }

    /// <summary>添加任意 .exe/.lnk 路径到快捷启动。</summary>
    public void AddPathToQuickLaunch(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        var name = Path.GetFileNameWithoutExtension(filePath);
        var item = new ShortcutItem
        {
            Name = name,
            TargetPath = filePath,
            Icon = PanelDataService.GetIcon(filePath)
        };
        _dataService.AddToQuickLaunch(item);
        RequestToast?.Invoke($"已添加「{name}」");
    }

    // ═══ 激活切换 ═══

    /// <summary>
    /// 统一维护「当前目录」高亮：按 Id 同步三处集合，
    /// 避免 service 与侧栏持有不同实例导致高亮错位。
    /// </summary>
    private void SyncActiveFlags(string? activeId)
    {
        foreach (var d in BuiltinDirectories)
        {
            d.IsActive = d.Id == activeId;
        }

        foreach (var d in CustomDirectories)
        {
            d.IsActive = d.Id == activeId;
        }

        foreach (var d in _dataService.UserDirectories)
        {
            d.IsActive = d.Id == activeId;
        }
    }

    private void OnActiveChanged()
    {
        var stamp = PanelEventLog.Stamp();
        InvalidatePendingFilter();
        _directoryScanPending = false;
        var id = _activeDirectory?.Id;
        _dataService.CancelDirectoryScan();
        DirectoryLoadError = null;
        _searchTimer.Stop();
        SyncActiveFlags(id);
        CurrentName = _activeDirectory?.Name ?? "工作目录";
        // 切换时直接清空搜索，避免按旧视图重建一次列表。
        SetField(ref _searchText, string.Empty, nameof(SearchText));
        var clearStamp = PanelEventLog.Stamp();
        CurrentEntries.Clear();
        VisibleEntries.Clear();
        GroupedEntries.Clear();
        DirectoryLetters.Clear();
        DirectoryRows = Array.Empty<DirectoryEntryGroup>();
        var clearMs = PanelEventLog.Elapsed(clearStamp);

        if (_activeDirectory is null)
        {
            CurrentView = ActiveViewType.Directory;
            CurrentPath = string.Empty;
            IsSearchVisible = false;
            IsLoadingEntries = false;
            EntriesEmpty = true;
            PanelEventLog.Event("panel.active", PanelEventLog.Elapsed(stamp), $"id=null clear={clearMs:0.0}ms");
            return;
        }

        var viewStamp = PanelEventLog.Stamp();
        switch (id)
        {
            case PanelDataService.BuiltinApps:
                CurrentView = ActiveViewType.InstalledApps;
                CurrentPath = string.Empty;
                IsSearchVisible = true;
                SearchPlaceholder = "直接输入，搜索应用程序…";
                ApplySearchFilter();
                HasPinnedApps = PinnedApps.Count > 0;
                IsLoadingEntries = false;
                EntriesEmpty = InstalledApps.Count == 0;
                break;

            case PanelDataService.BuiltinFrequent:
                CurrentView = ActiveViewType.FrequentApps;
                CurrentPath = string.Empty;
                IsSearchVisible = true;
                SearchPlaceholder = "直接输入，搜索常用程序…";
                IsLoadingEntries = false;
                ApplySearchFilter();
                RefreshAppUsage();
                break;

            case PanelDataService.BuiltinQuick:
                CurrentView = ActiveViewType.QuickLaunch;
                CurrentPath = string.Empty;
                IsSearchVisible = true;
                SearchPlaceholder = "直接输入，搜索快捷启动…";
                IsLoadingEntries = false;
                ApplySearchFilter();
                break;

            default:
                _directoryScanPending = true;
                CurrentView = ActiveViewType.Directory;
                CurrentPath = _activeDirectory.Path;
                IsSearchVisible = true;
                SearchPlaceholder = "直接输入，搜索当前目录…";
                IsLoadingEntries = true;
                EntriesEmpty = false;
                var scanStamp = PanelEventLog.Stamp();
                _ = _dataService.LoadEntriesForDirectoryAsync(_activeDirectory.Id);
                PanelEventLog.Event("panel.scan.enqueue", PanelEventLog.Elapsed(scanStamp), $"id={id}");
                break;
        }

        PanelEventLog.Event("panel.active", PanelEventLog.Elapsed(stamp),
            $"id={id} clear={clearMs:0.0}ms view={PanelEventLog.Elapsed(viewStamp):0.0}ms");
    }

    private void OnEntriesLoaded(string dirId, List<DirectoryEntry> entries, string? error)
    {
        if (ActiveDirectory?.Id != dirId) return;
        _directoryScanPending = false;
        DirectoryLoadError = error;

        // 只接收快照；排序、索引和行分组由后台过滤任务完成。
        CurrentEntries = new ObservableCollection<DirectoryEntry>(entries);
        OnPropertyChanged(nameof(CurrentEntries));

        ApplySearchFilter();

        if (error is not null) RequestToast?.Invoke(error);
    }

    internal static string GetDirectoryIndexKey(string? name)
        => PanelDataService.GetGroupKey(name);

    // ═══ 搜索过滤 ═══

    private void ApplySearchFilter()
    {
        _searchTimer.Stop();
        _ = PreparePageAsync();
    }

    private void OnInstalledAppsLoaded()
    {
        _appsFilterDirty = true;
        if (CurrentView == ActiveViewType.InstalledApps)
            ApplySearchFilter();
    }

    public void SetDirectoryViewportWidth(double width)
    {
        if (width <= 0 || !double.IsFinite(width)) return;
        var columns = Math.Max(1, (int)(width / 180));
        if (columns == _directoryColumns) return;
        _directoryColumns = columns;
        RebuildDirectoryRows();
    }

    public void SetAppViewportWidth(double width)
    {
        if (width <= 0 || !double.IsFinite(width)) return;
        var columns = Math.Max(1, (int)(width / 112));
        if (columns == _appColumns) return;
        _appColumns = columns;
        RebuildAppRows();
    }

    public void SetRecentAppViewportWidth(double width)
    {
        if (width <= 0 || !double.IsFinite(width)) return;
        var columns = Math.Clamp((int)(width / 220), 1, 6);
        if (columns == RecentAppColumns) return;
        RecentAppColumns = columns;
        RebuildRecentAppRows();
    }

    private void RebuildDirectoryRows()
    {
        if (IsDirectoryView) ApplySearchFilter();
    }

    private void RebuildAppRows()
    {
        _appsFilterDirty = true;
        if (IsAppsView) ApplySearchFilter();
    }

    // ═══ 启动与定位 ═══

    public void LaunchEntry(DirectoryEntry entry)
    {
        LaunchAndClose(entry.FullPath);
    }

    public void RevealEntry(DirectoryEntry entry)
    {
        RequestPanelClose?.Invoke();
        _dataService.RevealInExplorer(entry.FullPath);
    }

    public void OpenEntryLocation(DirectoryEntry entry)
    {
        var path = entry.IsDirectory
            ? entry.FullPath
            : Path.GetDirectoryName(entry.FullPath);
        LaunchAndClose(path);
    }

    public void LaunchApp(InstalledApp app)
    {
        if (!string.IsNullOrWhiteSpace(app.ExePath))
        {
            LaunchAndClose(app.ExePath, app.Name);
        }
    }

    // ═══ 右键菜单动作 ═══

    /// <summary>按路径启动（固定项 / 最近使用 / 快捷启动共用）。</summary>
    public void LaunchPath(string name, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        LaunchAndClose(path, name);
    }

    public bool IsPinnedPath(string? exePath) => _dataService.IsPinnedPath(exePath);

    /// <summary>以管理员身份运行（UAC）。</summary>
    public void RunAsAdmin(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        RequestPanelClose?.Invoke();
        _dataService.RunAsAdmin(exePath);
    }

    /// <summary>在资源管理器中定位。</summary>
    public void RevealPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        RequestPanelClose?.Invoke();
        _dataService.RevealInExplorer(path);
    }

    public void PinPath(string name, string? exePath)
    {
        _dataService.PinPath(name, exePath);
        HasPinnedApps = PinnedApps.Count > 0 && string.IsNullOrWhiteSpace(_searchText);
    }

    public void UnpinPath(string? exePath)
    {
        _dataService.UnpinPath(exePath);
        HasPinnedApps = PinnedApps.Count > 0 && string.IsNullOrWhiteSpace(_searchText);
    }

    public void RemoveRecentApp(RecentApp app)
    {
        _dataService.RemoveRecent(app);
    }

    public void RemoveQuickItem(ShortcutItem item)
    {
        _dataService.RemoveFromQuickLaunch(item);
        EntriesEmpty = QuickLaunchItems.Count == 0;
    }

    /// <summary>重新加载当前视图（右键「刷新」）。</summary>
    public void RefreshCurrentView()
    {
        if (_activeDirectory is null) return;

        if (CurrentView == ActiveViewType.InstalledApps)
        {
            _ = _dataService.ScanInstalledAppsAsync(force: true);
        }
        else if (IsFrequentAppsView)
        {
            _ = _dataService.RefreshSystemUsageAsync(force: true);
        }
        else if (CurrentView == ActiveViewType.Directory)
        {
            InvalidatePendingFilter();
            _directoryScanPending = true;
            DirectoryLoadError = null;
            IsLoadingEntries = true;
            EntriesEmpty = false;
            _ = _dataService.LoadEntriesForDirectoryAsync(_activeDirectory.Id, force: true);
        }
        else
        {
            EntriesEmpty = QuickLaunchItems.Count == 0;
        }
    }

    /// <summary>切换视图（右键「切换视图」）。</summary>
    public void SwitchView(ActiveViewType view)
    {
        var builtin = _dataService.GetBuiltinDirectories();
        var id = view switch
        {
            ActiveViewType.InstalledApps => PanelDataService.BuiltinApps,
            ActiveViewType.FrequentApps => PanelDataService.BuiltinFrequent,
            ActiveViewType.QuickLaunch => PanelDataService.BuiltinQuick,
            _ => PanelDataService.BuiltinDesktop,
        };

        var target = builtin.FirstOrDefault(d => d.Id == id) ?? builtin.FirstOrDefault();
        if (target is not null)
        {
            // 注意：OpenDirectory 是「在资源管理器里打开」，切换视图必须走 SwitchDirectoryCommand
            SwitchDirectoryCommand.Execute(target);
        }
    }

    public void LaunchQuickItem(ShortcutItem item)    {
        LaunchAndClose(item.TargetPath, item.Name);
    }

    public async void LaunchFirstSearchResult()
    {
        if (string.IsNullOrWhiteSpace(SearchText)) return;
        // 等待当前关键词的后台结果，切页或继续输入后不启动旧结果。
        _searchTimer.Stop();
        var version = _pageWorkVersion + 1;
        await PreparePageAsync();
        if (version != _pageWorkVersion || version != _publishedPageVersion) return;
        if (IsAppsView && FilteredApps.FirstOrDefault() is { } app)
            LaunchApp(app);
        else if (IsFrequentAppsView && FilteredRecentApps.FirstOrDefault() is { } recent)
            LaunchPath(recent.Name, recent.ExePath);
        else if (IsDirectoryView && !IsLoadingEntries && VisibleEntries.FirstOrDefault() is { } entry)
            LaunchEntry(entry);
        else if (IsQuickLaunchView && FilteredQuickLaunchItems.FirstOrDefault() is { } quick)
            LaunchQuickItem(quick);
    }

    public void RefreshAppUsage()
    {
        if (IsFrequentAppsView) _ = _dataService.RefreshSystemUsageAsync();
    }

    private void LaunchAndClose(string? path, string? recentName = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        RequestPanelClose?.Invoke();
        _dataService.Launch(path, recentName);
    }

    // ═══ INotifyPropertyChanged ═══

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);

        if (name is nameof(SearchText) or nameof(DirectoryLoadError))
            OnPropertyChanged(nameof(EmptyStateText));

        // 级联通知计算属性
        if (name is nameof(IsDirectoryView) or nameof(EntriesEmpty) or nameof(IsLoadingEntries))
        {
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowLoading));
        }

        return true;
    }
}

/// <summary>当前左侧视图类型。</summary>
public enum ActiveViewType
{
    Directory,
    InstalledApps,
    QuickLaunch,
    FrequentApps
}

/// <summary>简易 RelayCommand 实现。</summary>
internal sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;
    private readonly Func<T?, bool>? _canExecute;

    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter)
        => _canExecute?.Invoke(parameter is T t ? t : default) ?? true;

    public void Execute(object? parameter)
        => _execute(parameter is T t ? t : default);

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}
