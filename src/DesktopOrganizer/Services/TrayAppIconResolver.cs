using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Native;
using Microsoft.Win32;

namespace DesktopOrganizer.Services;

/// <summary>每个托盘监听器串行解析自己的快照。后台只接收值数据和冻结的图标。</summary>
internal sealed class TrayAppIconResolver
{
    internal readonly record struct Target(string Key, string Name, Rectangle? VisibleBounds);
    internal readonly record struct App(string Path, string? DisplayName, BitmapSource? Icon);
    internal sealed record Resolution(Dictionary<string, BitmapSource> Icons, Dictionary<string, Guid> Ids);
    private sealed record Registration(string Path, string Tooltip, Guid IconId);
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, (BitmapSource? Icon, int Requested, long Expires)> _cache = new(IgnoreCase);
    private List<Registration> _registrations = new();
    private long _reloadAt;

    internal Resolution Resolve(Target[] targets, App[] apps, bool reload, int targetPixels)
    {
        var com = CoInitializeEx(IntPtr.Zero, 0);
        try
        {
            if (reload || Environment.TickCount64 >= _reloadAt)
            {
                _registrations = ReadRegistrations();
                _reloadAt = Environment.TickCount64 + 15_000;
                if (reload) _cache.Clear();
            }

            var aliases = new Dictionary<string, string?>(IgnoreCase);
            var dockIcons = new Dictionary<string, BitmapSource>(IgnoreCase);
            var locations = new Dictionary<string, string?>(StringComparer.Ordinal);
            var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
            var owners = new Dictionary<Guid, string?>();
            foreach (var app in apps)
            {
                AddNames(aliases, app.Path, app.DisplayName);
                if (app.Icon is { IsFrozen: true } icon && SizeOf(icon) > SizeOf(dockIcons.GetValueOrDefault(app.Path)) && IsUsable(icon))
                    dockIcons[app.Path] = icon;
            }
            foreach (var registration in _registrations)
            {
                var (path, tooltip, id) = registration;
                AddNames(aliases, path, tooltip);
                if (id == Guid.Empty) continue;
                if (!owners.TryAdd(id, path) && !IgnoreCase.Equals(owners[id], path)) owners[id] = null;
            }
            var visible = targets.Where(target => target.VisibleBounds.HasValue).ToArray();
            foreach (var (id, path) in owners)
            {
                // 同一 GUID 只查询一次。跨路径注册或重叠按钮没有可靠对应关系，保留原图。
                if (visible.Length == 0 || GetIconCenter(id) is not { } center) continue;
                var matches = visible.Where(target => target.VisibleBounds is { } bounds && bounds.Contains(center)).ToArray();
                foreach (var target in matches)
                {
                    if (path is null || matches.Length != 1)
                    {
                        locations[target.Key] = null;
                        ids[target.Key] = Guid.Empty;
                    }
                    else
                    {
                        AddUnique(locations, target.Key, path);
                        if (!ids.TryAdd(target.Key, id) && ids[target.Key] != id) ids[target.Key] = Guid.Empty;
                    }
                }
            }

            var result = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
            var resolved = new Dictionary<string, BitmapSource?>(IgnoreCase);
            foreach (var target in targets)
            {
                // 多个标识落在同一个按钮时，保留托盘原图并交由点击流程核对实时元素。
                if (ids.TryGetValue(target.Key, out var id) && id == Guid.Empty) continue;
                if (!locations.TryGetValue(target.Key, out var path)) path = MatchName(aliases, target.Name);
                if (path is null) continue;
                if (!resolved.TryGetValue(path, out var icon))
                {
                    icon = dockIcons.GetValueOrDefault(path);
                    // 同一应用可能有多枚托盘图标，本轮共用一次资源选择和失败结果。
                    if (SizeOf(icon) < targetPixels)
                    {
                        var extracted = ReadIcon(path, targetPixels);
                        if (SizeOf(extracted) > SizeOf(icon)) icon = extracted;
                    }
                    resolved[path] = icon;
                }
                if (icon is not null) result[target.Key] = icon;
            }
            return new Resolution(result, ids);
        }
        finally { if (com >= 0) CoUninitialize(); }
    }

    private static int SizeOf(BitmapSource? icon) => icon is null ? 0 : Math.Min(icon.PixelWidth, icon.PixelHeight);

