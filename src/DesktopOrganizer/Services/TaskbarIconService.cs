using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DesktopOrganizer.Services;

/// <summary>任务栏入口图标样式。</summary>
public enum TaskbarIconStyle
{
    /// <summary>圆角瓦片 + 品牌橙强调块（默认）。</summary>
    Tiles,

    /// <summary>三条递减胶囊（整理归位）。</summary>
    Stack,

    /// <summary>品牌橙底盘 + 白色瓦片。</summary>
    Brand,
}

/// <summary>
/// 任务栏入口图标服务。
/// <para>
/// 职责：
/// 1) 跟随任务栏明暗主题切换图标前景色；
/// 2) 支持运行时「注入」外部图标：把 <c>taskbar-icon.png/.ico</c> 放到 exe 同级
///    <c>Assets</c> 目录，或在 appsettings.json 里写 <c>TaskbarIconPath</c>，
///    文件一改即热重载（约 250ms 防抖），无需重启、无需重新编译；
/// 3) 把当前图标作为真实 Win32 窗口图标下发（WM_SETICON + SetClassLongPtr），
///    使 Alt-Tab / 任务视图 / 任何 shell 表面拿到同一枚图标。
/// </para>
/// 这是「图标注入」的宿主侧实现：不注入 explorer.exe，只作用于本进程窗口。
/// </summary>
internal sealed class TaskbarIconService : IDisposable
{
    private const string OverrideBaseName = "taskbar-icon";

    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _themePoll;
    private readonly DispatcherTimer _reloadDebounce;

    private FileSystemWatcher? _watcher;
    private string? _watchedPath;

    /// <summary>图标（样式/主题/外部图）发生变化时触发。</summary>
    public event Action? Changed;

    public bool IsLightTaskbar { get; private set; }

    public ImageSource? OverrideImage { get; private set; }

    public string? OverridePath { get; private set; }

    public TaskbarIconStyle Style { get; private set; } = TaskbarIconStyle.Tiles;

    /// <summary>当前图标来源的可读描述（写日志 / 右键菜单提示用）。</summary>
    public string Status { get; private set; } = "内置矢量标记";

    public TaskbarIconService(AppSettings settings, Dispatcher dispatcher)
    {
        _settings = settings;
        _dispatcher = dispatcher;

        _themePoll = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _themePoll.Tick += (_, _) => PollTheme();

        _reloadDebounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _reloadDebounce.Tick += (_, _) =>
        {
            _reloadDebounce.Stop();
            Reload();
        };

        Style = ParseStyle(settings.TaskbarIconStyle);
        IsLightTaskbar = DetectLightTaskbar();
        ResolveOverride();
        _themePoll.Start();
    }

    public static TaskbarIconStyle ParseStyle(string? raw)
        => Enum.TryParse<TaskbarIconStyle>(raw, ignoreCase: true, out var parsed) ? parsed : TaskbarIconStyle.Tiles;

    /// <summary>切换样式并持久化。</summary>
    public void SetStyle(TaskbarIconStyle style)
    {
        Style = style;
        _settings.TaskbarIconStyle = style.ToString();
        _ = _settings.SaveAsync();
        Reload();
    }

    /// <summary>重新解析主题与外部图标（右键「重载图标」走这里）。</summary>
    public void Reload()
    {
        try
        {
            IsLightTaskbar = DetectLightTaskbar();
            ResolveOverride();
            Changed?.Invoke();
        }
        catch
        {
            // 图标失败不影响主功能
        }
    }

    private void PollTheme()
    {
        var light = DetectLightTaskbar();
        if (light == IsLightTaskbar)
        {
            return;
        }

        IsLightTaskbar = light;
        Changed?.Invoke();
    }

    /// <summary>SystemUsesLightTheme：1 = 浅色任务栏（图标需用深色前景）。</summary>
    private static bool DetectLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    private void ResolveOverride()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_settings.TaskbarIconPath))
        {
            try
            {
                candidates.Add(Environment.ExpandEnvironmentVariables(_settings.TaskbarIconPath));
            }
            catch
            {
                // 路径变量非法时忽略
            }
        }

        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        candidates.Add(Path.Combine(assets, OverrideBaseName + ".png"));
        candidates.Add(Path.Combine(assets, OverrideBaseName + ".ico"));

        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            var image = TryLoadImage(candidate);
            if (image is null)
            {
                continue;
            }

            OverrideImage = image;
            OverridePath = candidate;
            Status = "外部注入：" + Path.GetFileName(candidate);
            Watch(candidate);
            return;
        }

        OverrideImage = null;
        OverridePath = null;
        Status = "内置矢量标记";
        Watch(Path.Combine(assets, OverrideBaseName + ".png"));
    }

    private void Watch(string path)
    {
        var directory = Path.GetDirectoryName(path);
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName) || !Directory.Exists(directory))
        {
            DisposeWatcher();
            return;
        }

        if (_watcher is not null && string.Equals(_watchedPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        DisposeWatcher();
        try
        {
            _watcher = new FileSystemWatcher(directory, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite
                    | NotifyFilters.FileName
                    | NotifyFilters.Size
                    | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnIconFileTouched;
            _watcher.Created += OnIconFileTouched;
            _watcher.Deleted += OnIconFileTouched;
            _watcher.Renamed += OnIconFileTouched;
            _watchedPath = path;
        }
        catch
        {
            DisposeWatcher();
        }
    }

    private void OnIconFileTouched(object sender, FileSystemEventArgs e)
    {
        // 设计器保存文件会连发多次事件，防抖后统一重载
        _dispatcher.BeginInvoke(new Action(() =>
        {
            _reloadDebounce.Stop();
            _reloadDebounce.Start();
        }));
    }

    private static ImageSource? TryLoadImage(string path)
    {
        try
        {
            if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                using var icon = new System.Drawing.Icon(path);
                using var bitmap = icon.ToBitmap();
                using var buffer = new MemoryStream();
                bitmap.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
                buffer.Position = 0;
                return Decode(buffer);
            }

            using var stream = File.OpenRead(path);
            return Decode(stream);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? Decode(Stream stream)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void DisposeWatcher()
    {
        if (_watcher is null)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnIconFileTouched;
            _watcher.Created -= OnIconFileTouched;
            _watcher.Deleted -= OnIconFileTouched;
            _watcher.Renamed -= OnIconFileTouched;
            _watcher.Dispose();
        }
        catch
        {
            // ignore
        }

        _watcher = null;
        _watchedPath = null;
    }

    public void Dispose()
    {
        _themePoll.Stop();
        _reloadDebounce.Stop();
        DisposeWatcher();
        Changed = null;
    }
}
