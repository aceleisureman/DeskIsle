using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace DesktopOrganizer.Models;

/// <summary>左侧导航分类。</summary>
public sealed class NavigationCategory : INotifyPropertyChanged
{
    private string _key = string.Empty;
    private string _displayName = string.Empty;
    private string _iconGlyph = string.Empty;
    private string _targetPath = string.Empty;
    private bool _isSelected;

    public string Key
    {
        get => _key;
        set => SetField(ref _key, value);
    }

    public string DisplayName
    {
        get => _displayName;
        set => SetField(ref _displayName, value);
    }

    /// <summary>Segoe MDL2 Assets 图标字符（如 📁）。</summary>
    public string IconGlyph
    {
        get => _iconGlyph;
        set => SetField(ref _iconGlyph, value);
    }

    public string TargetPath
    {
        get => _targetPath;
        set => SetField(ref _targetPath, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>快捷启动图标项。</summary>
public sealed class ShortcutItem : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _targetPath = string.Empty;
    private ImageSource? _icon;

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public string TargetPath
    {
        get => _targetPath;
        set => SetField(ref _targetPath, value);
    }

    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set => SetField(ref _icon, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>快捷目录分组配置（用户添加的监控路径）。</summary>
public sealed class DirectoryGroupConfig
{
    public string Path { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>快捷目录分组（运行时扫描结果）。</summary>
public sealed class DirectoryGroup : INotifyPropertyChanged
{
    private string _displayName = string.Empty;
    private string _path = string.Empty;
    private bool _isLoading = true;

    public string DisplayName
    {
        get => _displayName;
        set => SetField(ref _displayName, value);
    }

    public string Path
    {
        get => _path;
        set => SetField(ref _path, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        set => SetField(ref _isLoading, value);
    }

    [JsonIgnore]
    public ObservableCollection<DirectoryEntry> Entries { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>右侧栏目录按钮（内置或自定义）。</summary>
public sealed class UserDirectory : INotifyPropertyChanged
{
    private string _id = string.Empty;
    private string _name = string.Empty;
    private string _path = string.Empty;
    private bool _isBuiltin;
    private bool _isActive;

    public string Id
    {
        get => _id;
        set => SetField(ref _id, value);
    }

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    /// <summary>目录物理路径（内置桌面/下载/应用程序/快捷启动可为空）。</summary>
    public string Path
    {
        get => _path;
        set => SetField(ref _path, value);
    }

    /// <summary>内置目录不可删除。</summary>
    public bool IsBuiltin
    {
        get => _isBuiltin;
        set => SetField(ref _isBuiltin, value);
    }

    /// <summary>当前是否激活（紫色左边条）。</summary>
    [JsonIgnore]
    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>扫描到的已安装程序。</summary>
public sealed class InstalledApp
{
    public string Name { get; set; } = string.Empty;
    /// <summary>启动入口，优先保留 .lnk；属性名兼容已有配置。</summary>
    public string? ExePath { get; set; }
    /// <summary>系统应用目录提供的 AppUserModelID。</summary>
    [JsonIgnore]
    public string? AppUserModelId { get; set; }
    /// <summary>快捷方式的目标，用于识别多入口歧义。</summary>
    [JsonIgnore]
    public string? UsageTargetPath { get; set; }
    [JsonIgnore]
    public bool CanMatchUsageTarget { get; set; }
    [JsonIgnore]
    public ImageSource? Icon { get; set; }
}

/// <summary>固定应用（用户手动固定到顶部的应用）。</summary>
public sealed class PinnedApp
{
    public string Name { get; set; } = string.Empty;
    public string? ExePath { get; set; }
    [JsonIgnore]
    public ImageSource? Icon { get; set; }
}

/// <summary>最近使用记录。</summary>
public sealed class RecentApp : INotifyPropertyChanged
{
    public string Name { get; set; } = string.Empty;
    public string? ExePath { get; set; }
    public DateTime LastUsed { get; set; } = DateTime.Now;
    [JsonIgnore]
    public DateTime? SystemLastUsed { get; set; }
    [JsonIgnore]
    public DateTime DisplayLastUsed => SystemLastUsed ?? LastUsed;
    [JsonIgnore]
    public string HistorySourceLabel => SystemLastUsed.HasValue ? "Windows 使用记录" : "工具内启动记录";
    [JsonIgnore]
    public string LastUsedText => DisplayLastUsed.ToString("yyyy-MM-dd HH:mm:ss");
    /// <summary>本工具成功提交启动请求的累计次数；旧记录不补造历史次数。</summary>
    public long LaunchCount { get; set; }
    [JsonIgnore]
    public long UsageCount { get; set; }
    [JsonIgnore]
    public bool IsSystemUsage { get; set; }
    [JsonIgnore]
    public string UsageLabel => IsSystemUsage ? $"系统参考次数 {UsageCount:N0} 次"
        : UsageCount > 0 ? $"本工具启动 {UsageCount:N0} 次" : "工具内历史次数未记录";
    [JsonIgnore]
    public IReadOnlyList<DesktopOrganizer.Core.SystemUsageEvidence> SystemEvidence { get; set; }
        = Array.Empty<DesktopOrganizer.Core.SystemUsageEvidence>();
    [JsonIgnore]
    public string HistoryDetails
    {
        get
        {
            if (!SystemLastUsed.HasValue) return "仅依据本工具成功提交的启动请求，不计入 Windows 系统排序。";
            var source = SystemEvidence.OrderByDescending(e => e.LastUsedUtc).FirstOrDefault();
            var summary = "Windows UserAssist v5（72 字节）。按最后使用时间排序，系统参考次数用于同时间记录的排序。";
            if (LaunchCount > 0) summary += $" 本工具另有 {LaunchCount:N0} 次启动，单独计数。";
            if (source is null) return summary;
            return $"{summary}\n合并 {SystemEvidence.Count} 条系统记录，以下为最新时间的来源：\n"
                + $"{source.RegistryPath}\n原始值名（ROT13）：{source.ValueName}\n解码入口：{source.Identity}\n"
                + $"记录时间（UTC）：{source.LastUsedUtc:yyyy-MM-dd HH:mm:ss}；该条参考次数：{source.Count:N0}";
        }
    }
    [JsonIgnore]
    public string CompactUsageLabel => UsageCount > 0 ? $"使用 {UsageCount:N0} 次" : TimeAgo;
    private ImageSource? _icon;
    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value)) return;
            _icon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    [JsonIgnore]
    public string TimeAgo => GetTimeAgo(DisplayLastUsed);

    internal void RefreshTimeLabels()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeAgo)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CompactUsageLabel)));
    }

    private static string GetTimeAgo(DateTime time)
    {
        var span = DateTime.Now - time;
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays} 天前";
        return time.ToString("MM-dd");
    }
}

/// <summary>常用程序的虚拟化行，尾行保留完整列数。</summary>
public sealed record RecentAppRow(IReadOnlyList<RecentApp> Apps, int Columns);

/// <summary>A-Z 分组的应用列表。</summary>
public sealed class AppGroup
{
    public string GroupKey { get; set; } = string.Empty;  // "#", "A", "B", ...
    public bool ShowHeader { get; set; } = true;
    public ObservableCollection<InstalledApp> Apps { get; } = new();
}

/// <summary>目录条目的 A-Z 分组。</summary>
public sealed class DirectoryEntryGroup
{
    public string GroupKey { get; set; } = string.Empty;
    public bool ShowHeader { get; set; } = true;
    public ObservableCollection<DirectoryEntry> Entries { get; } = new();
}

/// <summary>目录分组下的一级子目录/文件条目。</summary>
public sealed class DirectoryEntry : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _fullPath = string.Empty;
    private ImageSource? _icon;
    private bool _isDirectory;

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public string FullPath
    {
        get => _fullPath;
        set => SetField(ref _fullPath, value);
    }

    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set => SetField(ref _icon, value);
    }

    public bool IsDirectory
    {
        get => _isDirectory;
        set => SetField(ref _isDirectory, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