    private BitmapSource? ReadIcon(string path, int targetPixels)
    {
        var now = Environment.TickCount64;
        if (_cache.TryGetValue(path, out var cached) && cached.Expires > now
            && (cached.Requested >= targetPixels || SizeOf(cached.Icon) >= targetPixels)) return cached.Icon;
        BitmapSource? icon = null;
        try
        {
            icon = AppIconFrames.Normalize(SystemStartAppCatalog.GetIcon(path)) as BitmapSource;
            if (!IsUsable(icon)) icon = null;
            // 按裁掉透明边距后的实际尺寸比较，系统大图可能只有角落里的一枚小图。
            if (SizeOf(icon) < targetPixels)
            {
                var jumbo = ShellFolderIcons.ForPath(path, targetSize: 256) as BitmapSource;
                if (SizeOf(jumbo) > SizeOf(icon) && IsUsable(jumbo)) icon = jumbo;
            }
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException
            or NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException or OverflowException)
        {
            // 单个程序的资源损坏只影响该路径，其余应用继续解析。
            TrayEventLog.Mark("glyph.path.failed", ex.GetType().Name);
        }
        if (_cache.Count >= 128 && !_cache.ContainsKey(path)) _cache.Remove(_cache.MinBy(pair => pair.Value.Expires).Key);
        _cache[path] = (icon, targetPixels, now + (icon is null ? 15_000 : 300_000));
        return icon;
    }

    private static bool IsUsable(BitmapSource? icon) =>
        icon is { IsFrozen: true, PixelWidth: >= 24, PixelHeight: >= 24 } && AppIconPixels.Inspect(icon).Visible;

    private static void AddUnique(Dictionary<string, string?> map, string key, string path)
    {
        // 同名的不同程序保持歧义，避免由注册表或窗口的枚举顺序决定图标。
        if (!map.TryAdd(key, path) && !IgnoreCase.Equals(map[key], path)) map[key] = null;
    }

    private static string Normalize(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void AddNames(Dictionary<string, string?> aliases, string path, string? name)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (stem.Length >= 2) AddUnique(aliases, stem, path);
        if (string.IsNullOrWhiteSpace(name)) return;
        var full = Normalize(name);
        AddUnique(aliases, full, path);
        // 记录首行或明确分隔的程序名，保留名称内部的空格和连字符。
        var end = name.IndexOfAny(['\r', '\n', ':', '：', '(', '（', '—', '|']);
        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        if (dash >= 0 && (end < 0 || dash < end)) end = dash;
        var head = end >= 0 ? Normalize(name[..end]) : full;
        if (head.Length >= 2 && head != full) AddUnique(aliases, head, path);
        // 提示里记的可能是上一次安装的版本。只去除独立的版本号，保留产品名称里的数字。
        for (var i = head.IndexOf(' '); i >= 0; i = head.IndexOf(' ', i + 1))
        {
            var token = head.AsSpan(i + 1);
            var space = token.IndexOf(' ');
            if (space >= 0) token = token[..space];
            if (token.Length > 0 && token[0] is 'v' or 'V') token = token[1..];
            if (i < 2 || !Version.TryParse(token, out _)) continue;
            AddUnique(aliases, head[..i], path);
            break;
        }
    }

    private static string? MatchName(Dictionary<string, string?> aliases, string name)
    {
        var text = Normalize(name);
        if (aliases.TryGetValue(text, out var exact)) return exact;
        // 产品名可能含空格。只把状态分隔符和独立版本号当成名称边界。
        for (var i = text.Length - 1; i >= 2; i--)
        {
            if (text[i] == ' ')
            {
                var token = text.AsSpan(i + 1);
                if (!token.StartsWith("- ", StringComparison.Ordinal))
                {
                    var end = token.IndexOf(' ');
                    if (end >= 0) token = token[..end];
                    if (token.Length > 0 && token[0] is 'v' or 'V') token = token[1..];
                    if (!Version.TryParse(token, out _)) continue;
                }
            }
            else if (text[i] is not (':' or '：' or '(' or '（' or '—' or '|')) continue;
            if (aliases.TryGetValue(text[..i].TrimEnd(), out var path)) return path;
        }
        return null;
    }

    private static List<Registration> ReadRegistrations()
    {
        var registrations = new List<Registration>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is null) return registrations;
            foreach (var key in root.GetSubKeyNames())
            {
                try
                {
                    using var item = root.OpenSubKey(key);
                    if (item?.GetValue("ExecutablePath") is not string raw) continue;
                    var path = SystemAppUsageReader.NormalizeIdentity(raw.Trim().Trim('"'));
                    if (path is null || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                        || !File.Exists(path)) continue;
                    var tooltip = item.GetValue("InitialTooltip") as string ?? "";
                    var id = item.GetValue("IconGuid") switch
                    {
                        byte[] { Length: 16 } bytes => new Guid(bytes),
                        string value when Guid.TryParse(value, out var guid) => guid,
                        _ => Guid.Empty,
                    };
                    registrations.Add(new Registration(path, tooltip, id));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                    or System.Security.SecurityException or ExternalException or NotSupportedException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            TrayEventLog.Mark("glyph.registry", ex.GetType().Name);
        }
        return registrations;
    }

    internal static Point? GetIconCenter(Guid id)
    {
        var identifier = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), IconId = id };
        if (Shell_NotifyIconGetRect(ref identifier, out var rect) != 0
            || rect.Right <= rect.Left || rect.Bottom <= rect.Top) return null;
        return new Point(rect.Left + (rect.Right - rect.Left) / 2, rect.Top + (rect.Bottom - rect.Top) / 2);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public Guid IconId;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeMethods.RECT rect);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint mode);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
