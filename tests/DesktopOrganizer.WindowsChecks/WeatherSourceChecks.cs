using System.Reflection;
using System.Windows.Threading;
using DesktopOrganizer.Services;

internal static partial class Program
{
    /// <summary>MSN 天气数据源：自动定位链、地名反查、七日预报与实况。</summary>
    private static async Task VerifyMsnWeather()
    {
        var service = new MsnWeatherService();

        // 1) 地名搜索：与 Windows 天气同一套地名库
        var places = await service.SearchPlacesAsync("海淀", CancellationToken.None);
        Check(places.Count > 0, "MSN place search returns candidates for a district name");
        Check(places[0].Latitude is >= -90 and <= 90 && places[0].Longitude is >= -180 and <= 180
            && !string.IsNullOrWhiteSpace(places[0].Name), "Place search yields valid coordinates and a display name");
        Console.WriteLine($"  搜索“海淀” → {places.Count} 条，首条：{places[0].Name} [{places[0].Region}] "
            + $"{places[0].Latitude:0.000},{places[0].Longitude:0.000}");

        // 2) 坐标反查地名：自动定位后用它显示城市名
        var described = await service.DescribeAsync(39.91, 116.39, CancellationToken.None);
        Check(described is { Name.Length: > 0 }, "Reverse geocoding names a coordinate");
        Console.WriteLine($"  反查 39.91,116.39 → {described?.Name} [{described?.Region}]");

        // 3) 七日预报 + 实况
        var forecast = await service.GetForecastAsync(places[0], forceRefresh: true, CancellationToken.None);
        Check(forecast.Days.Count == 7, "Forecast window is exactly seven days from today");
        Check(forecast.Days.Select((day, i) => day.Date == forecast.Days[0].Date.AddDays(i)).All(ok => ok),
            "Forecast days are consecutive and start today");
        Check(forecast.Days.All(day => day.MinC <= day.MaxC && double.IsFinite(day.MinC) && double.IsFinite(day.MaxC)),
            "Every forecast day has sane min/max temperatures");
        Check(forecast.Days.All(day => !string.IsNullOrWhiteSpace(day.Symbol)),
            "Every forecast day carries an MSN weather symbol");
        Check(forecast.Days.All(day => day.PrecipitationProbability is null or (>= 0 and <= 100)),
            "Precipitation probability stays within 0-100");
        Check(forecast.Now is { } now && double.IsFinite(now.TempC) && now.ObservedAt.Year >= 2020,
            "Current conditions are present with a real observation time");
        Check(forecast.Provider.Length > 0, "Forecast reports its data provider");

        Console.WriteLine($"  地点 {forecast.Days[0].Date} 起 7 天，数据源 {forecast.Provider}，"
            + $"偏移 {forecast.Offset:hh\\:mm}");
        foreach (var day in forecast.Days)
            Console.WriteLine($"    {day.Date:MM-dd} {day.Description,-8} {day.Symbol,-5} "
                + $"{day.MinC,5:0}~{day.MaxC,-5:0}° 降水{day.PrecipitationProbability?.ToString() ?? "-",4}%");
        if (forecast.Now is { } current)
            Console.WriteLine($"  实况 {current.Description} {current.TempC:0}° 体感{current.FeelsC:0}° "
                + $"湿度{current.Humidity:0}% {current.WindDirection}{current.WindKph:0}km/h "
                + $"UV{current.Uv:0}({current.UvDescription}) 能见{current.VisibilityKm:0.0}km "
                + $"气压{current.PressureHpa:0}hPa AQI{current.Aqi:0}({current.AqiSeverity})");

        // 4) 缓存命中：第二次请求不再走网络
        var cached = await service.GetForecastAsync(places[0], forceRefresh: false, CancellationToken.None);
        Check(cached.FromCache && !cached.IsStale, "Second request within the hour is served from cache");

        // 5) 图标映射：符号与中文描述都要落到具体图形
        var glyph = typeof(DesktopOrganizer.Views.WeatherPage)
            .GetMethod("Glyph", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cases = new (string Symbol, string Text)[]
        {
            ("d000", "晴朗"), ("n000", "晴朗"), ("d200", "局部多云"), ("d300", "多云"),
            ("d500", "雾"), ("d600", "小雨"), ("n700", "小雪"), ("d900", "雷阵雨"),
        };
        var shapes = new HashSet<string>();
        foreach (var (symbol, text) in cases)
        {
            var geometry = (System.Windows.Media.Geometry)glyph.Invoke(null, new object[] { symbol, text })!;
            Check(geometry is not null, $"Symbol {symbol} ({text}) maps to a glyph");
            shapes.Add(geometry.ToString());
        }
        Check(shapes.Count >= 5, "Distinct weather symbols map to distinct glyphs");
        Console.WriteLine($"  {cases.Length} 个符号 → {shapes.Count} 种图形");

        // 6) 网络定位兜底：拿不到就当不可用，不能抛异常
        var byIp = await WeatherIpLocator.TryLocateAsync(CancellationToken.None);
        Console.WriteLine(byIp is null
            ? "  网络定位：本次不可用（已安全回落）"
            : $"  网络定位：{byIp.Name} [{byIp.Region}] {byIp.Latitude:0.00},{byIp.Longitude:0.00}");
        Check(byIp is null || (byIp.Latitude is >= -90 and <= 90 && byIp.Longitude is >= -180 and <= 180),
            "IP fallback either fails safely or returns valid coordinates");
    }
}
