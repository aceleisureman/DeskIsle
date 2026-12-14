using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DesktopOrganizer.Services;
using DesktopOrganizer.Views;
using ShapePath = System.Windows.Shapes.Path;

internal static partial class Program
{
    /// <summary>用本地预报驱动真实 WPF 页面；界面检查不依赖设备定位、网络或当地天气。</summary>
    private static async Task VerifyWeatherPage(string output)
    {
        var page = new WeatherPage(null);
        var forecast = WeatherPageFixture();
        T Ui<T>(string name) where T : FrameworkElement =>
            page.FindName(name) as T ?? throw new InvalidOperationException($"Missing weather control: {name}");
        ThemeApplier.Apply(page, PanelPalette.Create(light: false, Colors.SteelBlue));
        var host = new Window
        {
            Width = 1000, Height = 900, Left = -20000, Top = -20000,
            ShowActivated = false, Topmost = false, WindowStyle = WindowStyle.None,
            Content = page, Background = (Brush)new BrushConverter().ConvertFromString("#1B1D23")!,
        };
        try
        {
            host.Show();
            // 从 LoadAsync 已拿到预报后的状态进入渲染，不调用 EnterPage，也不启动刷新计时器。
            typeof(WeatherPage).GetField("_active", PrivateInstance)!.SetValue(page, true);
            typeof(WeatherPage).GetField("_forecast", PrivateInstance)!.SetValue(page, forecast);
            Ui<FrameworkElement>("ForecastBody").Visibility = Visibility.Visible;
            typeof(WeatherPage).GetMethod("Render", PrivateInstance)!.Invoke(page, null);
            page.UpdateLayout();
            await Drain();

            var heroTemp = Ui<TextBlock>("HeroTemp");
            var heroUnit = Ui<TextBlock>("HeroUnit");
            var dayStrip = Ui<ListBox>("DayStrip");
            var detailCards = Ui<ItemsControl>("DetailCards");
            var chart = Ui<Canvas>("ChartCanvas");
            var legend = Ui<TextBlock>("LegendText");
            var caption = Ui<TextBlock>("ChartDayCaption");
            bool ChartText(string text) => chart.Children.OfType<TextBlock>().Any(t => t.Text == text);
            ShapePath[] Series() => chart.Children.OfType<ShapePath>()
                .Where(p => p.Stroke is not null && p.Data is not null && !p.Data.Bounds.IsEmpty).ToArray();

            Check(heroTemp.Text == "10" && heroUnit.Text == "°C" && Ui<TextBlock>("HeroDescription").Text == "晴"
                && HasWeatherArtwork(Ui<Image>("HeroArt")), "Hero shows the observation and its weather artwork");
            Check(dayStrip.Items.Count == 7 && Enumerable.Range(0, 7).All(i =>
            {
                if (dayStrip.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem chip) return false;
                var image = WeatherDescendants<Image>(chip).SingleOrDefault();
                var day = forecast.Days[i];
                var label = AutomationProperties.GetName(chip);
                var text = WeatherDescendants<TextBlock>(chip).Select(t => t.Text).ToArray();
                return image is not null && HasWeatherArtwork(image) && BindingOperations.IsDataBound(image, Image.SourceProperty)
                    && label.Contains($"{day.Date:MM/dd}") && label.Contains(day.Description)
                    && text.Contains($"{day.MaxC:0}°") && text.Contains($"{day.MinC:0}°");
            }), "All seven day cards bind artwork, date, condition and actual high/low temperatures");
            Check(Ui<StackPanel>("MetricTabs").Children.OfType<RadioButton>().Count() == 7, "Metric tabs expose seven metrics");
            Capture(host, Path.Combine(output, "weather-page.png"));

            var scroll = Ui<ScrollViewer>("PageScroll");
            scroll.ScrollToEnd();
            await Drain();
            var cards = detailCards.Items.Cast<WeatherDetail>().ToArray();
            Check(cards.Length == 11 && cards.All(c => c.Status.Length > 0 && c.Note.Length > 0)
                && cards.Any(c => c is { Label: "湿度", Value: "62", Visual: DetailVisual.Gauge })
                && cards.Any(c => c is { Label: "空气质量指数", Value: "—", Visual: DetailVisual.None }),
                "Detail cards distinguish available observations from missing air quality");
            var hosts = WeatherDescendants<Canvas>(detailCards).Where(c => c.Name == "DetailVisualHost").ToArray();
            Check(hosts.Length == cards.Length && hosts.All(c => c.DataContext is WeatherDetail detail
                && (detail.Visual == DetailVisual.None
                    ? c.Visibility == Visibility.Collapsed && c.Children.Count == 0
                    : c.Visibility == Visibility.Visible && c.Children.Count > 0)),
                "Available indicators are drawn and missing indicators have no drawing");
            Capture(host, Path.Combine(output, "weather-page-details.png"));
            scroll.ScrollToTop();
            dayStrip.SelectedIndex = 1;
            await Drain();
            Check(caption.Text.Contains($"{forecast.Days[1].Date:MM/dd}") && ChartText("12°")
                && Series().Any(p => p.StrokeDashArray is { Count: > 0 }),
                "Selecting a forecast date displays that day's temperatures and the feels-like curve");
            Ui<RadioButton>("TabPrecip").IsChecked = true;
            await Drain();
            var rainCurves = Series();
            Check(legend.Text.Contains("降水") && legend.Text.Contains("mm") && rainCurves.Length == 1
                && PathGeometry.CreateFromGeometry(rainCurves[0].Data).Figures is { Count: 2 } figures
                && figures.All(f => f.Segments.Count > 0) && ChartText("02:00") && ChartText("—"),
                "Rain plots two real runs including zero and leaves the missing 02:00 hour unconnected");
            Capture(host, Path.Combine(output, "weather-page-precip.png"));

            Ui<RadioButton>("TabUv").IsChecked = true;
            await Drain();
            Check(Series().Length == 0 && ChartText("所选时段暂无紫外线指数数据") && ChartText("00:00"),
                "A missing metric retains the time axis without inventing a UV curve");
            Ui<RadioButton>("TabOverview").IsChecked = true;
            dayStrip.SelectedIndex = 3;
            await Drain();
            Check(caption.Text.Contains($"{forecast.Days[3].Date:MM/dd}") && Series().Length == 0 && ChartText("所选时段暂无逐小时预报"),
                "Selecting a day with no hours shows its empty state instead of borrowing another day's weather");
            Capture(host, Path.Combine(output, "weather-page-day4.png"));

            dayStrip.SelectedIndex = 1;
            Ui<Button>("UnitToggle").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain();
            Check(heroTemp.Text == "50" && heroUnit.Text == "°F" && dayStrip.SelectedIndex == 1
                && legend.Text.Contains("°F") && ChartText($"{53.6:0.#}°"),
                "Switching units converts the observation and the selected day's hourly forecast");
        }
        finally
        {
            page.LeavePage();
            host.Close();
        }
    }

