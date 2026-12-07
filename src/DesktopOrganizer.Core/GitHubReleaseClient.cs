using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DesktopOrganizer.Core;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NotPublished,
    Unavailable,
    InvalidManifest,
}

public sealed record ReleaseUpdate(
    string Version, Uri ReleaseUrl, DateTimeOffset PublishedAt,
    Uri InstallerUrl, Uri PortableUrl, string InstallerSha256, string PortableSha256);

public sealed record UpdateCheckResult(UpdateCheckStatus Status, string Message, ReleaseUpdate? Release = null);

/// <summary>只在用户要求时读取正式发布清单；不下载、安装或执行程序。</summary>
public sealed class GitHubReleaseClient
{
    public const string Repository = "aceleisureman/DeskIsle";
    public static readonly Uri ManifestUrl = new($"https://github.com/{Repository}/releases/latest/download/latest.json");
    private const int MaxManifestBytes = 32 * 1024;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly HttpClient SharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly Regex VersionPattern = new(
        @"^(?:v)?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly HttpClient _client;

    public GitHubReleaseClient(HttpClient? client = null) => _client = client ?? SharedClient;

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryReadVersion(currentVersion, out var current, out var currentIsPrerelease))
            return new(UpdateCheckStatus.Unavailable, "当前程序版本无法识别，暂时不能比较更新。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ManifestUrl);
            request.Headers.UserAgent.ParseAdd("DeskIsle/update-check");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(UpdateCheckStatus.NotPublished, "暂未找到已发布的更新，请稍后重试。");
            if (!response.IsSuccessStatusCode)
                return new(UpdateCheckStatus.Unavailable, "暂时无法连接更新服务，请稍后重试。");
            if (response.Content.Headers.ContentLength > MaxManifestBytes)
                return InvalidManifest();

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var content = new MemoryStream();
            var buffer = new byte[4096];
            int length;
            while ((length = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (content.Length + length > MaxManifestBytes) return InvalidManifest();
                content.Write(buffer, 0, length);
            }
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(content.ToArray());
            if (!TryReadRelease(manifest, out var release)) return InvalidManifest();
            var latest = Version.Parse(release!.Version);
            var isNewer = latest.CompareTo(current) > 0 || latest.Equals(current) && currentIsPrerelease;
            return isNewer
                ? new(UpdateCheckStatus.UpdateAvailable, $"发现新版本 v{release.Version}，可前往 GitHub 下载。", release)
                : new(UpdateCheckStatus.UpToDate, $"当前已是最新版本（v{current!.ToString(3)}）。", release);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(UpdateCheckStatus.Unavailable, "检查更新超时，请检查网络后重试。");
        }
        catch (HttpRequestException)
        {
            return new(UpdateCheckStatus.Unavailable, "无法连接 GitHub，请检查网络后重试。");
        }
        catch (IOException)
        {
            return new(UpdateCheckStatus.Unavailable, "更新信息未能完整读取，请稍后重试。");
        }
        catch (JsonException) { return InvalidManifest(); }
    }

    private static UpdateCheckResult InvalidManifest()
        => new(UpdateCheckStatus.InvalidManifest, "更新信息不完整或格式不正确，请稍后重试。");

    private static bool TryReadVersion(string? text, out Version? version, out bool isPrerelease)
    {
        version = null;
        isPrerelease = false;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200) return false;
        var match = VersionPattern.Match(text.Trim());
        if (!match.Success || !Version.TryParse(
                $"{match.Groups[1].Value}.{match.Groups[2].Value}.{match.Groups[3].Value}", out version)) return false;
        isPrerelease = match.Groups[4].Success;
        return true;
    }

    private static bool TryReadRelease(UpdateManifest? manifest, out ReleaseUpdate? release)
    {
        release = null;
        if (manifest is null || manifest.SchemaVersion != 1
            || !TryReadVersion(manifest.Version, out var version, out var prerelease) || prerelease
            || manifest.Version != version!.ToString(3) || manifest.PublishedAt == default
            || !TryReadRepositoryUri(manifest.ReleaseUrl, out var releaseUrl)
            || releaseUrl!.AbsolutePath != $"/{Repository}/releases/tag/v{version.ToString(3)}"
            || !TryReadAssetUri(manifest.InstallerUrl, version, ".msi", out var installerUrl)
            || !TryReadAssetUri(manifest.PortableUrl, version, ".zip", out var portableUrl)
            || !IsSha256(manifest.InstallerSha256) || !IsSha256(manifest.PortableSha256)) return false;
        release = new ReleaseUpdate(version.ToString(3), releaseUrl, manifest.PublishedAt,
            installerUrl!, portableUrl!, manifest.InstallerSha256!, manifest.PortableSha256!);
        return true;
    }

    private static bool TryReadRepositoryUri(string? text, out Uri? uri)
    {
        uri = null;
        return Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && uri.AbsolutePath.StartsWith($"/{Repository}/releases/", StringComparison.Ordinal);
    }

    private static bool TryReadAssetUri(string? text, Version version, string extension, out Uri? uri)
    {
        if (!TryReadRepositoryUri(text, out uri)) return false;
        var prefix = $"/{Repository}/releases/download/v{version.ToString(3)}/";
        var path = uri!.AbsolutePath;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            && path.AsSpan(prefix.Length).IndexOf('/') < 0
            && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSha256(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private sealed record UpdateManifest(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("releaseUrl")] string? ReleaseUrl,
        [property: JsonPropertyName("publishedAt")] DateTimeOffset PublishedAt,
        [property: JsonPropertyName("installerUrl")] string? InstallerUrl,
        [property: JsonPropertyName("portableUrl")] string? PortableUrl,
        [property: JsonPropertyName("installerSha256")] string? InstallerSha256,
        [property: JsonPropertyName("portableSha256")] string? PortableSha256);
}
