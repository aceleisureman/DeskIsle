using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace DesktopOrganizer.Services;

/// <summary>
/// 网络定位兜底：Windows 定位被拒绝或不可用时，按公网出口 IP 推断城市。
/// 与 Windows 自带天气的行为一致——用户不需要先手动选城市。
/// 只发送 IP 请求本身，不携带任何本机信息；失败一律返回 null，由调用方继续回退。
/// </summary>
internal static class WeatherIpLocator
{
    // 免费接口只提供 http；仅用于取回城市与坐标，不含凭据，结果不落盘。
    private const string Endpoint =
        "http://ip-api.com/json/?lang=zh-CN&fields=status,country,regionName,city,lat,lon";

    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 32 * 1024
    };

    internal static async Task<WeatherPlace?> TryLocateAsync(CancellationToken token)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: deadline.Token).ConfigureAwait(false);
            var root = json.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.GetString() != "success") return null;
            if (!root.TryGetProperty("lat", out var latNode) || !root.TryGetProperty("lon", out var lonNode)) return null;
            if (!latNode.TryGetDouble(out var lat) || !lonNode.TryGetDouble(out var lon)) return null;
            if (!double.IsFinite(lat) || !double.IsFinite(lon) || lat is < -90 or > 90 || lon is < -180 or > 180) return null;

            var city = Read(root, "city");
            var region = Read(root, "regionName");
            var country = Read(root, "country");
            var name = city.Length > 0 ? city : region.Length > 0 ? region : country;
            if (name.Length == 0) return null;
            var detail = string.Join(" · ", new[] { region, country }
                .Where(part => part.Length > 0 && part != name).Distinct());
            return new WeatherPlace(name, detail, lat, lon);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException
            or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Read(JsonElement root, string name) =>
        root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? (node.GetString() ?? string.Empty).Trim()
            : string.Empty;
}
