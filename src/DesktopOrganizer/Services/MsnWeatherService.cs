using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DesktopOrganizer.Services;

internal sealed record WeatherPlace(string Name, string Region, double Latitude, double Longitude);

/// <summary>当前实况；字段名对应 MSN 天气接口的 current 节点。</summary>
internal sealed record WeatherNow(
    string Description, string Symbol, int? Icon, double TempC, double? FeelsC,
    double? Humidity, double? DewPointC, double? PressureHpa, double? WindKph, double? WindGustKph,
    string WindDirection, double? Uv, string UvDescription, double? VisibilityKm, double? CloudCover,
    double? Aqi, string? AqiSeverity, string? PrimaryPollutant, DateTimeOffset ObservedAt)
{
    public double? WindDirectionDegrees { get; init; }
    [JsonIgnore] public bool? IsDay => Symbol?.FirstOrDefault() switch { 'd' => true, 'n' => false, _ => null };
}

/// <summary>逐小时数据，供图表与昼夜图标使用。</summary>
internal sealed record WeatherHour(
    DateTimeOffset Time, string Description, string Symbol, int? Icon,
    double? TempC, double? FeelsC, double? PrecipitationMm, int? PrecipitationChance,
    double? WindKph, double? Humidity, double? PressureHpa, double? Uv, double? VisibilityKm)
{
    public double? WindGustKph { get; init; }
    public double? WindDirectionDegrees { get; init; }
    [JsonIgnore] public bool? IsDay => Symbol?.FirstOrDefault() switch { 'd' => true, 'n' => false, _ => null };
}

/// <summary>单日预报。<paramref name="Symbol"/> 形如 d000/n000，供图标与昼夜判断使用。</summary>
internal sealed record WeatherDay(
    DateOnly Date, string Description, string Symbol, int? Icon,
    double MinC, double MaxC, int? PrecipitationProbability, double? RainMm, double? SnowMm,
    IReadOnlyList<WeatherHour> Hours, string MoonPhase, DateTimeOffset? Sunrise, DateTimeOffset? Sunset)
{
    public DateTimeOffset? ValidAt { get; init; }
}

internal sealed record WeatherForecast(
    IReadOnlyList<WeatherDay> Days, WeatherNow? Now,
    DateTimeOffset FetchedAtUtc, DateTimeOffset FetchedAtLocal, TimeSpan Offset,
    bool FromCache, bool IsStale, bool RefreshFailed, string Provider, string Summary)
{
    public DateTimeOffset LocalTimeAt(DateTimeOffset instant) => AtPlace(instant, Offset, Days);

    // 逐小时的 valid 包含当时的当地偏移。夏令时切换前后，不把最后一个预报日的偏移套到整周。
    internal static DateTimeOffset AtPlace(DateTimeOffset instant, TimeSpan fallback, IEnumerable<WeatherDay> days)
    {
        DateTimeOffset? before = null, after = null;
        void Consider(DateTimeOffset stamp)
        {
            if (stamp <= instant)
            {
                if (!before.HasValue || stamp > before.Value) before = stamp;
            }
            else if (!after.HasValue || stamp < after.Value) after = stamp;
        }
        foreach (var day in days)
        {
            if (day?.ValidAt is { } anchor) Consider(anchor);
            if (day?.Hours is not { } hours) continue;
            foreach (var hour in hours) if (hour is not null) Consider(hour.Time);
        }
        return instant.ToOffset((before ?? after)?.Offset ?? fallback);
    }

    /// <summary>未来 24 小时的逐小时数据，供详细信息卡片的趋势与累计值计算。</summary>
    public IReadOnlyList<WeatherHour> NextHours(int count = 24)
    {
        if (count <= 0) return [];
        var local = LocalTimeAt(DateTimeOffset.UtcNow);
        var start = local.AddTicks(-(local.Ticks % TimeSpan.TicksPerHour));
        var end = start.AddHours(Math.Min(count, 24 * 7));
        return Days.SelectMany(day => day.Hours).Where(hour => hour.Time >= start && hour.Time < end)
            .OrderBy(hour => hour.Time).Take(count).ToArray();
    }
}

