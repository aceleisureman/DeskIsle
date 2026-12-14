using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Core;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using Microsoft.Win32;

namespace DesktopOrganizer.Services;

/// <summary>
/// 面板数据服务：管理快捷图标、快捷目录分组扫描、图标加载、启动。
/// </summary>
internal sealed partial class PanelDataService
{
    private readonly AppSettings _settings;
    private CancellationTokenSource? _directoryScanCancellation;
    private sealed record DirectorySnapshot(DirectoryEntry[] Entries, long CreatedAt);
    private readonly Dictionary<string, DirectorySnapshot> _directoryCache = new(StringComparer.OrdinalIgnoreCase);
    private Task? _applicationScanTask;
    private DateTime _lastAppsScanUtc;
    private DateTime _lastCatalogSaveUtc;
    private int _catalogRevision;
    private bool _isReadingUsage;
    private readonly SemaphoreSlim _recentBuildGate = new(1, 1);
    private int _recentBuildVersion;
    private string? _publishedUsageStatus;
    private DateTime _lastUsageReadUtc;
    private Dictionary<string, SystemAppUsageReader.Usage> _systemUsage =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<InstalledApp> _systemStartApps = Array.Empty<InstalledApp>();
    private Dictionary<string, InstalledApp> _recordedExecutables = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, InstalledApp> _appAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageSource> _recentAppIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _recentIconGate = new(1, 1);
    private readonly Dictionary<string, long> _missingRecentIcons = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<ShortcutItem> Shortcuts { get; } = new();
    public ObservableCollection<DirectoryGroup> DirectoryGroups { get; } = new();
    public ObservableCollection<InstalledApp> InstalledApps { get; } = new();
    // 系统目录包含商店应用、设置等入口；搜索不应只依赖最近使用列表。
    public IEnumerable<InstalledApp> SearchableApps
    {
        get
        {
            // 一次构造 ID 集合，避免每个系统应用再次遍历整个已安装列表。
            var knownIds = InstalledApps.Where(app => !string.IsNullOrWhiteSpace(app.AppUserModelId))
                .Select(app => app.AppUserModelId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var app in InstalledApps)
                if (IsApplicationEntry(app.ExePath) && (app.UsageTargetPath is null || IsApplicationEntry(app.UsageTargetPath)))
                    yield return app;
            foreach (var app in _systemStartApps)
                if (string.IsNullOrWhiteSpace(app.AppUserModelId) || !knownIds.Contains(app.AppUserModelId))
                    yield return app;
        }
    }
    public ObservableCollection<ShortcutItem> QuickLaunchItems { get; } = new();
    public ObservableCollection<UserDirectory> UserDirectories { get; } = new();
    public ObservableCollection<PinnedApp> PinnedApps { get; } = new();
    public ObservableCollection<RecentApp> RecentApps { get; } = new();
    public string SystemUsageStatus { get; private set; } = "正在读取 Windows 使用记录…";
    public ObservableCollection<AppGroup> GroupedApps { get; } = new();
    public event Action? OnInstalledAppsLoaded;
    public event Action? OnRecentAppsLoaded;

    /// <summary>内置目录 ID 常量。</summary>
    public const string BuiltinDesktop = "builtin_desktop";
    public const string BuiltinDownloads = "builtin_downloads";
    public const string BuiltinApps = "builtin_apps";
    public const string BuiltinFrequent = "builtin_frequent";
    public const string BuiltinQuick = "builtin_quick";

    public PanelDataService(AppSettings settings)
    {
        _settings = settings;
    }

    /// <summary>从配置加载数据并异步扫描目录。</summary>
    public void Initialize()
    {
        LoadShortcuts();
        LoadDirectoryGroups();
        LoadUserDirectories();
        LoadQuickLaunchItems();
        LoadPinnedApps();
        LoadRecentApps();
        _ = LoadApplicationCacheAsync();
    }

    private async Task LoadApplicationCacheAsync()
    {
        var revision = _catalogRevision;
        try
        {
            var cached = await Task.Run(ApplicationCatalogCache.Read);
            // 如果实时扫描已先完成，不允许旧快照覆盖新结果。
            if (cached is not null && revision == _catalogRevision && InstalledApps.Count == 0)
            {
                // 旧快照可能保存过重复入口，发布前按同一规则折叠。
                var mergedApps = MergeDuplicateLaunchEntries(cached.Apps);
                _systemStartApps = DropDuplicateSystemApps(mergedApps, cached.SystemApps);
                foreach (var app in mergedApps) InstalledApps.Add(app);
                LoadRecentApps();
                OnInstalledAppsLoaded?.Invoke();
            }
        }
        catch (Exception ex) { Debug.WriteLine($"加载应用快照失败：{ex.Message}"); }
        finally { await ScanInstalledAppsAsync(); }
    }

    public void AddShortcut(ShortcutItem item)
    {
        item.Icon ??= GetIcon(item.TargetPath);
        Shortcuts.Add(item);
        _settings.Shortcuts.Add(item);
        _ = _settings.SaveAsync();
    }

    public void RemoveShortcut(ShortcutItem item)
    {
        Shortcuts.Remove(item);
        _settings.Shortcuts.Remove(item);
        _ = _settings.SaveAsync();
    }

    public void MoveShortcut(ShortcutItem item, int offset)
    {
        var i = Shortcuts.IndexOf(item);
        var j = i + offset;
        if (i < 0 || j < 0 || j >= Shortcuts.Count) return;

        Shortcuts.Move(i, j);
        var list = _settings.Shortcuts;
        var li = list.IndexOf(item);
        if (li < 0) return;
        list.RemoveAt(li);
        list.Insert(li + offset, item);
        _ = _settings.SaveAsync();
    }

    public void AddDirectoryGroup(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        if (DirectoryGroups.Any(g => string.Equals(g.Path, path, StringComparison.OrdinalIgnoreCase))) return;

        var displayName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        var cfg = new DirectoryGroupConfig { Path = path, DisplayName = displayName };
        _settings.DirectoryGroups.Add(cfg);

        var group = new DirectoryGroup { DisplayName = displayName, Path = path, IsLoading = true };
        DirectoryGroups.Add(group);
        _ = _settings.SaveAsync();
        ScanDirectoryAsync(group);
    }

    public void RemoveDirectoryGroup(DirectoryGroup group)
    {
        DirectoryGroups.Remove(group);
        _settings.DirectoryGroups.RemoveAll(c => string.Equals(c.Path, group.Path, StringComparison.OrdinalIgnoreCase));
        _ = _settings.SaveAsync();
    }

    public void MoveDirectoryGroup(DirectoryGroup group, int offset)
    {
        var i = DirectoryGroups.IndexOf(group);
        var j = i + offset;
        if (i < 0 || j < 0 || j >= DirectoryGroups.Count) return;

        DirectoryGroups.Move(i, j);
        var list = _settings.DirectoryGroups;
        var li = list.FindIndex(c => string.Equals(c.Path, group.Path, StringComparison.OrdinalIgnoreCase));
        if (li < 0) return;
        var cfg = list[li];
        list.RemoveAt(li);
        list.Insert(li + offset, cfg);
        _ = _settings.SaveAsync();
    }

