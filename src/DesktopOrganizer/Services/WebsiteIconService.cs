using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Services;

internal static class WebsiteIconService
{
    private sealed record CacheEntry(Task<ImageSource?> Image, DateTime Expires);
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim Downloads = new(4);
    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(6) };
    private const int MaxBytes = 1024 * 1024;
    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopOrganizer", "WebsiteIcons");

    public static Task<ImageSource?> GetAsync(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page)
            || (page.Scheme != Uri.UriSchemeHttps && page.Scheme != Uri.UriSchemeHttp))
            return Task.FromResult<ImageSource?>(null);
        // 只请求站点图标，不发送书签路径、查询参数或浏览器登录信息。
        var icon = new UriBuilder(page.Scheme, page.Host, page.Port, "/favicon.ico").Uri;
        var key = icon.AbsoluteUri;
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached) && cached.Expires > DateTime.UtcNow) return cached.Image;
            if (Cache.Count >= 256)
            {
                var oldest = Cache.Where(pair => pair.Value.Image.IsCompleted).OrderBy(pair => pair.Value.Expires).FirstOrDefault();
                if (oldest.Key is not null) Cache.Remove(oldest.Key);
                else return Task.FromResult<ImageSource?>(null);
            }
            var task = Task.Run(() => LoadAsync(icon));
            Cache[key] = new CacheEntry(task, DateTime.UtcNow.AddMinutes(5));
            return task;
        }
    }

    private static async Task<ImageSource?> LoadAsync(Uri icon)
    {
        await Downloads.WaitAsync().ConfigureAwait(false);
        try
        {
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(icon.AbsoluteUri))) + ".icon";
            var path = Path.Combine(CacheDirectory, name);
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length <= MaxBytes && info.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-7))
                    return Decode(await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            }
            catch { /* 缓存损坏或不可读时，尝试重新获取。 */ }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var response = await Client.GetAsync(icon, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes) return null;
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaxBytes) return null;
                output.Write(buffer, 0, read);
            }
            var data = output.ToArray();
            var image = Decode(data);
            try
            {
                Directory.CreateDirectory(CacheDirectory);
                await File.WriteAllBytesAsync(path, data).ConfigureAwait(false);
            }
            catch { /* 缓存写入失败不影响图标显示。 */ }
            return image;
        }
        catch { return null; }
        finally { Downloads.Release(); }
    }

    private static ImageSource Decode(byte[] data)
    {
        using var stream = new MemoryStream(data);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 32;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
