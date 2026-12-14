using System.Globalization;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

/// <summary>指示图形类型。</summary>
internal enum DetailVisual
{
    None, Trend, Gauge, Arc, Compass, SunPath, MoonPhase, Bar
}

/// <summary>
/// 天气详细信息卡片：对齐 Windows 天气的“详细信息”面板。
/// 每张卡片 = 指标标签 + 大数值 + 图形指示 + 状态词 + 一句说明。
/// </summary>
internal sealed record WeatherDetail(
    string Label, string Value, string Unit, string Status, string Note, DetailVisual Visual, double Progress,
    string? SecondaryValue = null, string? SecondaryLabel = null);

internal static class WeatherDetailBuilder
{
    /// <summary>整理 11 项天气指标。实况取观测，趋势和累计值单独注明预报时段。</summary>
    internal static IReadOnlyList<WeatherDetail> Build(WeatherForecast forecast, bool fahrenheit = false)
    {
        var now = forecast.Now;
        var today = forecast.Days[0];
        var hours = forecast.NextHours();
        var list = new List<WeatherDetail>(11);
        var unit = fahrenheit ? "°F" : "°C";
        string Temperature(double? c) => c is { } v ? Number(fahrenheit ? v * 1.8 + 32 : v) : "—";
        string Interval(WeatherHour start, WeatherHour end) =>
            $"当地 {start.Time:MM/dd HH:mm} 至 {end.Time:MM/dd HH:mm}";

        var temps = hours.Where(h => h.TempC.HasValue).ToArray();
        var tempDelta = temps.Length >= 2 ? temps[^1].TempC - temps[0].TempC : null;
        var tempNote = $"今日预报 {Temperature(today.MinC)}～{Temperature(today.MaxC)}{unit}。";
        if (tempDelta is { } change)
            tempNote += $"{Interval(temps[0], temps[^1])}的预报气温{Trend(change, 1)}。";
        list.Add(new("温度", Temperature(now?.TempC), unit, now is null ? "暂无近期实况" : "实况气温",
            tempNote, tempDelta.HasValue ? DetailVisual.Trend : DetailVisual.None, Normalize(tempDelta, -8, 8)));

        // 体感温度
        var feels = now?.FeelsC;
        var feelsGap = feels - now?.TempC;
        list.Add(new("体感温度", Temperature(feels), unit, feelsGap switch
            {
                null => "暂无近期实况",
                <= -3 => "偏冷",
                <= -1 => "略凉",
                < 1 => "舒适",
                < 3 => "偏暖",
                _ => "闷热",
            },
            feelsGap is not { } gap ? "未提供体感温度。" : Math.Abs(gap) < 1 ? "体感与气温接近。"
                : $"体感比气温{(gap > 0 ? "高" : "低")} {Number(Math.Abs(gap) * (fahrenheit ? 1.8 : 1))}{unit}。",
            feelsGap.HasValue ? DetailVisual.Trend : DetailVisual.None, Normalize(feelsGap, -8, 8)));

        // 风速 + 阵风 + 罗盘
        var wind = now?.WindKph;
        var gust = now?.WindGustKph;
        var bearing = now?.WindDirectionDegrees ?? Bearing(now?.WindDirection);
        var direction = now?.WindDirection is { Length: > 0 } windText && !string.IsNullOrWhiteSpace(windText) ? windText
            : now?.WindDirectionDegrees is { } degrees ? $"{Number(degrees)}°" : null;
        list.Add(new("风速", Number(wind), "公里/小时", wind is { } speed ? BeaufortName(speed) : "暂无风速",
            direction is null ? "未提供风向。" : $"风向：{direction}。",
            bearing.HasValue && wind != 0 ? DetailVisual.Compass : wind.HasValue ? DetailVisual.Bar : DetailVisual.None,
            bearing.HasValue && wind != 0 ? bearing.Value / 360 : Normalize(wind, 0, 40),
            gust.HasValue ? Number(gust) : null, gust.HasValue ? "阵风 · km/h" : null));

        // 降水：未来 24 小时累计
        var rainCount = hours.Count(h => h.PrecipitationMm.HasValue);
        var complete = rainCount == 24 && hours.Count == 24 &&
                       hours.Skip(1).Select((h, i) => h.Time - hours[i].Time).All(span => span == TimeSpan.FromHours(1));
        var rain = complete ? hours.Sum(h => h.PrecipitationMm!.Value) : (double?)null;
        var chances = hours.Where(h => h.PrecipitationChance.HasValue).Select(h => h.PrecipitationChance!.Value).ToArray();
        var rainNote = complete ? "当前整点起 24 小时的累计雨量预报。"
            : $"未来 24 小时中仅有 {rainCount} 个整点提供雨量，不计算完整累计值。";
        if (chances.Length > 0) rainNote += $"已提供的 {chances.Length} 个小时中，最高降水概率 {chances.Max()}%。";
        list.Add(new("降水", Number(rain), "毫米", rain switch
        {
            null => "逐时雨量不完整", 0 => "预计无雨", < 10 => "小雨", < 25 => "中雨", < 50 => "大雨", _ => "强降雨"
        }, rainNote, rain.HasValue ? DetailVisual.Bar : DetailVisual.None, Normalize(rain, 0, 20)));

        // 湿度
        var humidity = now?.Humidity;
        list.Add(new("湿度", Number(humidity), "%", humidity switch
            {
                null => "暂无近期实况",
                < 30 => "干燥",
                < 50 => "偏干",
                < 70 => "普通",
                < 85 => "潮湿",
                _ => "很潮湿",
            }, now?.DewPointC is { } dew ? $"露点 {Temperature(dew)}{unit}。" : "未提供露点温度。",
            humidity.HasValue ? DetailVisual.Gauge : DetailVisual.None, Normalize(humidity, 0, 100)));

        // 紫外线
        var uv = now?.Uv;
        list.Add(new("紫外线", Number(uv), "", uv switch
            {
                null => "暂无近期实况",
                < 3 => "低",
                < 6 => "中等",
                < 8 => "高",
                < 11 => "很高",
                _ => "极高",
            }, now?.UvDescription is { Length: > 0 } desc ? $"紫外线强度：{desc}。"
                : uv.HasValue ? "最近实况的紫外线指数。" : "未提供紫外线指数。",
            uv.HasValue ? DetailVisual.Arc : DetailVisual.None, Normalize(uv, 0, 12)));

        // 空气质量
        var aqi = now?.Aqi;
        list.Add(new("空气质量指数", Number(aqi), "", aqi is null ? "暂无近期实况"
            : now?.AqiSeverity is { Length: > 0 } grade ? grade : "实况指数",
            now?.PrimaryPollutant is { Length: > 0 } pollutant ? $"主要污染物：{pollutant}。" : "暂无污染物数据。",
            aqi.HasValue ? DetailVisual.Arc : DetailVisual.None, Normalize(aqi, 0, 300)));

        // 能见度
        var visibility = now?.VisibilityKm;
        list.Add(new("能见度", Number(visibility), "公里", visibility switch
            {
                null => "暂无近期实况",
                >= 20 => "极好",
                >= 10 => "良好",
                >= 5 => "一般",
                >= 2 => "较差",
                _ => "很差",
            }, visibility.HasValue ? "实况能见距离。" : "未提供能见度。",
            visibility.HasValue ? DetailVisual.Bar : DetailVisual.None, Normalize(visibility, 0, 30)));

        // 气压：看未来 3 小时
        var pressure = now?.PressureHpa;
        var next3 = forecast.NextHours(3).Where(h => h.PressureHpa.HasValue).ToArray();
        var pressureDelta = next3.Length >= 2 ? next3[^1].PressureHpa - next3[0].PressureHpa : null;
        list.Add(new("气压", Number(pressure), "hPa",
            pressure.HasValue ? "实况气压" : "暂无近期实况",
            pressureDelta is { } delta ? $"{Interval(next3[0], next3[^1])}的预报气压{Trend(delta, 1)}。"
                : "逐时气压数据不足，暂无法判断趋势。",
            pressureDelta.HasValue ? DetailVisual.Trend : DetailVisual.None, Normalize(pressureDelta, -5, 5)));

        // 太阳：日出日落 + 昼长
        list.Add(new("太阳",
            today.Sunrise is { } sunrise ? sunrise.ToString("HH:mm", CultureInfo.InvariantCulture) : "—",
            "", today.Sunset is { } sunset ? $"日落 {sunset:HH:mm}" : "暂无日落时间",
            DayLengthNote(today), today.Sunrise.HasValue && today.Sunset.HasValue ? DetailVisual.SunPath : DetailVisual.None, 0.5));

        // 月相
        var phase = today.MoonPhase;
        var moon = MoonProgress(phase);
        list.Add(new("月相", string.IsNullOrWhiteSpace(phase) ? "—" : phase, "", "当地今日",
            string.IsNullOrWhiteSpace(phase) ? "未提供当天月相。" : "日历中的月相预报。",
            moon.HasValue ? DetailVisual.MoonPhase : DetailVisual.None, moon.GetValueOrDefault()));

        return list;
    }

