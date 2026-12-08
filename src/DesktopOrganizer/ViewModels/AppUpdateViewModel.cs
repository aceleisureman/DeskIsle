using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Input;
using DesktopOrganizer.Core;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.ViewModels;

/// <summary>应用级更新状态，独立设置窗口和 Dock 设置共用同一个实例。</summary>
internal sealed class AppUpdateViewModel : INotifyPropertyChanged
{
    private readonly AppSettings? _settings;
    private readonly Action? _shutdown;
    private readonly GitHubReleaseClient _client = new();
    private readonly ReleaseInstallerDownloader _downloader = new();
    private readonly UpdateInstallerService _installer = new();
    private CancellationTokenSource? _operation;
    private ReleaseUpdate? _release;
    private UpdateStage _stage;
    private int _generation;
    private bool _committed;
    private string? _logDirectory;
    private enum UpdateStage { Idle, Checking, Downloading, Preparing, Closing }

    public string StatusText { get; private set; } = "检查 GitHub 正式版，发现新版后可下载并自动安装。";
    public string CheckLabel => _stage == UpdateStage.Checking ? "正在检查…" : "检查更新";
    public string InstallLabel => _stage switch
    {
        UpdateStage.Downloading => "正在下载…",
        UpdateStage.Preparing => "准备安装…",
        UpdateStage.Closing => "即将安装…",
        _ => "下载并安装",
    };
    public bool HasAvailableUpdate => _release is not null;
    public bool IsBusy => _stage != UpdateStage.Idle;
    public bool IsTransferring => _stage is UpdateStage.Downloading or UpdateStage.Preparing or UpdateStage.Closing;
    public bool CanCancel => _operation is { IsCancellationRequested: false } && !_committed && _stage != UpdateStage.Closing;
    public double DownloadProgress { get; private set; }
    public bool IsProgressIndeterminate { get; private set; }
    public string ProgressText { get; private set; } = string.Empty;
    public bool HasInstallLog => _logDirectory is not null;
    public ICommand CheckCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenReleaseCommand { get; }
    public ICommand OpenLogCommand { get; }

    // 无安装回调的实例供页面预览使用，不能启动安装或退出应用。
    public AppUpdateViewModel(AppSettings? settings = null, Action? shutdown = null)
    {
        _settings = settings;
        _shutdown = shutdown;
        CheckCommand = new RelayCommand(async _ => await CheckAsync(), _ => !IsBusy);
        InstallCommand = new RelayCommand(async _ => await InstallAsync(),
            _ => !IsBusy && HasAvailableUpdate && _settings is not null && _shutdown is not null);
        CancelCommand = new RelayCommand(_ => Cancel(), _ => CanCancel);
        OpenReleaseCommand = new RelayCommand(_ => OpenPath(_release?.ReleaseUrl.AbsoluteUri), _ => HasAvailableUpdate);
        OpenLogCommand = new RelayCommand(_ => OpenPath(_logDirectory), _ => HasInstallLog);
        if (settings is not null) _ = RestorePreviousResultAsync();
    }

    private async Task RestorePreviousResultAsync()
    {
        var generation = _generation;
        var result = await UpdateInstallerService.ReadPreviousResultAsync();
        if (result is null || generation != _generation || IsBusy) return;
        StatusText = result.Message;
        _logDirectory = result.DirectoryPath;
        NotifyChanged();
    }

