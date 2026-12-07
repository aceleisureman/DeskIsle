using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DesktopOrganizer.Services;

/// <summary>读取当前程序内嵌的版本与编译信息，不依赖安装路径或文件修改时间。</summary>
internal sealed class AppVersionInfo
{
    public static AppVersionInfo Current { get; } = new();

    public string ProductName => "桌面整理工具";
    public string Version { get; }
    public string DisplayVersion => $"v{Version}";
    public string FileVersion { get; }
    public string BuildConfiguration { get; }
    public DateTimeOffset? BuildTimestampUtc { get; }
    public string BuildTime => BuildTimestampUtc is { } timestamp
        ? timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)
        : "未记录";
    public string TargetFramework { get; }
    public string Runtime => $"{RuntimeInformation.FrameworkDescription} · {RuntimeInformation.ProcessArchitecture}";
    public string OperatingSystem => RuntimeInformation.OSDescription;
    public IReadOnlyList<ReleaseNote> ReleaseNotes { get; }
    public string Summary => string.Join(Environment.NewLine,
        $"{ProductName} {DisplayVersion}",
        $"文件版本：{FileVersion}",
        $"编译时间：{BuildTime}",
        $"构建模式：{BuildConfiguration}",
        $"目标框架：{TargetFramework}",
        $"运行环境：{Runtime}",
        $"操作系统：{OperatingSystem}");

    private AppVersionInfo()
    {
        var assembly = typeof(AppVersionInfo).Assembly;
        Version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "未记录";
        FileVersion = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "未记录";
        BuildConfiguration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "未记录";
        TargetFramework = assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName ?? "未记录";
        var timestamp = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "BuildTimestampUtc")?.Value;
        if (DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            BuildTimestampUtc = parsed;

        using var stream = assembly.GetManifestResourceStream("DesktopOrganizer.CHANGELOG.md");
        using var reader = stream is null ? null : new StreamReader(stream, Encoding.UTF8);
        ReleaseNotes = reader is null ? [] : ParseReleaseNotes(reader.ReadToEnd());
    }

    // 更新日志约定：每个二级标题为一个版本，正文保留段落和条目；一级标题不显示。
    internal static IReadOnlyList<ReleaseNote> ParseReleaseNotes(string markdown)
    {
        var notes = new List<ReleaseNote>();
        string? title = null;
        var lines = new List<string>();
        void AddNote()
        {
            if (title is not null)
                notes.Add(new ReleaseNote(title, string.Join(Environment.NewLine, lines).Trim()));
            lines.Clear();
        }
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                AddNote();
                title = line[3..].Trim();
            }
            else if (title is not null)
            {
                lines.Add(line.StartsWith("- ", StringComparison.Ordinal) ? $"• {line[2..]}" : line);
            }
        }
        AddNote();
        return notes.AsReadOnly();
    }
}

internal sealed record ReleaseNote(string Title, string Details);