/// <summary>
/// MSN 天气数据源（Windows 自带天气应用实际使用的服务）。
/// 端点与凭据来自对 Microsoft.BingWeather 4.54.63045.0 的分析：
/// appId/apiKey 是应用内固定常量，无签名、无时间戳，公开可复用。
/// </summary>
internal sealed class MsnWeatherService
{
    private const string Base = "https://api.msn.cn/weather";
    private const string AppId = "9e21380c-ff19-4c78-b4ea-19558e93a5d3";
    private const string ApiKey = "OkWqHMuutahBXs3dBoygqCjgXRt6CV4i5V7SRQURrT";
    private const string ClientVersion = "4.54.63045.0";

    private const int ShownDays = 7, MaxPlaces = 8, MaxStoredDays = 16, MaxCacheBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan FreshFor = TimeSpan.FromHours(1), MaxAge = TimeSpan.FromHours(36);
    internal static readonly TimeSpan CurrentMaxAge = TimeSpan.FromHours(2);

    // overview 响应约 144 KB，缓冲区必须留足余量。
    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024
    };
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public async Task<WeatherForecast> GetForecastAsync(WeatherPlace place, bool forceRefresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidCoordinates(place.Latitude, place.Longitude)) throw new ArgumentException("地点经纬度超出有效范围。");
        var lat = Coordinate(place.Latitude);
        var lon = Coordinate(place.Longitude);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes($"{lat},{lon}")));
        var stored = await Task.Run(() => ReadCached(key), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!forceRefresh && Window(stored, DateTimeOffset.UtcNow, fromCache: true) is { IsStale: false } hit)
            return hit;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var root = await GetJsonAsync($"{Base}/overview?{Common()}&query={lat},{lon}", deadline.Token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var fresh = Decode(key, root, now);
            var forecast = Window(fresh, now, fromCache: false) ??
                           throw new InvalidDataException("天气服务未返回该地点今天起的完整七天预报。");
            await Task.Run(() => SaveCached(fresh), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return forecast;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException
            or InvalidDataException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Window(stored, DateTimeOffset.UtcNow, fromCache: true, refreshFailed: true) is { } fallback)
                return fallback;
            throw new InvalidOperationException(ex is OperationCanceledException
                ? "获取天气超时，请稍后重试。" : "暂时无法获取该地点的完整七天预报，请稍后重试。", ex);
        }
    }

    /// <summary>地名 → 候选地点。接口同时接受城市名、区县名与 "纬度,经度"。</summary>
    public async Task<IReadOnlyList<WeatherPlace>> SearchPlacesAsync(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = query.Trim();
        if (name.Length < 2) return [];
        if (name.Length > 96) throw new ArgumentException("地点名称过长，请输入城市或区县名。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var places = await SearchOnceAsync(name, deadline.Token).ConfigureAwait(false);
            // 地名库有时只提供“海淀”而非“海淀区”；只在原名称没有结果时再尝试一次。
            if (places.Count == 0 && name.Length >= 3 && "市区县".Contains(name[^1]))
                places = await SearchOnceAsync(name[..^1], deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return places;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException
            or InvalidDataException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(ex is OperationCanceledException
                ? "搜索地点超时，请稍后重试。" : "地点搜索暂不可用，请稍后重试或输入经纬度。", ex);
        }
    }

    /// <summary>把定位坐标换成可显示的地点名；失败时返回 null，由调用方退回坐标文案。</summary>
    public async Task<WeatherPlace?> DescribeAsync(double latitude, double longitude, CancellationToken cancellationToken)
    {
        if (!ValidCoordinates(latitude, longitude)) return null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var url = $"{Base}/locations/search?{Common()}&query={Coordinate(latitude)},{Coordinate(longitude)}";
            var root = await GetJsonAsync(url, deadline.Token).ConfigureAwait(false);
            var first = Locations(root).FirstOrDefault();
            return first is null ? null : first with { Latitude = latitude, Longitude = longitude };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException
            or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<List<WeatherPlace>> SearchOnceAsync(string name, CancellationToken token)
    {
        var url = $"{Base}/locations/search?{Common()}&query={Uri.EscapeDataString(name)}";
        var root = await GetJsonAsync(url, token).ConfigureAwait(false);
        var places = new List<WeatherPlace>();
        var seen = new HashSet<(string, string)>();
        foreach (var entry in Locations(root))
        {
            if (!seen.Add((Coordinate(entry.Latitude), Coordinate(entry.Longitude)))) continue;
            places.Add(entry);
            if (places.Count == MaxPlaces) break;
        }
        return places;
    }

    private static IEnumerable<WeatherPlace> Locations(JsonNode root)
    {
        if (root["responses"]?[0]?["locations"] is not JsonArray list) yield break;
        foreach (var node in list)
        {
            if (node is not JsonObject item) continue;
            var label = (item["displayName"] ?? item["name"])?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(label)) continue;
            var lat = ReadDouble(item["coordinates"]?["lat"]);
            var lon = ReadDouble(item["coordinates"]?["lon"]);
            if (lat is null || lon is null || !ValidCoordinates(lat.Value, lon.Value)) continue;
            // 省/市与“北京市 北京市”这类重复段只保留一次。
            var region = string.Join(" · ", new[] { item["adminDistrict"]?.GetValue<string>(),
                    item["countryRegion"]?.GetValue<string>() }
                .Select(part => part?.Trim())
                .Where(part => !string.IsNullOrEmpty(part) && part != label)
                .Distinct());
            yield return new WeatherPlace(label, region, lat.Value, lon.Value);
        }
    }

    private static async Task<JsonNode> GetJsonAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent",
            $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) Microsoft.Msn.Weather/{ClientVersion}");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonNode.ParseAsync(body, cancellationToken: token).ConfigureAwait(false) ??
               throw new InvalidDataException("天气服务响应为空。");
    }

    private static string Common() => string.Join('&', new[]
    {
        "locale=zh-CN", "region=CN", "units=", $"appId={AppId}", $"apiKey={ApiKey}",
        "ocid=weather-app-win", "wrapOData=false", $"Client-AppVersion={ClientVersion}",
    });

    private static Snapshot Decode(string key, JsonNode root, DateTimeOffset now)
    {
        static JsonObject? First(JsonNode? node) => node is JsonArray { Count: > 0 } array ? array[0] as JsonObject : null;
        var weather = First(First((root as JsonObject)?["responses"])?["weather"]) ??
                      throw new InvalidDataException("天气服务未返回预报数据。");
        var provider = ReadText((weather["provider"] as JsonObject)?["name"]) ?? "";
        var summary = ReadText((weather["nowcasting"] as JsonObject)?["summary"]) ?? "";
        var days = new List<WeatherDay>();
        if ((weather["forecast"] as JsonObject)?["days"] is JsonArray list)
        {
            foreach (var node in list.Take(MaxStoredDays))
            {
                if (node is not JsonObject block || block["daily"] is not JsonObject daily) continue;
                var hasLocalTime = TryReadTime(daily["valid"], out var valid);
                var date = DateOnly.FromDateTime(valid.DateTime);
                if (!hasLocalTime && !DateOnly.TryParseExact(ReadText(daily["valid"]), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) continue;
                var dayPart = daily["day"] as JsonObject;
                var nightPart = daily["night"] as JsonObject;
                var description = ReadText(dayPart?["cap"]) ?? ReadText(nightPart?["cap"]) ?? "";
                var symbol = ReadText(daily["symbol"]) ?? ReadText(dayPart?["symbol"]) ?? "";
                var icon = ReadIcon(daily["icon"]);
                var hi = ReadDouble(daily["tempHi"]);
                var lo = ReadDouble(daily["tempLo"]);
                if (hi is null || lo is null || !double.IsFinite(hi.Value) || !double.IsFinite(lo.Value)) continue;
                var chance = ReadDouble(daily["precip"]);
                var almanac = block["almanac"] as JsonObject;
                days.Add(new WeatherDay(date, description, symbol, icon,
                    Math.Min(lo.Value, hi.Value), Math.Max(lo.Value, hi.Value),
                    chance is >= 0 and <= 100 ? (int)Math.Round(chance.Value) : null,
                    ReadRange(daily["rainAmount"]), ReadRange(daily["snowAmount"]),
                    ReadHours(block["hourly"]),
                    ReadText(almanac?["moonPhase"]) ?? "",
                    TryReadTime(almanac?["sunrise"], out var sunrise) ? sunrise : null,
                    TryReadTime(almanac?["sunset"], out var sunset) ? sunset : null) { ValidAt = hasLocalTime ? valid : null });
            }
        }
        days = days.OrderBy(day => day.Date).ToList();
        if (!days.Any(day => day.ValidAt.HasValue || day.Hours.Count > 0))
            throw new InvalidDataException("天气服务没有提供可确定当地日期的时区信息。");
        var offset = WeatherForecast.AtPlace(now, TimeSpan.Zero, days).Offset;
        return new Snapshot(key, now, offset, days.ToArray(), ReadNow(weather), provider, summary) { NullableMetrics = true };
    }

    private static IReadOnlyList<WeatherHour> ReadHours(JsonNode? node)
    {
        var hours = new List<WeatherHour>();
        if (node is not JsonArray list) return hours;
        foreach (var item in list.Take(30)) // 秋季回拨时当地一天可能有 25 个整点。
        {
            if (item is not JsonObject hour || !TryReadTime(hour["valid"], out var time)) continue;
            var chance = ReadDouble(hour["precip"]);
            hours.Add(new WeatherHour(time,
                ReadText(hour["cap"]) ?? "", ReadText(hour["symbol"]) ?? "",
                ReadIcon(hour["icon"]), ReadDouble(hour["temp"]), ReadDouble(hour["feels"]),
                ReadRange(hour["rainAmount"]),
                chance is >= 0 and <= 100 ? (int)Math.Round(chance.Value) : null,
                ReadRange(hour["windSpd"]), ReadRange(hour["rh"], 100), ReadPressure(hour["baro"]),
                ReadRange(hour["uv"]), ReadRange(hour["vis"]))
            { WindGustKph = ReadRange(hour["windGust"]), WindDirectionDegrees = ReadRange(hour["windDir"], 360) });
        }
        return hours.OrderBy(hour => hour.Time).ToArray();
    }

    private static WeatherNow? ReadNow(JsonObject weather)
    {
        if (weather["current"] is not JsonObject current) return null;
        var temp = ReadDouble(current["temp"]);
        if (temp is null || (!TryReadTime(current["valid"], out var observed) && !TryReadTime(current["created"], out observed))) return null;
        return new WeatherNow(
            ReadText(current["cap"]) ?? "", ReadText(current["symbol"]) ?? "",
            ReadIcon(current["icon"]), temp.Value, ReadDouble(current["feels"]),
            ReadRange(current["rh"], 100), ReadDouble(current["dewPt"]), ReadPressure(current["baro"]),
            ReadRange(current["windSpd"]), ReadRange(current["windGust"]),
            ReadText(current["pvdrWindDir"]) ?? "",
            ReadRange(current["uv"]),
            ReadText(current["uvDesc"]) ?? "",
            ReadRange(current["vis"]), ReadRange(current["cloudCover"], 100), ReadRange(current["aqi"]),
            ReadText(current["aqiSeverity"]), ReadText(current["primaryPollutant"]),
            observed) { WindDirectionDegrees = ReadRange(current["windDir"], 360) };
    }

    private static bool TryReadTime(JsonNode? node, out DateTimeOffset value)
    {
        value = default;
        if (node is not JsonValue json || !json.TryGetValue<string>(out var raw) || string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.Trim();
        // DateTimeOffset.TryParse 否则会把机器时区填给没有偏移的外地观测。
        var clock = text.IndexOfAny(['T', 't', ' ']);
        if (clock < 0 || (!text.EndsWith("Z", StringComparison.OrdinalIgnoreCase) &&
            text.LastIndexOfAny(['+', '-']) <= clock && !text.EndsWith("GMT", StringComparison.OrdinalIgnoreCase))) return false;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private static double? ReadRange(JsonNode? node, double max = double.MaxValue) =>
        ReadDouble(node) is { } v && v >= 0 && v <= max ? v : null;
    private static double? ReadPressure(JsonNode? node) => ReadDouble(node) is { } v && v > 0 ? v : null;
    private static int? ReadIcon(JsonNode? node) => ReadRange(node, 999) is { } v ? (int)Math.Round(v) : null;
    private static string? ReadText(JsonNode? node) =>
        node is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static double? ReadDouble(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number)) return double.IsFinite(number) ? number : null;
        return value.TryGetValue<string>(out var text) &&
               double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number)
            ? number
            : null;
    }

    private static string Coordinate(double value)
    {
        var rounded = Math.Round(value, 3, MidpointRounding.AwayFromZero);
        return (rounded == 0 ? 0d : rounded).ToString("0.000", CultureInfo.InvariantCulture);
    }

    private static bool ValidCoordinates(double lat, double lon) => lat is >= -90 and <= 90 && lon is >= -180 and <= 180;

    private sealed record Snapshot(string Key, DateTimeOffset FetchedAtUtc, TimeSpan Offset,
        WeatherDay[] Days, WeatherNow? Now, string Provider, string Summary)
    {
        public bool NullableMetrics { get; init; } // 旧缓存曾把缺失的单位值和实况体感补为 0 / 气温。
    }

    private static bool ValidOffset(TimeSpan offset) =>
        offset >= TimeSpan.FromHours(-14) && offset <= TimeSpan.FromHours(14) && offset.Ticks % TimeSpan.TicksPerMinute == 0;

    private static WeatherForecast? Window(Snapshot? data, DateTimeOffset now, bool fromCache, bool refreshFailed = false)
    {
        if (data is null || !ValidOffset(data.Offset) || data.Days is not { Length: >= ShownDays and <= 64 }) return null;
        var age = now - data.FetchedAtUtc;
        if (age < TimeSpan.FromMinutes(-2) || age > MaxAge) return null;
        var localNow = WeatherForecast.AtPlace(now, data.Offset, data.Days);
        var fetchedLocal = WeatherForecast.AtPlace(data.FetchedAtUtc, data.Offset, data.Days);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var days = data.Days.Where(day => day is not null && day.Date >= today && day.Date < today.AddDays(ShownDays))
            .OrderBy(day => day.Date).ToArray();
        if (days.Length != ShownDays || days.Where((day, i) => day.Date != today.AddDays(i) ||
                !double.IsFinite(day.MinC) || !double.IsFinite(day.MaxC) || day.MinC > day.MaxC ||
                day.PrecipitationProbability is < 0 or > 100).Any()) return null;
        var stale = fromCache && (age >= FreshFor || DateOnly.FromDateTime(fetchedLocal.DateTime) != today);
        var byDay = data.Days.Where(day => day?.Hours is not null).SelectMany(day => day.Hours)
            .Where(hour => hour is not null && hour.Time != default).OrderBy(hour => hour.Time)
            .DistinctBy(hour => hour.Time).Select(hour => data.NullableMetrics ? hour : CleanLegacyHour(hour))
            .ToLookup(hour => DateOnly.FromDateTime(hour.Time.DateTime));
        var safeDays = days.Select(day => day with
        {
            Hours = byDay[day.Date].ToArray(),
            Icon = !data.NullableMetrics && day.Icon == 0 ? null : day.Icon,
            MoonPhase = day.MoonPhase ?? "",
            Description = day.Description ?? "",
            Symbol = day.Symbol ?? "",
        }).ToArray();
        var current = data.Now;
        if (current is not null)
        {
            var observedAge = now - current.ObservedAt;
            if (current.ObservedAt == default || !double.IsFinite(current.TempC) ||
                observedAge > CurrentMaxAge || observedAge < TimeSpan.FromMinutes(-5)) current = null;
            else
            {
                if (!data.NullableMetrics) current = CleanLegacyNow(current);
                current = current with { ObservedAt = WeatherForecast.AtPlace(current.ObservedAt, data.Offset, data.Days) };
            }
        }
        return new WeatherForecast(safeDays, current, data.FetchedAtUtc, fetchedLocal, localNow.Offset,
            fromCache, stale, refreshFailed, data.Provider ?? "", stale ? "" : data.Summary ?? "");
    }

    // 旧版把缺失值写成 0，或把气温写作体感。仅清除无法分辨真假的旧值；新版里的真实零值完整保留。
    private static double? LegacyNumber(double? value) => value == 0 ? null : value;
    private static WeatherHour CleanLegacyHour(WeatherHour h) => h with
    {
        Icon = h.Icon == 0 ? null : h.Icon, FeelsC = h.FeelsC == h.TempC ? null : h.FeelsC, PrecipitationMm = LegacyNumber(h.PrecipitationMm),
        WindKph = LegacyNumber(h.WindKph), Humidity = LegacyNumber(h.Humidity), PressureHpa = LegacyNumber(h.PressureHpa),
        Uv = LegacyNumber(h.Uv), VisibilityKm = LegacyNumber(h.VisibilityKm),
    };
    private static WeatherNow CleanLegacyNow(WeatherNow n) => n with
    {
        Icon = n.Icon == 0 ? null : n.Icon, FeelsC = n.FeelsC == n.TempC ? null : n.FeelsC, Humidity = LegacyNumber(n.Humidity),
        DewPointC = LegacyNumber(n.DewPointC), PressureHpa = LegacyNumber(n.PressureHpa), WindKph = LegacyNumber(n.WindKph),
        WindGustKph = LegacyNumber(n.WindGustKph), Uv = LegacyNumber(n.Uv), VisibilityKm = LegacyNumber(n.VisibilityKm),
        CloudCover = LegacyNumber(n.CloudCover),
    };

    // 最多保留 8 份预报，不写入原始坐标、地点名称或搜索历史。缓存损坏/不可写不影响联网获取。
    // 文件名带 schema 版本：结构变化时旧快照直接失效，避免缺字段的反序列化结果流入界面。
    private static readonly object CacheLock = new();
    private static Snapshot[]? entries;
    private static string CachePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DesktopOrganizer", "Cache", "weather-msn-7d-v2.json");

    private static Snapshot? ReadCached(string key)
    {
        lock (CacheLock)
        {
            if (entries is null)
            {
                entries = [];
                try
                {
                    using var file = File.OpenRead(CachePath);
                    if (file.Length is > 0 and <= MaxCacheBytes)
                        entries = (JsonSerializer.Deserialize<Snapshot?[]>(file) ?? []).OfType<Snapshot>().Take(MaxPlaces).ToArray();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
            return Array.Find(entries, entry => entry.Key == key);
        }
    }

    private static void SaveCached(Snapshot fresh)
    {
        lock (CacheLock)
        {
            if (entries?.Any(old => old.Key == fresh.Key && old.FetchedAtUtc > fresh.FetchedAtUtc) == true) return;
            entries = (entries ?? []).Where(old => old.Key != fresh.Key && fresh.FetchedAtUtc - old.FetchedAtUtc <= MaxAge)
                .Prepend(fresh).Take(MaxPlaces).ToArray();
            string? temporary = null;
            try
            {
                var path = CachePath;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
                // 一份含逐时指标的快照远大于原先的七张日卡；仅保留可被下次读取的文件。
                for (var keep = entries.Length - 1; bytes.Length > MaxCacheBytes && keep > 0; keep--)
                    bytes = JsonSerializer.SerializeToUtf8Bytes(entries[..keep]);
                if (bytes.Length > MaxCacheBytes) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            finally
            {
                if (temporary is not null)
                {
                    try { File.Delete(temporary); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }
}