    private async Task CheckAsync()
    {
        if (IsBusy) return;
        ++_generation;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _stage = UpdateStage.Checking;
        _release = null;
        StatusText = "正在获取最新版本信息…";
        NotifyChanged();
        try
        {
            var result = await _client.CheckAsync(AppVersionInfo.Current.Version, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            StatusText = result.Message;
            if (result.Status == UpdateCheckStatus.UpdateAvailable) _release = result.Release;
        }
        catch (OperationCanceledException) { StatusText = "已取消检查更新。"; }
        catch (Exception ex)
        {
            Debug.WriteLine($"检查更新失败：{ex}");
            StatusText = "检查更新失败，请稍后重试。";
        }
        finally
        {
            _operation = null;
            _stage = UpdateStage.Idle;
            NotifyChanged();
        }
    }

    private async Task InstallAsync()
    {
        if (IsBusy || _release is not { } release || _settings is null || _shutdown is null) return;
        var generation = ++_generation;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _stage = UpdateStage.Downloading;
        DownloadProgress = 0;
        IsProgressIndeterminate = true;
        ProgressText = "正在连接下载服务…";
        StatusText = $"正在下载 v{release.Version}，下载完成后将自动安装并重新打开。";
        NotifyChanged();
        UpdateInstallerService.InstallationSession? session = null;
        try
        {
            await Task.Run(UpdateInstallerService.ValidateInstallLocation, operation.Token);
            var progress = new Progress<InstallerDownloadProgress>(value =>
            {
                if (generation != _generation || _stage != UpdateStage.Downloading || operation.IsCancellationRequested) return;
                DownloadProgress = value.Percentage ?? 0;
                IsProgressIndeterminate = value.IsVerifying || value.Percentage is null;
                ProgressText = value.IsVerifying ? "正在校验安装包…"
                    : value.TotalBytes is { } total
                        ? $"{value.Percentage:0}% · {value.BytesReceived / 1048576d:0.0} / {total / 1048576d:0.0} MB"
                        : $"已下载 {value.BytesReceived / 1048576d:0.0} MB";
                NotifyChanged();
            });
            var download = await _downloader.DownloadAsync(release, UpdateInstallerService.CacheRoot, progress, operation.Token);
            _logDirectory = Path.GetDirectoryName(download.FilePath);
            _stage = UpdateStage.Preparing;
            DownloadProgress = 100;
            IsProgressIndeterminate = true;
            ProgressText = "正在准备安装，请稍候…";
            NotifyChanged();
            session = await _installer.PrepareAsync(download, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            // SaveAsync 在 UI 线程抓取配置快照，实际磁盘写入在后台执行。
            if (!await _settings.SaveAsync())
                throw new InvalidOperationException($"设置未能保存，已停止更新：{_settings.LastSaveError}");
            await _settings.FlushPendingSavesAsync();
            operation.Token.ThrowIfCancellationRequested();
            _stage = UpdateStage.Closing;
            StatusText = "安装包已就绪，正在退出并安装更新…";
            ProgressText = "安装完成后将自动重新打开。";
            NotifyChanged();
            session.Commit();
            _committed = true;
            // 从提交到正常退出之间不再 await，避免允许新的界面操作插入。
            _shutdown();
        }
        catch (OperationCanceledException) { StatusText = "已取消更新，当前版本继续使用。"; }
        catch (Exception ex)
        {
            Debug.WriteLine($"自动更新失败：{ex}");
            session?.Cancel();
            _committed = false;
            StatusText = ex switch
            {
                HttpRequestException => "下载安装包失败，请检查网络后重试，或打开发布页面手动下载。",
                TimeoutException or InvalidDataException or InvalidOperationException => ex.Message,
                UnauthorizedAccessException => "无法写入更新目录，请检查权限或从发布页面手动安装。",
                IOException => "更新文件未能完整保存，请检查磁盘空间后重试。",
                _ => "自动更新未能开始，当前程序继续运行，请重试或手动下载。",
            };
        }
        finally
        {
            session?.Dispose();
            _operation = null;
            if (!_committed) _stage = UpdateStage.Idle;
            NotifyChanged();
        }
    }

    private void Cancel()
    {
        if (!CanCancel) return;
        _operation?.Cancel();
        StatusText = "正在取消…";
        NotifyChanged();
    }

    public void CancelForShutdown()
    {
        if (!_committed) _operation?.Cancel();
    }

    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Debug.WriteLine($"打开更新链接或日志失败：{ex}");
            StatusText = "无法打开发布页面或日志目录，请检查系统默认程序设置。";
            NotifyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void NotifyChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        foreach (var command in new[] { CheckCommand, InstallCommand, CancelCommand, OpenReleaseCommand, OpenLogCommand })
            ((RelayCommand)command).RaiseCanExecuteChanged();
    }
}