    private void LoadShortcuts()
    {
        Shortcuts.Clear();
        foreach (var s in _settings.Shortcuts)
        {
            s.Icon = GetIcon(s.TargetPath);
            Shortcuts.Add(s);
        }

        // 首次运行：填充默认快捷项
        if (Shortcuts.Count == 0)
        {
            AddDefaultShortcuts();
        }
    }

    private void AddDefaultShortcuts()
    {
        var defaults = new[]
        {
            ("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            ("下载", GetKnownFolder("Downloads") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
            ("桌面", Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
            ("设置", ""),
        };

        foreach (var (name, path) in defaults)
        {
            var item = new ShortcutItem { Name = name, TargetPath = path };
            item.Icon = GetIcon(path);
            Shortcuts.Add(item);
            _settings.Shortcuts.Add(item);
        }
    }

    private void LoadDirectoryGroups()
    {
        DirectoryGroups.Clear();

        // 首次运行：添加桌面作为默认分组
        if (_settings.DirectoryGroups.Count == 0)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            _settings.DirectoryGroups.Add(new DirectoryGroupConfig
            {
                Path = desktop,
                DisplayName = "桌面"
            });
        }

        foreach (var cfg in _settings.DirectoryGroups)
        {
            var group = new DirectoryGroup
            {
                DisplayName = string.IsNullOrWhiteSpace(cfg.DisplayName)
                    ? Path.GetFileName(cfg.Path.TrimEnd(Path.DirectorySeparatorChar))
                    : cfg.DisplayName,
                Path = cfg.Path,
                IsLoading = true
            };
            DirectoryGroups.Add(group);
            ScanDirectoryAsync(group);
        }
    }

    /// <summary>异步扫描分组的一级子目录/文件。</summary>
    private async void ScanDirectoryAsync(DirectoryGroup group)
    {
        await Task.Run(() =>
        {
            var entries = new List<DirectoryEntry>();
            try
            {
                if (!Directory.Exists(group.Path))
                {
                    System.Windows.Application.Current?.Dispatcher?.Invoke(() => group.IsLoading = false);
                    return;
                }

                // 先扫描一级目录
                foreach (var dir in Directory.GetDirectories(group.Path))
                {
                    var entry = new DirectoryEntry
                    {
                        Name = Path.GetFileName(dir),
                        FullPath = dir,
                        IsDirectory = true
                    };
                    entry.Icon = GetIcon(dir);
                    entries.Add(entry);
                }

                // 再扫描一级文件
                foreach (var file in Directory.GetFiles(group.Path))
                {
                    var entry = new DirectoryEntry
                    {
                        Name = Path.GetFileName(file),
                        FullPath = file,
                        IsDirectory = false
                    };
                    entry.Icon = GetIcon(file);
                    entries.Add(entry);
                }
            }
            catch
            {
                // ignore
            }

System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
            {
                group.Entries.Clear();
                foreach (var e in entries)
                    group.Entries.Add(e);
                group.IsLoading = false;
            });
        });
    }

    /// <summary>启动快捷项或打开目录/文件。</summary>
    public void Launch(string path, string? recentName = null)
        => _ = LaunchAsync(path, recentName);

    // Accepted 仅表示系统接受了请求；已有实例被激活时不一定返回新进程。
    internal sealed record LaunchResult(bool Accepted, string Path, string? ErrorMessage = null);

