using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DesktopOrganizer.Core;

public sealed record InstallerDownloadProgress(long BytesReceived, long? TotalBytes, bool IsVerifying)
{
    public double? Percentage => TotalBytes is > 0
        ? Math.Clamp(BytesReceived * 100.0 / TotalBytes.Value, 0, 100)
        : null;
}

public sealed record DownloadedInstaller(string Version, string FilePath, string Sha256, long Bytes);

/// <summary>将正式版本的 MSI 流式下载到独立缓存目录；校验成功前不会生成可安装文件。</summary>
public sealed class ReleaseInstallerDownloader
{
    public const long MaxInstallerBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);
    private static readonly HttpClient SharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client;

    public ReleaseInstallerDownloader(HttpClient? client = null) => _client = client ?? SharedClient;

    public async Task<DownloadedInstaller> DownloadAsync(
        ReleaseUpdate release,
        string cacheRoot,
        IProgress<InstallerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateRelease(release);

        var root = Path.GetFullPath(cacheRoot);
        var sessionDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var fileName = $"DesktopOrganizer-{release.Version}-win-x64.msi";
        var installerPath = Path.Combine(sessionDirectory, fileName);
        var partialPath = installerPath + ".part";
        var createdDirectory = false;
        var completed = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DownloadTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.InstallerUrl);
            request.Headers.UserAgent.ParseAdd("DeskIsle/update-download");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException("更新服务未返回完整的安装包，请重新下载。");
            if (response.RequestMessage?.RequestUri is not { } finalUri || !IsTrustedDownloadUri(finalUri))
                throw new InvalidDataException("安装包下载地址不属于 GitHub 正式发布服务。");
            var totalBytes = response.Content.Headers.ContentLength;
            if (totalBytes is <= 0 or > MaxInstallerBytes)
                throw new InvalidDataException("安装包大小无效或超出 512 MB 限制。");

            if (Directory.Exists(sessionDirectory) || File.Exists(sessionDirectory))
                throw new IOException("更新缓存目录已存在，请重新下载。");
            Directory.CreateDirectory(sessionDirectory);
            createdDirectory = true;
            progress?.Report(new InstallerDownloadProgress(0, totalBytes, false));

            long received = 0;
            byte[] actualHash;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await using var output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[64 * 1024];
                var reportClock = Stopwatch.StartNew();
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
                {
                    received += count;
                    if (received > MaxInstallerBytes || totalBytes.HasValue && received > totalBytes.Value)
                        throw new InvalidDataException("安装包实际大小超出预期，请重新下载。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    if (reportClock.Elapsed >= ProgressInterval)
                    {
                        progress?.Report(new InstallerDownloadProgress(received, totalBytes, false));
                        reportClock.Restart();
                    }
                }
                if (received == 0 || totalBytes.HasValue && received != totalBytes.Value)
                    throw new InvalidDataException("安装包下载不完整，请重新下载。");
                await output.FlushAsync(timeout.Token).ConfigureAwait(false);
                actualHash = hash.GetHashAndReset();
            }

            timeout.Token.ThrowIfCancellationRequested();
            progress?.Report(new InstallerDownloadProgress(received, totalBytes, true));
            if (!CryptographicOperations.FixedTimeEquals(actualHash, Convert.FromHexString(release.InstallerSha256)))
                throw new InvalidDataException("安装包 SHA-256 校验失败，已拒绝安装，请重新下载。");
            timeout.Token.ThrowIfCancellationRequested();
            // 不覆盖任何已有 MSI；只有下载完整且哈希一致的文件才可交给安装服务。
            File.Move(partialPath, installerPath, overwrite: false);
            completed = true;
            return new DownloadedInstaller(release.Version, installerPath, Convert.ToHexString(actualHash), received);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("下载安装包超时，请检查网络后重试。");
        }
        finally
        {
            if (!completed && createdDirectory)
            {
                // 只删除本次下载产生的已知文件，不递归清理缓存根目录或其他更新任务。
                TryDeleteFile(partialPath);
                try { Directory.Delete(sessionDirectory, recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void ValidateRelease(ReleaseUpdate release)
    {
        if (!Version.TryParse(release.Version, out var version) || version.Build < 0
            || version.Revision >= 0 || version.ToString(3) != release.Version
            || version.Major > 255 || version.Minor > 255 || version.Build > 65535
            || release.PublishedAt == default
            || !IsRepositoryUri(release.ReleaseUrl,
                $"/{GitHubReleaseClient.Repository}/releases/tag/v{release.Version}")
            || !IsRepositoryUri(release.InstallerUrl,
                $"/{GitHubReleaseClient.Repository}/releases/download/v{release.Version}/DesktopOrganizer-{release.Version}-win-x64.msi")
            || !IsRepositoryUri(release.PortableUrl,
                $"/{GitHubReleaseClient.Repository}/releases/download/v{release.Version}/DesktopOrganizer-{release.Version}-win-x64.zip")
            || !IsSha256(release.InstallerSha256) || !IsSha256(release.PortableSha256))
            throw new InvalidDataException("正式版本的安装包信息不完整或地址不正确，已拒绝下载。");
    }

    private static bool IsRepositoryUri(Uri? uri, string path)
        => uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0
            && uri.Fragment.Length == 0 && uri.AbsolutePath == path;

    private static bool IsTrustedDownloadUri(Uri uri)
        => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsSha256(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
