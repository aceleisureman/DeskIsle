using DesktopOrganizer.Core;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopOrganizer.Services;

/// <summary>只读当前用户的 UserAssist；这是参考记录，不是所有进程的完整启动审计。
/// 仅接受已知的 Version 5 / 72 字节布局，未知格式直接跳过。
/// </summary>
internal static class SystemAppUsageReader
{
    internal sealed record Usage(long Count, DateTime LastUsed)
    {
        public IReadOnlyList<SystemUsageEvidence> Evidence { get; init; } = Array.Empty<SystemUsageEvidence>();
    }

    internal sealed record Snapshot(Dictionary<string, Usage> Records, string Status);

    // 保留只取记录的入口，供匹配检查和已有调用使用。
    internal static Dictionary<string, Usage> Read() => ReadSnapshot().Records;

    internal static Snapshot ReadSnapshot()
    {
        var result = new Dictionary<string, Usage>(StringComparer.OrdinalIgnoreCase);
        var utcNow = DateTime.UtcNow;
        var unreadable = false;
        var supportedCategories = 0;
        var unsupportedCategories = 0;
        try
        {
            using var advanced = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", writable: false);
            if (advanced?.GetValue("Start_TrackProgs") is int tracking && tracking == 0)
                return new Snapshot(result, "Windows 已关闭应用启动跟踪；当前仅显示工具内启动记录。");

            using var root = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist", writable: false);
            if (root is null) return new Snapshot(result, "Windows 暂无 UserAssist 使用记录；工具内记录作为补充。");

            // 可执行文件与快捷方式。其他类别（窗口焦点等）不作为打开次数。
            foreach (var category in new[]
            {
                "{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}",
                "{F4E57C4B-2036-45F0-A9AB-443BCFE33D9F}"
            })
            {
                try
                {
                    using var group = root.OpenSubKey(category, writable: false);
                    if (group is null) continue;
                    if (group.GetValue("Version") is not int version || version != 5)
                    {
                        unsupportedCategories++;
                        continue;
                    }
                    supportedCategories++;
                    using var entries = group.OpenSubKey("Count", writable: false);
                    if (entries is null) continue;
                    foreach (var name in entries.GetValueNames())
                    {
                        try
                        {
                            if (entries.GetValue(name) is not byte[] bytes
                                || !UserAssistRecord.TryParse(version, bytes, utcNow, out var record)) continue;
                            var count = record!.Count;
                            var lastUsed = record.LastUsedUtc.ToLocalTime();
                            var path = DecodePath(name);
                            if (path is null) continue;
                            var evidence = new SystemUsageEvidence(entries.Name, name, path, count, record.LastUsedUtc);
                            if (result.TryGetValue(path, out var previous))
                            {
                                // 相同入口的重复记录取最大次数和最新时间，不相加。
                                result[path] = new Usage(Math.Max(previous.Count, count),
                                    previous.LastUsed > lastUsed ? previous.LastUsed : lastUsed)
                                { Evidence = previous.Evidence.Append(evidence).ToArray() };
                            }
                            else result[path] = new Usage(count, lastUsed) { Evidence = new[] { evidence } };
                        }
                        catch (Exception ex) when (IsReadFailure(ex)) { unreadable = true; }
                    }
                }
                catch (Exception ex) when (IsReadFailure(ex)) { unreadable = true; }
            }
        }
        catch (Exception ex) when (IsReadFailure(ex)) { unreadable = true; }

        var status = result.Count > 0
            ? "按 Windows UserAssist 最后使用时间降序；工具内记录列在末尾。"
            : unreadable ? "Windows 使用记录读取失败；当前仅显示工具内启动记录。"
            : supportedCategories == 0 && unsupportedCategories > 0
                ? "当前 Windows 使用记录格式尚未支持；工具内记录作为补充。"
                : "Windows 暂无可匹配的使用记录；工具内记录作为补充。";
        if (result.Count > 0 && (unreadable || unsupportedCategories > 0))
            status += " 部分系统记录未读取。";
        return new Snapshot(result, status);
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException
        or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException;

    private static string? DecodePath(string encoded)
    {
        var chars = encoded.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            chars[i] = c is >= 'a' and <= 'z' ? (char)('a' + (c - 'a' + 13) % 26)
                : c is >= 'A' and <= 'Z' ? (char)('A' + (c - 'A' + 13) % 26) : c;
        }
        return NormalizeIdentity(new string(chars));
    }

    /// <summary>路径展开已知目录；应用 ID 保留原值，由 AppsFolder 精确匹配后使用。</summary>
    internal static string? NormalizeIdentity(string identity)
    {
        if (string.IsNullOrWhiteSpace(identity) || identity.Any(char.IsControl)) return null;
        var path = Environment.ExpandEnvironmentVariables(identity);
        if (!Path.IsPathFullyQualified(path) && !path.Contains('\\') && !path.Contains('/') && !path.Contains(':'))
            return path;
        if (path.StartsWith('{'))
        {
            var end = path.IndexOf('}');
            if (end < 0 || !Guid.TryParse(path[..(end + 1)], out var folderId)) return null;
            IntPtr pointer = IntPtr.Zero;
            try
            {
                // DONT_VERIFY：不访问可能已离线的已知目录。
                if (SHGetKnownFolderPath(ref folderId, 0x4000, IntPtr.Zero, out pointer) != 0) return null;
                var folder = Marshal.PtrToStringUni(pointer);
                if (string.IsNullOrWhiteSpace(folder)) return null;
                path = Path.Combine(folder, path[(end + 1)..].TrimStart(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            finally
            {
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            }
        }

        // 绝对路径只接受程序和快捷方式；其他 ID 仅在系统应用目录中精确匹配。
        if (!Path.IsPathFullyQualified(path)) return null;
        var extension = Path.GetExtension(path);
        if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.GetFullPath(path);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