    public async Task<LaunchResult> LaunchAsync(string path, string? recentName = null)
    {
        var requestId = Guid.NewGuid().ToString("N")[..8];
        var clock = Stopwatch.StartNew();
        var result = await Task.Run(async () =>
        {
            var queueMs = clock.ElapsedMilliseconds;
            long? dispatchStart = null;
            var route = "validate";
            var launchPath = path;
            LaunchResult outcome;
            int? pid = null;
            Exception? failure = null;
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    throw new ArgumentException("没有可用的程序启动路径。");

                launchPath = path.Trim().Trim('"');
                if (launchPath.Contains('%')) launchPath = Environment.ExpandEnvironmentVariables(launchPath);
                var isShellApp = SystemStartAppCatalog.IsShellAppPath(launchPath);
                // 完整的应用路径由 Windows 在打开时检查。其他输入仍须是已存在的文件或目录。
                var absoluteApp = !isShellApp && Path.IsPathFullyQualified(launchPath) && IsApplicationEntry(launchPath);
                if (!isShellApp && !absoluteApp && !File.Exists(launchPath) && !Directory.Exists(launchPath))
                    throw new FileNotFoundException("程序或快捷方式已不存在，请检查安装位置。", launchPath);

                dispatchStart = clock.ElapsedMilliseconds;
                var submitted = false;
                if (absoluteApp && launchPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    route = "shortcut-async";
                    submitted = await ShortcutShellLauncher.TrySubmitAsync(launchPath).ConfigureAwait(false);
                }
                // false 只表示尚未提交；Windows 已接受或明确拒绝的请求都不能再发一次。
                if (!submitted)
                {
                    route = isShellApp ? "apps-folder" : "shell";
                    pid = OpenWithDefaultShell(launchPath, isShellApp);
                }
                outcome = new LaunchResult(true, launchPath);
            }
            catch (Exception ex)
            {
                failure = ex;
                var message = ex switch
                {
                    System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => "已取消启动。",
                    System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 } => "程序或快捷方式的目标已不存在，请检查安装位置。",
                    System.ComponentModel.Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException => "没有权限启动此程序，请检查访问权限。",
                    _ => ex.Message,
                };
                outcome = new LaunchResult(false, launchPath, message);
            }
            // 提交后才做日志序列化和写盘。dispatchMs 衡量系统调用返回，不代表目标窗口已出现。
            var elapsed = clock.ElapsedMilliseconds;
            var dispatchMs = dispatchStart.HasValue ? (elapsed - dispatchStart.Value).ToString() : "n/a";
            var status = outcome.Accepted ? "request accepted" : "failed";
            var error = failure is null ? string.Empty : $" error={failure}";
            App.Log($"launch[{requestId}]: {status} elapsedMs={elapsed} queueMs={queueMs} dispatchMs={dispatchMs} " +
                $"route={route} pid={pid?.ToString() ?? "none"} name={JsonSerializer.Serialize(recentName)} " +
                $"path={JsonSerializer.Serialize(launchPath)}{error}");
            return outcome;
        }).ConfigureAwait(false);

        if (result.Accepted && !string.IsNullOrWhiteSpace(recentName))
            _ = RecordAcceptedLaunchAsync(recentName, result.Path, requestId);
        return result;
    }

    private static int? OpenWithDefaultShell(string path, bool isShellApp)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = isShellApp ? "explorer.exe" : path,
            UseShellExecute = true,
            Verb = "open"
        };
        if (isShellApp) startInfo.ArgumentList.Add(path);
        else if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".com", StringComparison.OrdinalIgnoreCase))
            startInfo.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        using var process = Process.Start(startInfo);
        return process?.Id;
    }

    private async Task RecordAcceptedLaunchAsync(string name, string path, string requestId)
    {
        if (System.Windows.Application.Current?.Dispatcher is not
            { HasShutdownStarted: false, HasShutdownFinished: false } dispatcher) return;
        try
        {
            // 历史记录绑定到界面，以后台优先级更新，不阻塞后续启动。
            await dispatcher.InvokeAsync(() => RecordRecentApp(name, path), DispatcherPriority.Background)
                .Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            App.Log($"launch[{requestId}]: history update failed error={ex}");
        }
    }

    /// <summary>在资源管理器中打开并选中。</summary>
    public void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (SystemStartAppCatalog.IsShellAppPath(path))
            {
                var target = _systemStartApps.FirstOrDefault(a =>
                    string.Equals(a.ExePath, path, StringComparison.OrdinalIgnoreCase))?.UsageTargetPath;
                if (target is not null && File.Exists(target)) path = target;
                else
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder") { UseShellExecute = true });
                    return;
                }
            }
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>获取文件/目录的系统图标。</summary>
    public static ImageSource? GetIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (SystemStartAppCatalog.IsShellAppPath(path)) return SystemStartAppCatalog.GetIcon(path);
            var isDir = Directory.Exists(path);
            if (!isDir && !File.Exists(path)) return null;

            var info = new Shell32.SHFILEINFO();
            var flags = Shell32.SHGFI_ICON | Shell32.SHGFI_LARGEICON;
            var result = Shell32.SHGetFileInfo(
                path,
                isDir ? (uint)Shell32.FileAttributes.Directory : 0,
                ref info,
                (uint)Marshal.SizeOf<Shell32.SHFILEINFO>(),
                flags);

            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;

            try
            {
                var icon = System.Drawing.Icon.FromHandle(info.hIcon);
                // 使用图标的实际像素尺寸，避免 FromEmptyOptions 在部分 DPI 下渲染为空白
                var w = icon.Width > 0 ? icon.Width : 32;
                var h = icon.Height > 0 ? icon.Height : 32;
                var bs = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(w, h));
                bs.Freeze();
                return bs;
            }
            finally
            {
                NativeMethods.DestroyIcon(info.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    private void LoadUserDirectories()
    {
        UserDirectories.Clear();
        foreach (var d in _settings.UserDirectories)
        {
            d.IsBuiltin = false;
            d.IsActive = false;
            UserDirectories.Add(d);
        }
    }

    private void LoadQuickLaunchItems()
    {
        QuickLaunchItems.Clear();
        foreach (var item in _settings.QuickLaunchItems)
        {
            item.Icon ??= GetIcon(item.TargetPath);
            QuickLaunchItems.Add(item);
        }
    }

    /// <summary>加载固定应用到顶部。</summary>
    public void LoadPinnedApps()
    {
        PinnedApps.Clear();
        foreach (var app in _settings.PinnedApps)
        {
            app.Icon ??= GetIcon(app.ExePath ?? "");
            PinnedApps.Add(app);
        }
    }

    /// <summary>Windows 最后使用时间降序；工具内记录单独计数并列在系统记录之后。</summary>
    public void LoadRecentApps()
        => _ = BuildRecentAppsAsync();

    private async Task BuildRecentAppsAsync()
    {
        var version = ++_recentBuildVersion;
        await _recentBuildGate.WaitAsync();
        try
        {
            if (version != _recentBuildVersion) return;
            // 在 UI 线程抓取快照，后台只构建新的条目，不修改已绑定的集合或对象。
            var installed = InstalledApps.ToArray();
            var systemApps = _systemStartApps.ToArray();
            var usageRecords = _systemUsage.ToArray();
            var recorded = new Dictionary<string, InstalledApp>(_recordedExecutables, StringComparer.OrdinalIgnoreCase);
            var localHistory = _settings.RecentApps.Select(item => new RecentApp
            {
                Name = item.Name, ExePath = item.ExePath, LastUsed = item.LastUsed,
                LaunchCount = item.LaunchCount, Icon = item.Icon,
            }).ToArray();
            var hiddenPaths = _settings.HiddenSystemRecentApps.ToArray();
            var result = await Task.Run(() =>
            {
                var aliases = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
                foreach (var app in installed)
                {
                    if (NormalizeAppPath(app.ExePath) is { } path) aliases.TryAdd(path, app);
                }
                // 同一 exe 有多个入口时不能猜测使用的是哪个；带参数入口也不匹配 exe 次数。
                foreach (var group in installed.Where(a => a.UsageTargetPath is not null)
                             .GroupBy(a => a.UsageTargetPath!, StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Count() == 1 && group.First().CanMatchUsageTarget)
                        aliases.TryAdd(group.Key, group.First());
                }

                // 快捷方式明确声明相同 AppID 时才关联，多个入口共用 ID 时保留系统入口。
                foreach (var group in installed.Where(a => a.AppUserModelId is not null)
                             .GroupBy(a => SystemAppUsageReader.NormalizeIdentity(a.AppUserModelId!)!, StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Key is not null && group.Count() == 1) aliases.TryAdd(group.Key, group.First());
                }
                // 仅把系统应用目录实际列出的 ID 接入；不按名称前缀猜测 Chrome 配置等入口。
                foreach (var shellApp in systemApps)
                {
                    if (SystemAppUsageReader.NormalizeIdentity(shellApp.AppUserModelId ?? "") is not { } id) continue;
                    var app = aliases.TryGetValue(id, out var identified) ? identified
                        : shellApp.UsageTargetPath is { } target && aliases.TryGetValue(target, out var existing)
                            ? existing : shellApp;
                    aliases.TryAdd(id, app);
                    aliases.TryAdd(NormalizeAppPath(shellApp.ExePath)!, app);
                }

                // 系统目录中目标唯一时，exe 记录归到该系统入口，保留其正确的启动方式。
                foreach (var group in systemApps.Where(a => a.UsageTargetPath is not null)
                             .GroupBy(a => a.UsageTargetPath!, StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Count() != 1) continue;
                    var shellApp = group.First();
                    if (SystemAppUsageReader.NormalizeIdentity(shellApp.AppUserModelId ?? "") is { } id
                        && aliases.TryGetValue(id, out var app)) aliases.TryAdd(group.Key, app);
                }

                var merged = new Dictionary<string, RecentApp>(StringComparer.OrdinalIgnoreCase);
                foreach (var local in localHistory)
                {
                    if (NormalizeAppPath(local.ExePath) is not { } path) continue;
                    aliases.TryGetValue(path, out var app);
                    var launchPath = app?.ExePath ?? local.ExePath!;
                    var key = NormalizeAppPath(launchPath)!;
                    if (!merged.TryGetValue(key, out var entry))
                    {
                        entry = new RecentApp { Name = app?.Name ?? local.Name, ExePath = launchPath,
                            LastUsed = local.LastUsed, Icon = app?.Icon ?? local.Icon };
                        merged[key] = entry;
                    }
                    // 工具内不同入口的启动可累计；系统参考次数单独保存，不用工具计数替代。
                    entry.LaunchCount += Math.Min(Math.Max(0, local.LaunchCount), long.MaxValue - entry.LaunchCount);
                    entry.UsageCount = entry.LaunchCount;
                    if (local.LastUsed > entry.LastUsed) entry.LastUsed = local.LastUsed;
                }

                var hidden = new HashSet<string>(hiddenPaths
                    .Select(p => NormalizeAppPath(p)!), StringComparer.OrdinalIgnoreCase);
                foreach (var (path, usage) in usageRecords)
                {
                    if (!aliases.TryGetValue(path, out var app))
                    {
                        if (!recorded.TryGetValue(path, out app)) continue;
                        aliases[path] = app;
                    }
                    var key = NormalizeAppPath(app.ExePath)!;
                    if (hidden.Contains(key)) continue;
                    if (!merged.TryGetValue(key, out var entry))
                    {
                        entry = new RecentApp { Name = app.Name, ExePath = app.ExePath,
                            Icon = app.Icon, LastUsed = usage.LastUsed };
                        merged[key] = entry;
                    }
                    entry.UsageCount = entry.IsSystemUsage ? Math.Max(entry.UsageCount, usage.Count) : usage.Count;
                    entry.IsSystemUsage = true;
                    entry.SystemEvidence = entry.SystemEvidence.Concat(usage.Evidence).Distinct().ToArray();
                    if (entry.SystemLastUsed is null || usage.LastUsed > entry.SystemLastUsed)
                        entry.SystemLastUsed = usage.LastUsed;
                    if (usage.LastUsed > entry.LastUsed) entry.LastUsed = usage.LastUsed;
                }

                // 系统历史按 Windows 最近运行时间排列；仅工具内记录的项目作为末尾补充。
                var sorted = merged.Values.OrderByDescending(r => r.SystemLastUsed.HasValue)
                    .ThenByDescending(r => r.DisplayLastUsed)
                    .ThenByDescending(r => r.UsageCount)
                    .ThenBy(r => r.Name, NameIndex.NameComparer)
                    .ThenBy(r => r.ExePath, StringComparer.OrdinalIgnoreCase).ToArray();
                return (Aliases: aliases, Apps: sorted);
            });
            if (version != _recentBuildVersion) return;
            _appAliases = result.Aliases;
            if (_publishedUsageStatus == SystemUsageStatus && RecentApps.Count == result.Apps.Length
                && RecentApps.Zip(result.Apps).All(pair => SameRecentEntry(pair.First, pair.Second)))
            {
                // 次数、顺序和来源都没变时只更新相对时间，避免使搜索索引和整页绑定失效。
                for (var index = 0; index < result.Apps.Length; index++)
                {
                    if (result.Apps[index].Icon is { } icon) RecentApps[index].Icon = icon;
                    RecentApps[index].RefreshTimeLabels();
                }
                return;
            }
            RecentApps.Clear();
            foreach (var r in result.Apps)
            {
                // 重读使用记录时沿用已加载图标，避免重新显示占位图。
                if (r.Icon is null && r.ExePath is { } path && _recentAppIcons.TryGetValue(path, out var cached)) r.Icon = cached;
                RecentApps.Add(r);
            }
            _publishedUsageStatus = SystemUsageStatus;
            OnRecentAppsLoaded?.Invoke();
        }
        catch (Exception ex) { Debug.WriteLine($"整理常用程序失败：{ex}"); }
        finally { _recentBuildGate.Release(); }
    }

    private static bool SameRecentEntry(RecentApp left, RecentApp right) => left.Name == right.Name
        && string.Equals(left.ExePath, right.ExePath, StringComparison.OrdinalIgnoreCase)
        && left.LastUsed == right.LastUsed && left.SystemLastUsed == right.SystemLastUsed
        && left.LaunchCount == right.LaunchCount && left.UsageCount == right.UsageCount
        && left.IsSystemUsage == right.IsSystemUsage && left.SystemEvidence.SequenceEqual(right.SystemEvidence);

    public void EnsureRecentAppIcons(IEnumerable<RecentApp> apps)
    {
        foreach (var app in apps)
        {
            if (AppIconPixels.Inspect(app.Icon).Visible || string.IsNullOrWhiteSpace(app.ExePath)) continue;
            app.Icon = null;
            if (_recentAppIcons.TryGetValue(app.ExePath, out var cached) && AppIconPixels.Inspect(cached).Visible) app.Icon = cached;
            else if (ResolveRecentAppIcon(app.ExePath) is { } icon)
            {
                app.Icon = icon;
                _recentAppIcons[app.ExePath] = icon;
            }
        }
    }

    /// <summary>切换先显示列表，Shell 图标在后台串行读取；失败短期缓存，避免反复阻塞。</summary>
    public async Task EnsureRecentAppIconsAsync(IEnumerable<RecentApp> apps)
    {
        var pending = apps.Where(a => a.Icon is null && !string.IsNullOrWhiteSpace(a.ExePath)).ToArray();
        if (pending.Length == 0) return;
        await _recentIconGate.WaitAsync();
        try
        {
            var aliases = new Dictionary<string, InstalledApp>(_appAliases, StringComparer.OrdinalIgnoreCase);
            foreach (var app in pending)
            {
                if (app.Icon is not null) continue;
                var path = app.ExePath!;
                if (_recentAppIcons.TryGetValue(path, out var cached)) { app.Icon = cached; continue; }
                if (_missingRecentIcons.TryGetValue(path, out var failedAt)
                    && Environment.TickCount64 - failedAt < 120000) continue;
                var icon = await Task.Run(() => ResolveRecentAppIcon(path, aliases));
                if (icon is not null)
                {
                    _recentAppIcons[path] = icon;
                    app.Icon = icon;
                    _missingRecentIcons.Remove(path);
                }
                else _missingRecentIcons[path] = Environment.TickCount64;
            }
        }
        catch (Exception ex) { Debug.WriteLine($"后台读取常用程序图标失败：{ex.Message}"); }
        finally { _recentIconGate.Release(); }
    }

    private ImageSource? ResolveRecentAppIcon(string path, IReadOnlyDictionary<string, InstalledApp>? aliases = null)
    {
        static ImageSource? ReadIcon(string target)
        {
            var image = GetIcon(target);
            return AppIconPixels.Inspect(image).Visible ? image : SystemStartAppCatalog.GetIcon(target);
        }
        // 保留快捷方式自己的图标；普通提取失败时再使用系统 Shell 图像工厂。
        var icon = ReadIcon(path);
        if (icon is not null) return icon;
        if (Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            && ResolveShortcut(path) is { TargetPath: { Length: > 0 } } shortcut)
        {
            icon = ReadIcon(shortcut.TargetPath);
            if (icon is not null) return icon;
        }
        var key = NormalizeAppPath(path);
        if (key is not null && (aliases ?? _appAliases).TryGetValue(key, out var app))
        {
            if (AppIconPixels.Inspect(app.Icon).Visible) return app.Icon;
            if (!string.IsNullOrWhiteSpace(app.AppUserModelId))
            {
                var shellPath = SystemStartAppCatalog.ShellPrefix + app.AppUserModelId;
                if (!string.Equals(shellPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    icon = SystemStartAppCatalog.GetIcon(shellPath);
                    if (icon is not null) return icon;
                }
            }
            if (app.UsageTargetPath is { } target
                && !string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
            {
                icon = ReadIcon(target);
                if (icon is not null) return icon;
            }
        }
        // 某些 exe 的 Shell 图标处理器不可用，最后尝试文件自身的关联图标。
        if (File.Exists(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var associated = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (associated is not null)
                {
                    var bitmap = Imaging.CreateBitmapSourceFromHIcon(associated.Handle, Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(associated.Width, associated.Height));
                    bitmap.Freeze();
                    if (AppIconPixels.Inspect(bitmap).Visible) return bitmap;
                }
            }
            catch (Exception ex) { Debug.WriteLine($"读取程序关联图标失败：{ex.Message}"); }
        }
        return null;
    }

    private static InstalledApp? ResolveRecordedExecutable(string path)
    {
        // 已卸载程序和安装包的旧路径直接跳过；打包应用通过 AppsFolder 启动。
        if (!Path.IsPathFullyQualified(path)
            || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path)) return null;
        return new InstalledApp { Name = Path.GetFileNameWithoutExtension(path), ExePath = path };
    }

    /// <summary>后台只读系统历史；鼠标反复打开面板时最多每 30 秒刷新一次。</summary>
    public async Task RefreshSystemUsageAsync(bool force = false)
    {
        if (_isReadingUsage || (!force && DateTime.UtcNow - _lastUsageReadUtc < TimeSpan.FromSeconds(30))) return;
        _isReadingUsage = true;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var snapshot = SystemAppUsageReader.ReadSnapshot();
                var programs = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in snapshot.Records.Keys)
                    if (ResolveRecordedExecutable(path) is { } app) programs[path] = app;
                return (Usage: snapshot.Records, Programs: programs, snapshot.Status);
            });
            _systemUsage = snapshot.Usage;
            _recordedExecutables = snapshot.Programs;
            SystemUsageStatus = snapshot.Status;
            LoadRecentApps();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"读取应用使用记录失败：{ex.Message}");
        }
        finally
        {
            _lastUsageReadUtc = DateTime.UtcNow;
            _isReadingUsage = false;
        }
    }

    /// <summary>将 InstalledApps 按 A-Z 分组。</summary>
    public void GroupAppsAZ(IEnumerable<InstalledApp>? source = null)
    {
        GroupedApps.Clear();

        // 扫描结果已按统一规则排序，过滤保留原顺序，无需每次输入都重排。
        var sorted = source ?? InstalledApps;

        // 分组：# (数字开头), A-Z
        var groups = new Dictionary<string, List<InstalledApp>>();
        foreach (var app in sorted)
        {
            var key = GetGroupKey(app.Name);
            if (!groups.ContainsKey(key))
                groups[key] = new List<InstalledApp>();
            groups[key].Add(app);
        }

        // 按分组键排序：# 最前，然后 A-Z
        var orderedKeys = groups.Keys
            .OrderBy(k => k == "#" ? 0 : 1)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase);

        foreach (var key in orderedKeys)
        {
            var group = new AppGroup { GroupKey = key };
            foreach (var app in groups[key])
                group.Apps.Add(app);
            GroupedApps.Add(group);
        }
    }

    /// <summary>应用与目录共用名称索引；不支持的字符归入 #。</summary>
    internal static string GetGroupKey(string? name)
        => NameIndex.GetKey(name);

    /// <summary>记录最近使用（启动应用时调用）。</summary>
    public void RecordRecentApp(string name, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        // 移除重复项
        var existing = _settings.RecentApps.FirstOrDefault(r =>
            string.Equals(r.ExePath, exePath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            _settings.RecentApps.Remove(existing);

        // 添加到最前
        _settings.RecentApps.Insert(0, new RecentApp
        {
            Name = name,
            ExePath = exePath,
            LastUsed = DateTime.Now,
            LaunchCount = Math.Min(Math.Max(0, existing?.LaunchCount ?? 0), long.MaxValue - 1) + 1
        });

        // 仅限制展示数量，避免常用软件的累计次数因挤出最近列表而丢失。
        var canonicalPath = NormalizeAppPath(exePath);
        if (canonicalPath is not null && _appAliases.TryGetValue(canonicalPath, out var mapped))
            canonicalPath = NormalizeAppPath(mapped.ExePath);
        _settings.HiddenSystemRecentApps.RemoveAll(p =>
            string.Equals(NormalizeAppPath(p), canonicalPath, StringComparison.OrdinalIgnoreCase));

        _ = _settings.SaveAsync();
        LoadRecentApps(); // 刷新 UI
    }

    /// <summary>固定应用到顶部。</summary>
    public void PinApp(InstalledApp app)
    {
        if (_settings.PinnedApps.Any(p => p.ExePath == app.ExePath))
            return;

        _settings.PinnedApps.Add(new PinnedApp
        {
            Name = app.Name,
            ExePath = app.ExePath
        });
        _ = _settings.SaveAsync();
        LoadPinnedApps();
    }

    /// <summary>取消固定。</summary>
    public void UnpinApp(PinnedApp app)
    {
        var item = _settings.PinnedApps.FirstOrDefault(p => p.ExePath == app.ExePath);
        if (item != null)
        {
            _settings.PinnedApps.Remove(item);
            _ = _settings.SaveAsync();
            LoadPinnedApps();
        }
    }

    /// <summary>检查应用是否已固定。</summary>
    public bool IsPinned(InstalledApp app)
        => _settings.PinnedApps.Any(p => p.ExePath == app.ExePath);

    // ═══ 右键菜单动作 ═══

    /// <summary>以管理员身份启动（会弹 UAC）。</summary>
    public void RunAsAdmin(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var shortcut = string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase)
                    ? ResolveShortcut(path)
                    : null;
                Process.Start(new ProcessStartInfo
                {
                    FileName = shortcut?.TargetPath ?? path,
                    Arguments = shortcut?.Arguments ?? string.Empty,
                    WorkingDirectory = shortcut?.WorkingDirectory ?? string.Empty,
                    UseShellExecute = true,
                    Verb = "runas",
                });
            }
            catch
            {
                // 用户取消 UAC 或路径不存在时静默失败
            }
        });
    }

    /// <summary>按名称 + 路径固定（最近使用等没有 InstalledApp 实体的入口）。</summary>
    public void PinPath(string name, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_settings.PinnedApps.Any(p => string.Equals(p.ExePath, path, StringComparison.OrdinalIgnoreCase)))
            return;

        _settings.PinnedApps.Add(new PinnedApp { Name = name, ExePath = path });
        _ = _settings.SaveAsync();
        LoadPinnedApps();
    }

    /// <summary>按路径取消固定。</summary>
    public void UnpinPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var item = _settings.PinnedApps.FirstOrDefault(p =>
            string.Equals(p.ExePath, path, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;

        _settings.PinnedApps.Remove(item);
        _ = _settings.SaveAsync();
        LoadPinnedApps();
    }

    /// <summary>按路径判断是否已固定。</summary>
    public bool IsPinnedPath(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && _settings.PinnedApps.Any(p => string.Equals(p.ExePath, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>从「最近使用」移除。</summary>
    public void RemoveRecent(RecentApp app)
    {
        if (NormalizeAppPath(app.ExePath) is not { } path) return;
        _settings.RecentApps.RemoveAll(r =>
        {
            var entryPath = NormalizeAppPath(r.ExePath);
            if (entryPath is not null && _appAliases.TryGetValue(entryPath, out var mapped))
                entryPath = NormalizeAppPath(mapped.ExePath);
            return string.Equals(entryPath, path, StringComparison.OrdinalIgnoreCase);
        });
        if (!_settings.HiddenSystemRecentApps.Contains(path, StringComparer.OrdinalIgnoreCase))
            _settings.HiddenSystemRecentApps.Add(path);
        _ = _settings.SaveAsync();
        LoadRecentApps();
    }

    /// <summary>获取内置目录列表（应用程序放最上面，作为默认激活项）。</summary>
    public List<UserDirectory> GetBuiltinDirectories()
    {
        var downloadsPath = GetDownloadsPath();

        return new List<UserDirectory>
        {
            new() { Id = BuiltinApps,      Name = "应用程序", Path = "",            IsBuiltin = true },
            new() { Id = BuiltinFrequent,  Name = "常用程序", Path = "",            IsBuiltin = true },
            new() { Id = BuiltinDownloads, Name = "下载",     Path = downloadsPath, IsBuiltin = true },
            new() { Id = BuiltinQuick,     Name = "快捷启动", Path = "",            IsBuiltin = true },
        };
    }

    /// <summary>切换激活目录时，重新加载左侧内容。</summary>
    public async Task LoadEntriesForDirectoryAsync(string dirId, bool force = false)
    {
        if (dirId == BuiltinApps || dirId == BuiltinFrequent || dirId == BuiltinQuick)
            return; // 这些视图由 ViewModel 直接处理

        var stamp = PanelEventLog.Stamp();
        CancelDirectoryScan();
        var cancellation = new CancellationTokenSource();
        _directoryScanCancellation = cancellation;
        var token = cancellation.Token;

        string? path = null;
        if (dirId == BuiltinDesktop)
            path = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        else if (dirId == BuiltinDownloads)
            path = GetDownloadsPath();
        else
            path = UserDirectories.FirstOrDefault(d => d.Id == dirId)?.Path;

        var entries = new List<DirectoryEntry>();
        string? error = null;
        var fromCache = false;
        DirectoryEntry[]? displayedDownloads = null;
        var downloadsUnchanged = false;
        try
        {
            if (!force && path is not null && _directoryCache.TryGetValue(path, out var cached)
                && Environment.TickCount64 - cached.CreatedAt < 10_000)
            {
                entries.AddRange(cached.Entries);
                fromCache = true;
                if (dirId == BuiltinDownloads)
                {
                    // 下载目录先显示缓存，再核对新文件；不让缓存挡住刚完成的下载。
                    displayedDownloads = cached.Entries;
                    OnEntriesLoaded?.Invoke(dirId, entries, null);
                    entries = new List<DirectoryEntry>();
                    fromCache = false;
                }
            }
            if (!fromCache)
            {
                var scanStamp = PanelEventLog.Stamp();
                await Task.Run(() =>
                {
                    // 页面切换属于正常取消：直接退出工作，不通过异常控制流程。
                    if (token.IsCancellationRequested) return;
                    if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                        throw new DirectoryNotFoundException("目录不存在或当前无法访问。");
                    // 所有工作目录先发布元数据，可见行再按需读取图标。
                    ReadDirectoryEntries(path, entries, token);
                    downloadsUnchanged = displayedDownloads is not null
                        && displayedDownloads.Length == entries.Count
                        && displayedDownloads.Select(entry => (entry.FullPath, entry.IsDirectory))
                            .ToHashSet().SetEquals(entries.Select(entry => (entry.FullPath, entry.IsDirectory)));
                }); // 不传入 token，避免尚未开始的任务在 await 时抛出取消异常。
                PanelEventLog.Event("scan.enumerate", PanelEventLog.Elapsed(scanStamp),
                    $"dir={dirId} entries={entries.Count} cancelled={token.IsCancellationRequested}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            entries.Clear();
            error = $"目录加载失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_directoryScanCancellation, cancellation))
                _directoryScanCancellation = null;
            cancellation.Dispose();
        }

        if (token.IsCancellationRequested) return;
        if (downloadsUnchanged) entries = displayedDownloads!.ToList();
        if (!fromCache && error is null && path is not null)
        {
            _directoryCache.Remove(path);
            // 限制缓存体积；大型目录仍走后台扫描，避免长期持有大量图标。
            if (entries.Count <= 5_000)
            {
                if (_directoryCache.Count >= 8)
                    _directoryCache.Remove(_directoryCache.MinBy(item => item.Value.CreatedAt).Key);
                _directoryCache[path] = new DirectorySnapshot(entries.ToArray(), Environment.TickCount64);
            }
        }
        if (!downloadsUnchanged) OnEntriesLoaded?.Invoke(dirId, entries, error);
        PanelEventLog.Event("scan.done", PanelEventLog.Elapsed(stamp),
            $"dir={dirId} entries={entries.Count} cache={fromCache} cancelled={token.IsCancellationRequested}");
    }

    public void CancelDirectoryScan() => _directoryScanCancellation?.Cancel();

    /// <summary>目录条目加载完成回调。</summary>
    public event Action<string, List<DirectoryEntry>, string?>? OnEntriesLoaded;
    public event Action<string>? OperationFailed;

    /// <summary>添加自定义目录到右侧栏。</summary>
    public UserDirectory AddUserDirectory(string name, string path)
    {
        var dir = new UserDirectory
        {
            Id = "custom_" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            Path = path,
            IsBuiltin = false
        };
        UserDirectories.Add(dir);
        _settings.UserDirectories.Add(new UserDirectory
        {
            Id = dir.Id,
            Name = dir.Name,
            Path = dir.Path
        });
        _ = _settings.SaveAsync();
        return dir;
    }

    /// <summary>删除自定义目录。</summary>
    public void RemoveUserDirectory(string id)
    {
        var dir = UserDirectories.FirstOrDefault(d => d.Id == id);
        if (dir == null) return;
        UserDirectories.Remove(dir);
        _settings.UserDirectories.RemoveAll(d => d.Id == id);
        _ = _settings.SaveAsync();
    }

    /// <summary>添加程序到快捷启动。</summary>
    public void AddToQuickLaunch(ShortcutItem item)
    {
        if (QuickLaunchItems.Any(q => string.Equals(q.TargetPath, item.TargetPath, StringComparison.OrdinalIgnoreCase)))
            return;
        item.Icon ??= GetIcon(item.TargetPath);
        QuickLaunchItems.Add(item);

        _settings.QuickLaunchItems.Add(new ShortcutItem
        {
            Name = item.Name,
            TargetPath = item.TargetPath
        });
        _ = _settings.SaveAsync();
    }

    /// <summary>从快捷启动移除。</summary>
    public void RemoveFromQuickLaunch(ShortcutItem item)
    {
        QuickLaunchItems.Remove(item);
        _settings.QuickLaunchItems.RemoveAll(q =>
            string.Equals(q.TargetPath, item.TargetPath, StringComparison.OrdinalIgnoreCase));
        _ = _settings.SaveAsync();
    }

    public Task RefreshApplicationCatalogAsync() => DateTime.UtcNow - _lastAppsScanUtc >= TimeSpan.FromMinutes(2)
        ? ScanInstalledAppsAsync() : Task.CompletedTask;

    internal static bool IsApplicationEntry(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (SystemStartAppCatalog.IsShellAppPath(path)) return true;
        var extension = Path.GetExtension(path);
        return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".com", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>异步扫描已安装程序。</summary>
    public Task ScanInstalledAppsAsync(bool force = false)
    {
        // 多个窗口同时请求时等待同一轮扫描，不额外启动扫描或提前报告完成。
        if (_applicationScanTask is { IsCompleted: false }) return _applicationScanTask;
        return _applicationScanTask = ScanInstalledAppsCoreAsync(force);
    }

    private async Task ScanInstalledAppsCoreAsync(bool force)
    {
        try
        {
            var previousApps = InstalledApps.ToArray();
            var previousSystemApps = _systemStartApps;
            var scannedApps = await Task.Run(() =>
            {
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // 启动身份键只认目标与参数：工作目录不参与判重，否则机器级与用户级开始菜单的
                // 两份同名快捷方式会被当成两个程序。
                var launchSlots = new Dictionary<(string Target, string Arguments), int>();
                var apps = new List<InstalledApp>();

                // 开始菜单递归扫描；桌面只扫描本层，避免遍历用户工作目录。
                var shortcutRoots = new[]
                {
                    (Path: Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), Recursive: true),
                    (Path: Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), Recursive: true),
                    (Path: Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Recursive: false),
                    (Path: Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), Recursive: false),
                };

                foreach (var root in shortcutRoots)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(root.Path) || !Directory.Exists(root.Path)) continue;
                        var options = new EnumerationOptions { RecurseSubdirectories = root.Recursive, IgnoreInaccessible = true,
                            AttributesToSkip = FileAttributes.ReparsePoint };
                        foreach (var lnk in Directory.EnumerateFiles(root.Path, "*.lnk", options))
                        {
                            try
                            {
                                var shortcut = ResolveShortcut(lnk);
                                if (shortcut is null || string.IsNullOrWhiteSpace(shortcut.TargetPath)
                                    || !File.Exists(shortcut.TargetPath) || !IsApplicationEntry(shortcut.TargetPath)) continue;

                                var target = NormalizeAppPath(shortcut.TargetPath)!;
                                var name = Path.GetFileNameWithoutExtension(lnk);
                                // 参数大小写可能有意义；路径按 Windows 的大小写不敏感规则去重。
                                var launch = (Target: target.ToUpperInvariant(),
                                    Arguments: shortcut.Arguments?.Trim() ?? string.Empty);
                                if (launchSlots.TryGetValue(launch, out var existing))
                                {
                                    // 同一次启动来自多份快捷方式：只留一条并择优，避免面板和搜索出现两个同名程序。
                                    var candidate = new InstalledApp
                                    {
                                        Name = name.Trim(),
                                        ExePath = lnk,
                                        UsageTargetPath = target,
                                        CanMatchUsageTarget = string.IsNullOrWhiteSpace(shortcut.Arguments),
                                    };
                                    if (PreferLaunchEntry(candidate, apps[existing])) apps[existing] = candidate;
                                    seenPaths.Add(target);
                                    continue;
                                }

                                if (TryAddInstalledApp(apps, seenPaths, seenNames, name, lnk, deduplicateName: false))
                                {
                                    apps[^1].UsageTargetPath = target;
                                    apps[^1].CanMatchUsageTarget = string.IsNullOrWhiteSpace(shortcut.Arguments);
                                    launchSlots[launch] = apps.Count - 1;
                                }
                                seenPaths.Add(target); // 避免注册表再补入同一程序的无参数入口。
                            }
                            catch { /* skip problematic lnk */ }
                        }
                    }
                    catch { /* skip inaccessible folder */ }
                }

                // 同时覆盖机器/用户及 32/64 位视图，App Paths 补充无开始菜单快捷方式的应用。
                foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    try
                    {
                        using var root = RegistryKey.OpenBaseKey(hive, view);
                        using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                        if (uninstall is not null) CollectRegistryApps(uninstall, apps, seenPaths, seenNames);
                    }
                    catch (Exception ex) { Debug.WriteLine($"读取应用注册信息失败：{ex.Message}"); }
                    try
                    {
                        using var root = RegistryKey.OpenBaseKey(hive, view);
                        using var paths = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                        if (paths is not null) CollectAppPaths(paths, apps, seenPaths, seenNames);
                    }
                    catch (Exception ex) { Debug.WriteLine($"读取应用启动入口失败：{ex.Message}"); }
                }

                // 桌面副本、注册表与开始菜单可能各自带出同一程序；统一按启动身份再折叠一次。
                apps = MergeDuplicateLaunchEntries(apps);

                var catalog = SystemStartAppCatalog.Read(apps.Select(a => a.ExePath)
                    .OfType<string>().Where(p => Path.GetExtension(p).Equals(".lnk", StringComparison.OrdinalIgnoreCase)));
                foreach (var app in apps)
                    if (app.ExePath is { } entry && catalog.ShortcutAppIds.TryGetValue(entry, out var id))
                        app.AppUserModelId = id;
                LoadCatalogIcons(apps, force);
                var systemApps = DropDuplicateSystemApps(apps, catalog.Apps.Select(a => new InstalledApp
                {
                    Name = a.Name,
                    AppUserModelId = a.AppId,
                    ExePath = SystemStartAppCatalog.ShellPrefix + a.AppId,
                    UsageTargetPath = string.IsNullOrWhiteSpace(a.TargetPath) ? null
                        : SystemAppUsageReader.NormalizeIdentity(a.TargetPath),
                }));
                return (Apps: ReuseCatalogEntries(apps, previousApps),
                    SystemApps: ReuseCatalogEntries(systemApps, previousSystemApps));
            });

            // 磁盘快照可能在后台扫描期间先发布；比较当前集合，避免旧快照留在界面。
            var appsChanged = !InstalledApps.SequenceEqual(scannedApps.Apps);
            var systemChanged = !_systemStartApps.SequenceEqual(scannedApps.SystemApps);
            if (appsChanged || systemChanged)
            {
                _systemStartApps = scannedApps.SystemApps;
                if (appsChanged)
                {
                    InstalledApps.Clear();
                    foreach (var app in scannedApps.Apps) InstalledApps.Add(app);
                }
                OnInstalledAppsLoaded?.Invoke();
            }
            // 即使扫描结果为空，也标记已验证，阻止迟到的磁盘快照覆盖它。
            _catalogRevision++;
            _lastAppsScanUtc = DateTime.UtcNow;
            var recentVersion = _recentBuildVersion;
            await RefreshSystemUsageAsync(force: true);
            // 使用记录正常刷新时已经重建常用列表；失败或正在读取时才补一次目录更新。
            if ((appsChanged || systemChanged) && recentVersion == _recentBuildVersion) LoadRecentApps();
            if (appsChanged || systemChanged || DateTime.UtcNow - _lastCatalogSaveUtc >= TimeSpan.FromDays(1))
            {
                await Task.Run(() => ApplicationCatalogCache.Save(scannedApps.Apps, scannedApps.SystemApps));
                _lastCatalogSaveUtc = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            OperationFailed?.Invoke($"应用列表刷新失败：{ex.Message}");
        }
    }

    private static void CollectAppPaths(RegistryKey key, List<InstalledApp> apps,
        HashSet<string> seenPaths, HashSet<string> seenNames)
    {
        foreach (var name in key.GetSubKeyNames())
        {
            try
            {
                using var entry = key.OpenSubKey(name);
                var path = NormalizeAppPath(entry?.GetValue(string.Empty) as string);
                if (path is null || !IsApplicationEntry(path) || !File.Exists(path) || seenPaths.Contains(path)) continue;
                var displayName = Path.GetFileNameWithoutExtension(path);
                try
                {
                    var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
                    if (!string.IsNullOrWhiteSpace(description)) displayName = description.Trim();
                }
                catch { /* 保留可执行文件名。 */ }
                TryAddInstalledApp(apps, seenPaths, seenNames, displayName, path, deduplicateName: false);
            }
            catch (Exception ex) { Debug.WriteLine($"读取应用入口失败：{ex.Message}"); }
        }
    }

    private static void CollectRegistryApps(
        RegistryKey key,
        List<InstalledApp> apps,
        HashSet<string> seenPaths,
        HashSet<string> seenNames)
    {
        foreach (var subName in key.GetSubKeyNames())
        {
            try
            {
                using var sub = key.OpenSubKey(subName);
                if (sub == null) continue;

                var displayName = sub.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(displayName)) continue;

                var iconPath = sub.GetValue("DisplayIcon") as string;
                var exePath = iconPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    // DisplayIcon 可能包含索引，如 "path.exe,0"
                    var comma = exePath.LastIndexOf(',');
                    if (comma > 0 && int.TryParse(exePath[(comma + 1)..], out _))
                        exePath = exePath[..comma];
                    exePath = exePath.Trim().Trim('"');
                }

                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    // 尝试从 InstallLocation 查找
                    var installDir = sub.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
                    {
                        exePath = installDir;
                    }
                }

                TryAddInstalledApp(apps, seenPaths, seenNames, displayName, exePath);
            }
            catch { }
        }
    }

    private static bool TryAddInstalledApp(
        List<InstalledApp> apps,
        HashSet<string> seenPaths,
        HashSet<string> seenNames,
        string name,
        string? exePath,
        bool deduplicateName = true)
    {
        var normalizedName = NormalizeAppName(name);
        var normalizedPath = NormalizeAppPath(exePath);

        if (normalizedName.Length == 0
            || (deduplicateName && seenNames.Contains(normalizedName))
            || (normalizedPath is not null && seenPaths.Contains(normalizedPath)))
        {
            return false;
        }

        seenNames.Add(normalizedName);
        if (normalizedPath is not null)
        {
            seenPaths.Add(normalizedPath);
        }

        var displayPath = normalizedPath ?? exePath?.Trim();
        apps.Add(new InstalledApp
        {
            Name = name.Trim(),
            ExePath = displayPath,
        });
        return true;
    }

    private static string NormalizeAppName(string name)
    {
        return string.Join(' ', name
            .Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? NormalizeAppPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            if (SystemStartAppCatalog.IsShellAppPath(expanded)) return expanded;
            return Path.GetFullPath(expanded)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().Trim('"');
        }
    }

    private sealed record ShortcutTarget(string TargetPath, string Arguments, string WorkingDirectory);

    /// <summary>读出快捷方式的真实启动目标；搜索索引用它识别同一程序的多份入口。</summary>
    internal static string? ResolveLaunchTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        return NormalizeAppPath(ResolveShortcut(path)?.TargetPath);
    }

    /// <summary>读取启动信息用于去重和管理员启动；普通启动仍交给原始 .lnk。</summary>
    private static ShortcutTarget? ResolveShortcut(string lnkPath)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            // 使用 COM ShellLink 对象解析
            var shellType = Type.GetTypeFromProgID("WScript.Shell")
                ?? throw new InvalidOperationException("WScript.Shell not available");
            shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("Failed to create WScript.Shell");
            shortcut = shell.GetType().InvokeMember("CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            if (shortcut == null) return null;

            string ReadProperty(string name) => shortcut.GetType().InvokeMember(name,
                System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string ?? string.Empty;
            return new ShortcutTarget(ReadProperty("TargetPath"), ReadProperty("Arguments"),
                ReadProperty("WorkingDirectory"));
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    private static string GetDownloadsPath()
    {
        try
        {
            return GetKnownFolder("Downloads")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? GetKnownFolder(string name)
    {
        if (name != "Downloads") return null;
        var folderId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var pointer = IntPtr.Zero;
        try
        {
            // DONT_VERIFY 只解析系统配置，不同步探测可能离线的重定向目录。
            if (Shell32.SHGetKnownFolderPath(ref folderId, 0x4000, IntPtr.Zero, out pointer) != 0) return null;
            var path = Marshal.PtrToStringUni(pointer);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
        }
    }
}

/// <summary>Shell32 互操作（图标提取）。</summary>
internal static class Shell32
{
    [DllImport("shell32.dll")]
    public static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    public const uint SHGFI_ICON = 0x000000100;
    public const uint SHGFI_SMALLICON = 0x000000001;
    public const uint SHGFI_LARGEICON = 0x000000000;

    [Flags]
    public enum FileAttributes : uint
    {
        Directory = 0x00000010
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    public static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbSizeFileInfo,
        uint uFlags);
}
