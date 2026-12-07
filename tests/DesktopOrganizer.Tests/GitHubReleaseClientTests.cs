using System.Net;
using System.Text;
using System.Text.Json;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public sealed class GitHubReleaseClientTests
{
    [Theory]
    [InlineData("1.9.0", "1.10.0", UpdateCheckStatus.UpdateAvailable)]
    [InlineData("1.2.0+abc123", "1.2.0", UpdateCheckStatus.UpToDate)]
    [InlineData("1.2.0-dev.5+abc", "1.2.0", UpdateCheckStatus.UpdateAvailable)]
    [InlineData("1.3.0", "1.2.0", UpdateCheckStatus.UpToDate)]
    public async Task ComparesNumericStableVersions(string current, string latest, UpdateCheckStatus expected)
    {
        using var http = CreateHttp(_ => JsonResponse(Manifest(latest)));
        var result = await new GitHubReleaseClient(http).CheckAsync(current);
        Assert.Equal(expected, result.Status);
        Assert.Equal(latest, result.Release?.Version);
    }

    [Theory]
    [InlineData("schemaVersion", "2")]
    [InlineData("version", "1.2.0-beta")]
    [InlineData("releaseUrl", "https://github.com/other/repo/releases/tag/v1.2.0")]
    [InlineData("releaseUrl", "https://github.com/aceleisureman/DeskIsle/releases/tag/v1.3.0")]
    [InlineData("releaseUrl", "http://github.com/aceleisureman/DeskIsle/releases/tag/v1.2.0")]
    [InlineData("releaseUrl", "https://github.com/aceleisureman/DeskIsle/releases/tag/v1.2.0?redirect=elsewhere")]
    [InlineData("installerSha256", "bad-hash")]
    [InlineData("portableUrl", "https://example.com/file.zip")]
    public async Task RejectsUntrustedOrInconsistentManifests(string field, string value)
    {
        var manifest = Manifest();
        manifest[field] = field == "schemaVersion" ? int.Parse(value) : value;
        using var http = CreateHttp(_ => JsonResponse(manifest));
        var result = await new GitHubReleaseClient(http).CheckAsync("1.0.0");
        Assert.Equal(UpdateCheckStatus.InvalidManifest, result.Status);
        Assert.Null(result.Release);
    }

    [Fact]
    public async Task RequestsOnlyFixedManifestAddress()
    {
        using var http = CreateHttp(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(GitHubReleaseClient.ManifestUrl, request.RequestUri);
            Assert.NotEmpty(request.Headers.UserAgent);
            return JsonResponse(Manifest());
        });
        Assert.Equal(UpdateCheckStatus.UpdateAvailable,
            (await new GitHubReleaseClient(http).CheckAsync("1.0.0")).Status);
    }

    [Fact]
    public async Task InvalidCurrentVersionDoesNotMakeRequest()
    {
        using var http = CreateHttp(_ => throw new Xunit.Sdk.XunitException("Unexpected network request"));
        Assert.Equal(UpdateCheckStatus.Unavailable,
            (await new GitHubReleaseClient(http).CheckAsync("unknown")).Status);
    }

    [Fact]
    public async Task UnpublishedReleaseHasSeparateStatus()
    {
        using var http = CreateHttp(_ => new(HttpStatusCode.NotFound));
        Assert.Equal(UpdateCheckStatus.NotPublished,
            (await new GitHubReleaseClient(http).CheckAsync("1.0.0")).Status);
    }

    [Fact]
    public async Task NetworkFailureIsReportedWithoutThrowing()
    {
        using var http = CreateHttp(_ => throw new HttpRequestException("offline"));
        Assert.Equal(UpdateCheckStatus.Unavailable,
            (await new GitHubReleaseClient(http).CheckAsync("1.0.0")).Status);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var http = CreateHttp(_ => throw new Xunit.Sdk.XunitException("Unexpected network request"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GitHubReleaseClient(http).CheckAsync("1.0.0", cancellation.Token));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    public async Task MalformedResponseIsReported(string content)
    {
        using var http = CreateHttp(_ => new(HttpStatusCode.OK) { Content = new StringContent(content) });
        Assert.Equal(UpdateCheckStatus.InvalidManifest,
            (await new GitHubReleaseClient(http).CheckAsync("1.0.0")).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsOversizedManifestWithOrWithoutContentLength(bool declareLength)
    {
        using var http = CreateHttp(_ =>
        {
            HttpContent content = declareLength
                ? new StringContent(new string(' ', 32769))
                : new UnknownLengthContent(new byte[32769]);
            return new(HttpStatusCode.OK) { Content = content };
        });
        Assert.Equal(UpdateCheckStatus.InvalidManifest,
            (await new GitHubReleaseClient(http).CheckAsync("1.0.0")).Status);
    }

    private static Dictionary<string, object> Manifest(string version = "1.2.0") => new()
    {
        ["schemaVersion"] = 1,
        ["version"] = version,
        ["releaseUrl"] = $"https://github.com/aceleisureman/DeskIsle/releases/tag/v{version}",
        ["publishedAt"] = "2026-12-08T00:00:00Z",
        ["installerUrl"] = $"https://github.com/aceleisureman/DeskIsle/releases/download/v{version}/DesktopOrganizer.msi",
        ["portableUrl"] = $"https://github.com/aceleisureman/DeskIsle/releases/download/v{version}/DesktopOrganizer.zip",
        ["installerSha256"] = new string('a', 64),
        ["portableSha256"] = new string('b', 64),
    };

    private static HttpResponseMessage JsonResponse(object manifest) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(manifest), Encoding.UTF8, "application/json"),
    };

    private static HttpClient CreateHttp(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new(new Handler(respond));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
