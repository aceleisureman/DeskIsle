using Microsoft.Win32;

namespace DesktopOrganizer.Services;

/// <summary>开机自启：管理当前用户注册表 Run 项。</summary>
internal sealed class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DesktopOrganizer";

    /// <summary>当前 exe 是否已注册自启（比对值，避免 exe 移动或值被改动后误判）。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string value
                   && !string.IsNullOrWhiteSpace(value)
                   && string.Equals(value, SelfPath(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>设置或移除自启项。返回是否成功。</summary>
    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;

            if (enabled)
            {
                key.SetValue(ValueName, SelfPath());
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SelfPath()
    {
        var path = Environment.ProcessPath;
        return string.IsNullOrWhiteSpace(path) ? string.Empty : $"\"{path}\"";
    }
}