    private static WeatherForecast WeatherPageFixture()
    {
        var now = DateTimeOffset.UtcNow;
        // 样例地点始终在中午，避免运行机器恰好跨过午夜，明天在检查过程中变成今天。
        var local = now.ToOffset(TimeSpan.FromHours(12 - now.Hour));
        var midnight = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset);
        var days = Enumerable.Range(0, 7).Select(i =>
        {
            var start = midnight.AddDays(i);
            var (description, symbol) = i == 1 ? ("小雨", "d600") : ("多云", "d300");
            IEnumerable<int> times = i switch
            {
                0 => Enumerable.Range(0, 24),
                1 => [0, 1, 3, 4],
                _ => [],
            };
            var hours = times.Select(h =>
            {
                var temp = i == 0 ? 9 + Math.Min(h, 12) / 2 : 12 + h;
                return new WeatherHour(start.AddHours(h), description, symbol, null, temp, temp - 2,
                    PrecipitationMm: i == 1 ? h : 0, PrecipitationChance: i == 1 ? h * 20 : 0,
                    WindKph: 8, Humidity: 62, PressureHpa: 1010, Uv: null, VisibilityKm: 15);
            }).ToArray();
            return new WeatherDay(DateOnly.FromDateTime(start.DateTime), description, symbol, null, 5 + i, 15 + i,
                80, i == 1 ? 8 : 0, 0, hours, "上弦月", start.AddHours(6), start.AddHours(18));
        }).ToArray();
        var observation = new WeatherNow("晴", "d000", null, 10, 8, 62, 4, 1010, 8, 12, "北", 2, "低",
            15, 10, Aqi: null, AqiSeverity: null, PrimaryPollutant: null, ObservedAt: now);
        return new WeatherForecast(days, observation, now, local, local.Offset, false, false, false, "示例预报", "");
    }

    private static bool HasWeatherArtwork(Image image) =>
        image.Source is DrawingImage { Drawing: { } drawing } && !drawing.Bounds.IsEmpty;

    private static IEnumerable<T> WeatherDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in WeatherDescendants<T>(child)) yield return descendant;
        }
    }
}
