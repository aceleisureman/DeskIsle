using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DesktopOrganizer.Core;
using Microsoft.Win32;

namespace DesktopOrganizer.Services;

/// <summary>准备独立安装助手；只有助手就绪、配置落盘且主程序退出后才允许安装。</summary>
internal sealed class UpdateInstallerService
{
    internal static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopOrganizer", "Updates");

    internal static string UpgradeCode => new Guid(SHA256.HashData(
        Encoding.UTF8.GetBytes("DesktopOrganizer/installer/v1/upgradecode")).AsSpan(0, 16)).ToString("B").ToUpperInvariant();

    internal static string ValidateInstallLocation()
    {
        var executable = Environment.ProcessPath;
        if (!Environment.Is64BitOperatingSystem || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new InvalidOperationException("自动安装仅支持 Windows x64 正式版，请从发布页面下载适用版本。");
        if (!string.Equals(AppVersionInfo.Current.BuildConfiguration, "Release", StringComparison.OrdinalIgnoreCase)
            || Debugger.IsAttached || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_WATCH"))
            || executable is null || !Path.GetFileName(executable).Equals("DesktopOrganizer.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("开发或调试中的程序不能自动安装，请在正式版中更新，或打开发布页面手动下载。");

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var segments = directory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || part.Equals("obj", StringComparison.OrdinalIgnoreCase))
            || !PathsEqual(Path.GetDirectoryName(executable)!, directory)
            || directory.StartsWith(@"\\", StringComparison.Ordinal)
            || PathsEqual(directory, Path.GetPathRoot(directory)!))
            throw new InvalidOperationException("当前目录不适合自动安装，请从已安装的正式版中更新。");

        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var key = hive.OpenSubKey(@"Software\DesktopOrganizer\Installer");
        if (key?.GetValue("InstallDirectory") is string installed && !string.IsNullOrWhiteSpace(installed)
            && !PathsEqual(installed, directory))
            throw new InvalidOperationException($"已安装的程序位于 {installed}，请打开该目录中的程序更新，避免覆盖另一份安装。");
        return directory;
    }

    public async Task<InstallationSession> PrepareAsync(DownloadedInstaller installer, CancellationToken cancellationToken)
    {
        // 路径探测、资源提取及助手启动在工作线程进行，保持设置页面可交互。
        var session = await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = ValidateInstallLocation();
            var sessionDirectory = Path.GetDirectoryName(Path.GetFullPath(installer.FilePath))!;
            var sessionId = Path.GetFileName(sessionDirectory);
            if (!Guid.TryParseExact(sessionId, "N", out _) || !PathsEqual(Path.GetDirectoryName(sessionDirectory)!, CacheRoot)
                || Path.GetFileName(installer.FilePath) != $"DesktopOrganizer-{installer.Version}-win-x64.msi")
                throw new InvalidDataException("安装包不在本次更新缓存目录中，已取消安装。");

            using var parent = Process.GetCurrentProcess();
            var request = new
            {
                Version = installer.Version,
                InstallerFileName = Path.GetFileName(installer.FilePath),
                Sha256 = installer.Sha256,
                InstallDirectory = directory,
                UpgradeCode,
                ParentProcessId = parent.Id,
                ParentStartTimeUtcTicks = parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ApplicationMutexName = typeof(App).FullName!,
            };
            await File.WriteAllTextAsync(Path.Combine(sessionDirectory, "request.json"),
                JsonSerializer.Serialize(request), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            using var resource = typeof(UpdateInstallerService).Assembly.GetManifestResourceStream("DesktopOrganizer.InstallUpdate.ps1")
                ?? throw new InvalidOperationException("当前版本缺少安装助手，请从发布页面手动下载。");
            using var reader = new StreamReader(resource, Encoding.UTF8);
            var script = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            var scriptPath = Path.Combine(sessionDirectory, "InstallUpdate.ps1");
            // Windows PowerShell 5.1 需要 BOM 才能正确读取中文状态文本。
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(true), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"),
                WorkingDirectory = sessionDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath })
                startInfo.ArgumentList.Add(argument);
            var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动安装助手，程序将保持运行。");
            return new InstallationSession(sessionDirectory, process);
        }, cancellationToken);

        try
        {
            await session.WaitForReadyAsync(cancellationToken);
            // 指针仅包含校验过的 GUID；下一次启动不会从记录中执行路径或命令。
            var pointer = Path.Combine(CacheRoot, "latest-session.txt");
            var temporary = Path.Combine(session.DirectoryPath, "session-pointer.tmp");
            await File.WriteAllTextAsync(temporary, Path.GetFileName(session.DirectoryPath), cancellationToken);
            File.Move(temporary, pointer, overwrite: true);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public static Task<PreviousInstallation?> ReadPreviousResultAsync() => Task.Run(() =>
    {
        try
        {
            var pointer = Path.Combine(CacheRoot, "latest-session.txt");
            if (!File.Exists(pointer) || new FileInfo(pointer).Length > 128) return null;
            var sessionId = File.ReadAllText(pointer).Trim();
            if (!Guid.TryParseExact(sessionId, "N", out _)) return null;
            var directory = Path.Combine(CacheRoot, sessionId);
            var path = Path.Combine(directory, "result.json");
            if (!File.Exists(path))
                return new PreviousInstallation("上次更新未完成，可重新检查更新或查看安装日志。", directory);
            if (new FileInfo(path).Length > 32 * 1024) return null;
            var result = JsonSerializer.Deserialize<InstallationResult>(File.ReadAllText(path));
            if (result is null || string.IsNullOrWhiteSpace(result.Message)) return null;
            return new PreviousInstallation(result.Message, directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"读取上次更新结果失败：{ex.Message}");
            return null;
        }
    });

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    internal sealed record PreviousInstallation(string Message, string DirectoryPath);
    private sealed record InstallationResult(string Status, string Version, string Message);

    internal sealed class InstallationSession(string directoryPath, Process process) : IDisposable
    {
        private bool _committed;
        private bool _disposed;
        public string DirectoryPath { get; } = directoryPath;

        public async Task WaitForReadyAsync(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromMinutes(2))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(Path.Combine(DirectoryPath, "ready")) && !process.HasExited) return;
                if (process.HasExited)
                {
                    var resultPath = Path.Combine(DirectoryPath, "result.json");
                    var message = "安装助手未能就绪，请从发布页面手动安装。";
                    if (File.Exists(resultPath) && new FileInfo(resultPath).Length <= 32 * 1024)
                    {
                        var result = JsonSerializer.Deserialize<InstallationResult>(await File.ReadAllTextAsync(resultPath, cancellationToken));
                        if (!string.IsNullOrWhiteSpace(result?.Message)) message = result.Message;
                    }
                    throw new InvalidOperationException(message);
                }
                await Task.Delay(200, cancellationToken);
            }
            throw new TimeoutException("安装助手准备超时，程序将保持运行，请稍后重试。");
        }

        public void Commit()
        {
            if (_disposed || process.HasExited || !File.Exists(Path.Combine(DirectoryPath, "ready")))
                throw new InvalidOperationException("安装助手已退出，程序将保持运行，请重试。");
            using var signal = new FileStream(Path.Combine(DirectoryPath, "commit"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            signal.Flush(flushToDisk: true);
            _committed = true;
        }

        public void Cancel()
        {
            try { File.WriteAllText(Path.Combine(DirectoryPath, "cancel"), string.Empty); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Debug.WriteLine($"通知安装助手取消失败：{ex.Message}"); }
            _committed = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            if (!_committed) Cancel();
            process.Dispose();
            _disposed = true;
        }
    }
}