    private static string Number(double? value) =>
        value is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) : "—";

    private static string Trend(double delta, double threshold) =>
        delta > threshold ? "上升" : delta < -threshold ? "下降" : "稳定";

    private static double Normalize(double? value, double min, double max) =>
        value is { } v && max > min ? Math.Clamp((v - min) / (max - min), 0, 1) : 0;

    // 只有实况有明确的方位名才转换为罗盘角度；风速本身没有方向。
    private static double? Bearing(string? text) => text?.Trim().TrimEnd('风').ToUpperInvariant() switch
    {
        "北" or "N" => 0, "北东北" or "NNE" => 22.5, "东北" or "NE" => 45, "东东北" or "ENE" => 67.5,
        "东" or "E" => 90, "东东南" or "ESE" => 112.5, "东南" or "SE" => 135, "南东南" or "SSE" => 157.5,
        "南" or "S" => 180, "南西南" or "SSW" => 202.5, "西南" or "SW" => 225, "西西南" or "WSW" => 247.5,
        "西" or "W" => 270, "西西北" or "WNW" => 292.5, "西北" or "NW" => 315, "北西北" or "NNW" => 337.5,
        _ => null
    };

    private static string BeaufortName(double kph) => kph switch
    {
        < 1 => "无风",
        < 6 => "软风",
        < 12 => "轻风",
        < 20 => "微风",
        < 29 => "和风",
        < 39 => "清劲风",
        < 50 => "强风",
        < 62 => "疾风",
        < 75 => "大风",
        _ => "烈风",
    };

    private static string DayLengthNote(WeatherDay day)
    {
        if (day.Sunrise is not { } rise || day.Sunset is not { } set || set <= rise) return "暂无完整的日出日落时间。";
        var span = set - rise;
        var text = span.TotalMinutes >= 60
            ? $"{(int)span.TotalHours} 小时 {span.Minutes} 分钟"
            : $"{span.Minutes} 分钟";
        return $"白昼时长 {text}。";
    }

    /// <summary>把月相名映射到圆盘填充比例，用于画月相圆。</summary>
    private static double? MoonProgress(string phase) => phase?.Trim() switch
    {
        "新月" => 0,
        "蛾眉月" or "娥眉月" or "娥眉月相" => 0.15,
        "上弦月" => 0.5,
        "盈凸月" => 0.75,
        "满月" => 1.0,
        "亏凸月" => 0.75,
        "下弦月" => 0.5,
        "残月" => 0.15,
        _ => null,
    };
}
