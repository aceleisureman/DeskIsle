using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopOrganizer.Models;

namespace DesktopOrganizer.Services;

internal sealed class AppSettings
{
    /// <summary>
    /// 实验性：尝试把入口按钮挂到任务栏窗口树（SetParent）。
    /// 默认开启；显式保存的关闭偏好继续保留，不适配的宿主使用兼容覆盖。
    /// </summary>
    public bool ExperimentalTaskbarEmbed { get; set; } = true;

    /// <summary>在屏幕底部显示独立的运行应用 Dock。</summary>
    public bool RunningDockEnabled { get; set; } = true;

    /// <summary>开机自启开关（注册表 Run 项）。</summary>
    public bool AutoStart { get; set; }

    /// <summary>全局热键是否启用。</summary>
    public bool HotKeyEnabled { get; set; } = true;

    /// <summary>全局热键组合文本，如 "Ctrl+Alt+S"。</summary>
    public string HotKeyCombo { get; set; } = "Ctrl+Alt+S";

    /// <summary>打开主界面的全局热键是否启用。</summary>
    public bool MainPanelHotKeyEnabled { get; set; } = true;

    /// <summary>主界面热键，与快捷启动热键独立配置。</summary>
    public string MainPanelHotKeyCombo { get; set; } = "Ctrl+Alt+D";

    /// <summary>打开剪贴板历史的全局热键是否启用。</summary>
    public bool ClipboardHotKeyEnabled { get; set; } = true;

    /// <summary>剪贴板历史热键，默认 Ctrl+Alt+V。</summary>
    public string ClipboardHotKeyCombo { get; set; } = "Ctrl+Alt+V";

    /// <summary>主题色（强调色），预设色板 hex；UseSystemAccent 为 true 时忽略。</summary>
    public string ThemeColor { get; set; } = "#FFFFFF";

    /// <summary>强调色配置迁移版本；旧配置首次加载时切换到白色，之后保留手动选色。</summary>
    public int AccentPreferenceVersion { get; set; }

    /// <summary>面板主题模式：System（跟随系统）/ Light / Dark。</summary>
    public string ThemeMode { get; set; } = "System";

    /// <summary>全局配色风格：WhiteGlass 冷白玻璃 / Adaptive 柔和雾蓝 / Monochrome 石墨与珍珠白 / WarmSand 暖砂琥珀。明暗由 ThemeMode 独立控制。</summary>
    public string PanelAppearance { get; set; } = "WhiteGlass";

    /// <summary>强调色是否跟随系统（设置里手动选色后自动置 false）。</summary>
    public bool UseSystemAccent { get; set; } = false;

    /// <summary>性能埋点：为 true 时把关键路径耗时写进日志（排查卡顿用）。</summary>
    public bool PerfLog { get; set; }

    /// <summary>
    /// 任务栏入口图标样式：Tiles（圆角瓦片，默认）/ Stack（抽屉层）/ Brand（品牌底盘）。
    /// </summary>
    public string TaskbarIconStyle { get; set; } = "Tiles";

    /// <summary>
    /// 运行时注入的外部图标路径（PNG/ICO）。留空则探测 exe 同级
    /// Assets\taskbar-icon.png / .ico；文件变更会热重载。
    /// </summary>
    public string TaskbarIconPath { get; set; } = "";

    /// <summary>面板显示时透明度（0.3~1.0）。</summary>
    public double PanelOpacity { get; set; } = 1.0;

    /// <summary>Dock 栏是否固定（置顶锁定），右键菜单里切换。</summary>
    public bool DockPinned { get; set; } = true;

    // 自动模式只记住用户的选择；设备坐标下次由 Windows 重新提供。
    public bool WeatherUseDeviceLocation { get; set; }
    public WeatherPlace? WeatherManualPlace { get; set; }

    /// <summary>上次成功展示的地点；仅在自动定位链全部失败时兜底，用户改选地点会被覆盖。</summary>
    public WeatherPlace? WeatherLastPlace { get; set; }

    /// <summary>快捷启动图标列表（.lnk / .exe / 文件夹 / 文件路径）。</summary>
    public List<ShortcutItem> Shortcuts { get; set; } = new();

    /// <summary>快捷目录分组配置（自动扫描一级子目录）。</summary>
    public List<DirectoryGroupConfig> DirectoryGroups { get; set; } = new();

    /// <summary>用户添加的自定义目录（右侧栏"自定义"区）。</summary>
    public List<UserDirectory> UserDirectories { get; set; } = new();

    /// <summary>快捷启动区已固定的程序。</summary>
    public List<ShortcutItem> QuickLaunchItems { get; set; } = new();

    /// <summary>固定到顶部的应用（应用程序视图的"已固定"区）。</summary>
    public List<PinnedApp> PinnedApps { get; set; } = new();

    /// <summary>本工具的使用历史与累计次数；展示数量由面板限制。</summary>
    public List<RecentApp> RecentApps { get; set; } = new();

    /// <summary>从常用区移除的系统入口；不删除 Windows 的历史记录。</summary>
    public List<string> HiddenSystemRecentApps { get; set; } = new();

    internal static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DesktopOrganizer", "appsettings.json");

    private string _settingsPath = SettingsPath;

    private static readonly object SaveLock = new();
    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };
    private readonly object _saveQueueLock = new();
    private PendingSave? _pendingSave;
    private Task _saveWorker = Task.CompletedTask;
    private bool _saveWorkerRunning;
    private bool _preserveBackup;
    private bool _savingBlocked;
    public static event Action<string>? PersistenceFailed;

    private sealed record PendingSave(AppSettings Snapshot, List<TaskCompletionSource<bool>> Completions);

    [JsonIgnore]
    public string? LastSaveError { get; private set; }

    public static AppSettings Load() =>
        Load(SettingsPath, Path.Combine(AppContext.BaseDirectory, "appsettings.json"));

    internal static AppSettings Load(string settingsPath, string legacySettingsPath)
    {
        // 用户目录中的主文件或备份一旦存在，就不再读取程序目录里的旧配置。
        var sourcePath = File.Exists(settingsPath) || File.Exists(settingsPath + ".bak")
            ? settingsPath : legacySettingsPath;
        AppSettings settings;
        try
        {
            if (!File.Exists(sourcePath) && !File.Exists(sourcePath + ".bak"))
            {
                var defaults = new AppSettings { _settingsPath = settingsPath };
                _ = defaults.SaveAsync();
                return defaults;
            }

            settings = ReadSettings(sourcePath);
        }
        catch (Exception ex)
        {
            try
            {
                settings = ReadSettings(sourcePath + ".bak");
                settings._preserveBackup = true;
                PersistenceFailed?.Invoke($"配置读取失败，已从备份恢复：{ex.Message}");
            }
            catch
            {
                PersistenceFailed?.Invoke($"配置及备份无法读取，暂用默认设置。本次运行暂停保存，以保护原文件：{ex.Message}");
                return new AppSettings { _settingsPath = settingsPath, _savingBlocked = true };
            }
        }

        settings._settingsPath = settingsPath;
        if (!string.Equals(sourcePath, settingsPath, StringComparison.OrdinalIgnoreCase))
            _ = settings.SaveAsync(); // 保留旧文件，后续仅向用户目录写入。
        return settings;
    }

    private static AppSettings ReadSettings(string path)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path))
            ?? throw new JsonException("配置内容为空。");
        if (settings.Shortcuts is null || settings.DirectoryGroups is null
            || settings.UserDirectories is null || settings.QuickLaunchItems is null
            || settings.PinnedApps is null || settings.RecentApps is null
            || settings.HiddenSystemRecentApps is null
            || settings.HiddenSystemRecentApps.Any(string.IsNullOrWhiteSpace)
            || settings.Shortcuts.Any(x => x is null)
            || settings.DirectoryGroups.Any(x => x is null)
            || settings.UserDirectories.Any(x => x is null)
            || settings.QuickLaunchItems.Any(x => x is null)
            || settings.PinnedApps.Any(x => x is null)
            || settings.RecentApps.Any(x => x is null))
            throw new JsonException("配置中的列表或列表项目不能为 null。");
        if (settings.AccentPreferenceVersion < 1)
        {
            settings.ThemeColor = "#FFFFFF";
            settings.UseSystemAccent = false;
            settings.AccentPreferenceVersion = 1;
        }
        return settings;
    }

    /// <summary>兼容需要立即确认落盘的调用；界面交互应使用 SaveAsync。</summary>
    public bool Save() => SaveAsync().GetAwaiter().GetResult();

    /// <summary>
    /// 调用线程只复制纯配置，后台合并短时间修改并串行落盘。
    /// 不能让工作线程直接枚举 UI 仍在修改的 List 或读取 WPF 图像。
    /// 返回值为实际写盘结果，而不是入队成功。
    /// </summary>
    public Task<bool> SaveAsync()
    {
        AppSettings snapshot;
        try { snapshot = CaptureSnapshot(); }
        catch (Exception ex)
        {
            ReportSaveFailure(ex.Message);
            return Task.FromResult(false);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_saveQueueLock)
        {
            if (_pendingSave is null)
                _pendingSave = new PendingSave(snapshot, new List<TaskCompletionSource<bool>> { completion });
            else
            {
                // 最新快照已包含此前修改；共享本次实际落盘结果，避免每个设置动作各刷一次磁盘。
                _pendingSave.Completions.Add(completion);
                _pendingSave = _pendingSave with { Snapshot = snapshot };
            }
            if (!_saveWorkerRunning)
            {
                _saveWorkerRunning = true;
                _saveWorker = Task.Run(ProcessPendingSavesAsync);
            }
        }
        return completion.Task;
    }

    /// <summary>退出前等待队列中已提交的修改落盘；工作线程不依赖 UI Dispatcher。</summary>
    public Task FlushPendingSavesAsync()
    {
        lock (_saveQueueLock) return _saveWorker;
    }

    private AppSettings CaptureSnapshot() => new()
    {
        ExperimentalTaskbarEmbed = ExperimentalTaskbarEmbed,
        RunningDockEnabled = RunningDockEnabled,
        AutoStart = AutoStart,
        HotKeyEnabled = HotKeyEnabled,
        HotKeyCombo = HotKeyCombo,
        MainPanelHotKeyEnabled = MainPanelHotKeyEnabled,
        MainPanelHotKeyCombo = MainPanelHotKeyCombo,
        ClipboardHotKeyEnabled = ClipboardHotKeyEnabled,
        ClipboardHotKeyCombo = ClipboardHotKeyCombo,
        ThemeColor = ThemeColor,
        AccentPreferenceVersion = AccentPreferenceVersion,
        ThemeMode = ThemeMode,
        PanelAppearance = PanelAppearance,
        UseSystemAccent = UseSystemAccent,
        PerfLog = PerfLog,
        TaskbarIconStyle = TaskbarIconStyle,
        TaskbarIconPath = TaskbarIconPath,
        PanelOpacity = PanelOpacity,
        DockPinned = DockPinned,
        WeatherUseDeviceLocation = WeatherUseDeviceLocation,
        WeatherManualPlace = WeatherManualPlace,
        WeatherLastPlace = WeatherLastPlace,
        Shortcuts = Shortcuts.Select(item => new ShortcutItem { Name = item.Name, TargetPath = item.TargetPath }).ToList(),
        DirectoryGroups = DirectoryGroups.Select(item => new DirectoryGroupConfig { Path = item.Path, DisplayName = item.DisplayName }).ToList(),
        UserDirectories = UserDirectories.Select(item => new UserDirectory
        {
            Id = item.Id, Name = item.Name, Path = item.Path, IsBuiltin = item.IsBuiltin,
        }).ToList(),
        QuickLaunchItems = QuickLaunchItems.Select(item => new ShortcutItem { Name = item.Name, TargetPath = item.TargetPath }).ToList(),
        PinnedApps = PinnedApps.Select(item => new PinnedApp { Name = item.Name, ExePath = item.ExePath }).ToList(),
        RecentApps = RecentApps.Select(item => new RecentApp
        {
            Name = item.Name, ExePath = item.ExePath, LastUsed = item.LastUsed, LaunchCount = item.LaunchCount,
        }).ToList(),
        HiddenSystemRecentApps = HiddenSystemRecentApps.ToList(),
    };

    private async Task ProcessPendingSavesAsync()
    {
        while (true)
        {
            await Task.Delay(100).ConfigureAwait(false);
            PendingSave pending;
            lock (_saveQueueLock)
            {
                pending = _pendingSave!;
                _pendingSave = null;
            }
            var saved = WriteSnapshot(pending.Snapshot);
            foreach (var completion in pending.Completions) completion.TrySetResult(saved);
            lock (_saveQueueLock)
            {
                if (_pendingSave is not null) continue;
                _saveWorkerRunning = false;
                return;
            }
        }
    }

    private void ReportSaveFailure(string message)
    {
        LastSaveError = message;
        try { PersistenceFailed?.Invoke($"设置未保存到磁盘：{message}"); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"显示配置保存错误失败：{ex}"); }
    }

    /// <summary>同目录临时写入、刷新磁盘后替换，保留上一次配置。</summary>
    private bool WriteSnapshot(AppSettings snapshot)
    {
        lock (SaveLock)
        {
            string? temporaryPath = null;
            try
            {
                if (_savingBlocked)
                    throw new IOException("原配置无法读取，本次运行已暂停保存，请先检查配置文件及备份。");

                var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, SaveOptions);
                Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
                temporaryPath = _settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(json);
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(_settingsPath))
                {
                    // 恢复后的首次保存保留有效 .bak，把损坏主文件另存一份。
                    var backupPath = _preserveBackup
                        ? _settingsPath + ".corrupt." + Guid.NewGuid().ToString("N")
                        : _settingsPath + ".bak";
                    File.Replace(temporaryPath, _settingsPath, backupPath);
                }
                else
                {
                    File.Move(temporaryPath, _settingsPath);
                }

                _preserveBackup = false;
                LastSaveError = null;
                return true;
            }
            catch (Exception ex)
            {
                ReportSaveFailure(ex.Message);
                return false;
            }
            finally
            {
                if (temporaryPath is not null)
                {
                    try { File.Delete(temporaryPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
