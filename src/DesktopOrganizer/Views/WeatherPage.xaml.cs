using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DesktopOrganizer.Services;
// UseWindowsForms 让 System.Drawing 进入全局 using，同名类型必须显式指向 WPF。
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using Size = System.Windows.Size;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Path = System.Windows.Shapes.Path;

namespace DesktopOrganizer.Views;

public partial class WeatherPage : System.Windows.Controls.UserControl
{
    private enum Metric { Overview, Precipitation, Wind, Humidity, Pressure, Uv, Visibility }

    private readonly AppSettings? _settings;
    private readonly MsnWeatherService _weather = new();
    private readonly DispatcherTimer _calendarClock;
    private CancellationTokenSource? _load, _lookup;
    private WeatherPlace? _manual;
    private WeatherPlace? _displayedPlace;
    private WeatherForecast? _forecast;
    private DateTimeOffset _nextUpdate;
    private bool _active, _useDevice, _canReturn, _composing;
    private bool _fahrenheit;
    private Metric _metric = Metric.Overview;
    private int _selectedDay;
    private bool _updatingDayStrip;
    private long _ignoreEnterUntil;

    private bool IsRequestingLocation { get; set; }
    internal bool IsLocationInteractionActive => IsRequestingLocation || _composing || Environment.TickCount64 < _ignoreEnterUntil
        || (PlaceQuery.IsKeyboardFocusWithin && Mouse.LeftButton == MouseButtonState.Pressed);

    internal WeatherPage(AppSettings? settings)
    {
        _settings = settings;
        // 与 Windows 天气一致：没有手动指定地点时默认自动定位，不先弹选择框。
        _useDevice = settings?.WeatherManualPlace is null || settings.WeatherUseDeviceLocation;
        if (settings?.WeatherManualPlace is { } saved && !string.IsNullOrWhiteSpace(saved.Name)
            && saved.Latitude is >= -90 and <= 90 && saved.Longitude is >= -180 and <= 180)
            _manual = saved;

        InitializeComponent();
        ApplyWeatherTheme(light: false);
        TextCompositionManager.AddPreviewTextInputStartHandler(PlaceQuery, (_, _) => _composing = true);
        PlaceQuery.AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler((_, _) =>
        {
            if (_composing) _ignoreEnterUntil = Environment.TickCount64 + 100;
            _composing = false;
        }), true);
        PlaceQuery.LostKeyboardFocus += (_, _) => _composing = false;
        _calendarClock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMinutes(1) };
        _calendarClock.Tick += OnCalendarTick;
        // 图表按容器宽度重排，窗口拉伸后不留下旧坐标。
        ChartCanvas.SizeChanged += (_, _) => { if (_active) DrawChart(); };
        IsVisibleChanged += (_, e) => { if (e.NewValue is true && _active) DrawChart(); };
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += OnSystemDisplayChanged;
            if (_skyStyle is { } style) ApplyWeatherTheme(style.Light, style.Opacity);
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= OnSystemDisplayChanged;
            // 刻意不丢 _forecast：页面切走再切回来要立刻还原上次画面，
            // 而不是先白屏再去定位。过期与否交给 _nextUpdate / LocalDay 判定。
        };
    }

    internal void EnterPage()
    {
        _active = true;
        // 自动模式直接进入定位链：Windows 定位 → 网络定位 → 上次地点，全部失败才让用户选。
        _ = LoadAsync(_useDevice, _manual);
    }

    internal void LeavePage()
    {
        _active = false;
        _calendarClock.Stop();
        CancelLoad();
        CancelLookup();
        _composing = false;
        _ignoreEnterUntil = 0;
    }

    private void CancelLoad()
    {
        var request = _load;
        _load = null;
        IsRequestingLocation = false;
        request?.Cancel();
    }

    private void CancelLookup()
    {
        var request = _lookup;
        _lookup = null;
        request?.Cancel();
        SearchButton.IsEnabled = true;
    }

    private void OpenPicker(string message = "", bool canReturn = false)
    {
        _calendarClock.Stop();
        CancelLoad();
        CancelLookup();
        HideSkeleton();
        _canReturn = canReturn && (_manual is not null || _useDevice);
        _forecast = null;
        ForecastBody.Visibility = ChangePlaceButton.Visibility = RefreshButton.Visibility = Visibility.Collapsed;
        ChipPlace.Text = "预报地点";
        StatusText.Text = "";
        Picker.Visibility = Visibility.Visible;
        PlaceQuery.Clear();
        PlaceResults.ItemsSource = null;
        PickerStatus.Text = message;
        CancelPickerButton.Visibility = _canReturn ? Visibility.Visible : Visibility.Collapsed;
        if (canReturn) PlaceQuery.Focus(); else DeviceButton.Focus();
    }

    internal bool HandleEscape()
    {
        if (_composing || Environment.TickCount64 < _ignoreEnterUntil) return true;
        if (IsRequestingLocation)
        {
            OpenPicker(canReturn: _manual is not null && !_useDevice);
            return true;
        }
        if (Picker.Visibility != Visibility.Visible || !_canReturn) return false;
        _ = LoadAsync(_useDevice, _manual);
        return true;
    }

    private void OnChangePlace(object sender, RoutedEventArgs e) => OpenPicker(canReturn: true);
    private void OnCancelPicker(object sender, RoutedEventArgs e) => _ = LoadAsync(_useDevice, _manual);
    private void OnDevice(object sender, RoutedEventArgs e) => _ = LoadAsync(true, null, remember: true);
    private void OnRefresh(object sender, RoutedEventArgs e) => _ = LoadAsync(_useDevice, _manual, force: true);
    private void OnPlaceChosen(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WeatherPlace place })
            _ = LoadAsync(false, place, remember: true);
    }

    private void OnToggleUnit(object sender, RoutedEventArgs e)
    {
        _fahrenheit = !_fahrenheit;
        UnitToggleText.Text = _fahrenheit ? "°C" : "°F";
        HeroUnit.Text = _fahrenheit ? "°F" : "°C";
        Render();
    }

    private void OnMetricChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded && _forecast is null) return;
        _metric = sender switch
        {
            _ when ReferenceEquals(sender, TabPrecip) => Metric.Precipitation,
            _ when ReferenceEquals(sender, TabWind) => Metric.Wind,
            _ when ReferenceEquals(sender, TabHumidity) => Metric.Humidity,
            _ when ReferenceEquals(sender, TabPressure) => Metric.Pressure,
            _ when ReferenceEquals(sender, TabUv) => Metric.Uv,
            _ when ReferenceEquals(sender, TabVisibility) => Metric.Visibility,
            _ => Metric.Overview,
        };
        DrawChart();
    }

    private void OnDaySelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingDayStrip && DayStrip.SelectedIndex >= 0 && DayStrip.SelectedIndex != _selectedDay)
        {
            _selectedDay = DayStrip.SelectedIndex;
            UpdateChartCaption();
            DrawChart();
        }
    }

    private void Remember(bool device, WeatherPlace? manual)
    {
        _useDevice = device;
        _manual = device ? null : manual;
        if (_settings is null || (_settings.WeatherUseDeviceLocation == _useDevice && _settings.WeatherManualPlace == _manual)) return;
        _settings.WeatherUseDeviceLocation = _useDevice;
        _settings.WeatherManualPlace = _manual;
        _ = _settings.SaveAsync();
    }

    /// <summary>记录本次成功展示的地点，供下次自动定位失败时兜底。</summary>
    private void RememberLastPlace(WeatherPlace place)
    {
        if (_settings is null) return;
        var previous = _settings.WeatherLastPlace;
        if (previous is not null && previous.Name == place.Name
            && Math.Abs(previous.Latitude - place.Latitude) < 0.001
            && Math.Abs(previous.Longitude - place.Longitude) < 0.001) return;
        _settings.WeatherLastPlace = place;
        _ = _settings.SaveAsync();
    }

    private async Task LoadAsync(bool device, WeatherPlace? manual, bool force = false, bool remember = false)
    {
        if (!_active) return;
        if (!device && manual is null) { OpenPicker(); return; }
        CancelLoad();
        CancelLookup();
        using var request = new CancellationTokenSource();
        _load = request;
        bool Current() => _active && ReferenceEquals(_load, request);
        _calendarClock.Stop();
        var now = DateTimeOffset.UtcNow;
        var selectedDate = _forecast is { Days.Count: > 0 } previousForecast
            ? previousForecast.Days[Math.Clamp(_selectedDay, 0, previousForecast.Days.Count - 1)].Date : (DateOnly?)null;
        var previousPlace = _displayedPlace;

        // 有当天数据就一律保留画面——不再要求“手动地点 + 未勾选设备定位”。
        // 原先那道条件让「本地天气」每次进来都先清空，定位链一走就是几十秒的空白。
        bool keepCards = _forecast is { Days.Count: > 0 } previous
            && previous.Days[0].Date == LocalDay(previous, now) && now - previous.FetchedAtUtc < TimeSpan.FromHours(36);

        // 手上还没有数据时，先用上次地点命中磁盘缓存，秒绘一版再接定位。
        if (!keepCards) keepCards = await PaintFromCacheAsync(device, manual, Current);
        if (!Current()) return;

        if (!keepCards)
        {
            _forecast = null;
            ForecastBody.Visibility = Visibility.Collapsed;
            ChipPlace.Text = device ? "本地天气" : manual!.Name;
        }
        Picker.Visibility = Visibility.Collapsed;
        RefreshButton.Visibility = ChangePlaceButton.Visibility = Visibility.Visible;
        RefreshButton.IsEnabled = false;
        // 请求留在后台跑，界面先铺一层骨架。已有画面时不写中间状态：
        // 那一行提示正是“静默刷新”要藏起来的东西。
        if (!keepCards) ShowSkeleton(device ? "正在获取位置…" : $"正在获取「{manual!.Name}」的预报…");
        StatusText.Text = "";
        try
        {
            WeatherPlace place;
            string detail;
            if (device)
            {
                var located = await LocateAsync(request.Token, Current, quiet: keepCards);
                if (!Current()) return;
                if (located is null)
                {
                    if (_displayedPlace is { } last && _forecast is not null)
                    {
                        // 定位全链失败也不能把已经拿到的数据藏起来：恢复画面，只留一句说明。
                        HideSkeleton();
                        ForecastBody.Visibility = Visibility.Visible;
                        if (!keepCards) StatusText.Text = "暂时无法自动定位，仍显示上次的地点。";
                        Render();
                        RefreshButton.IsEnabled = true;
                        _calendarClock.Start();
                        return;
                    }
                    OpenPicker("无法自动定位。可在系统“位置”设置中允许桌面应用访问，或手动选择地点。");
                    return;
                }
                (place, detail) = located.Value;
                if (!keepCards) ShowSkeleton("位置已确定，正在读取预报…");
            }
            else
            {
                place = manual!;
                detail = string.Join(" · ", new[] { "手动选择", place.Region, Coords(place) }
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
            }
            if (remember) Remember(device, manual);
            ChipPlace.Text = place.Name;
            // 已有数据时不再强制刷新：交给缓存新鲜度判定，过期才会真的走网络。
            var forecast = await _weather.GetForecastAsync(place, force, request.Token);
            if (!Current()) return;
            var selectedDay = previousPlace == place && selectedDate.HasValue
                ? Math.Max(0, forecast.Days.ToList().FindIndex(day => day.Date == selectedDate.Value)) : 0;
            // 解析结果落地后的加工在后台线程完成，UI 线程只做一次赋值。
            var plan = await BuildRenderPlanAsync(forecast, selectedDay, request.Token);
            if (!Current()) return;
            _forecast = forecast;
            _displayedPlace = place;
            _selectedDay = selectedDay;
            PlaceDetail.Text = detail;
            RememberLastPlace(place);
            var source = forecast.RefreshFailed ? (forecast.IsStale ? "更新失败，显示较早缓存" : "更新失败，显示缓存")
                : forecast.FromCache ? "已缓存" : "已更新";
            UpdateInfo.Text = $"{source} · 当地 {forecast.FetchedAtLocal:MM/dd HH:mm} · {forecast.Provider}";
            StatusText.Text = "";
            ForecastBody.Visibility = Visibility.Visible;
            _nextUpdate = forecast.RefreshFailed ? DateTimeOffset.UtcNow.AddMinutes(15) : forecast.FetchedAtUtc.AddHours(1);
            _calendarClock.Start();
            ApplyRenderPlan(plan);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            if (IsRequestingLocation) OpenPicker("无法读取设备位置，可重试或手动选择地点。", remember && !_useDevice && _manual is not null);
            else if (!keepCards)
            {
                HideSkeleton();
                StatusText.Text = ex is InvalidOperationException ? ex.Message : "暂时无法获取天气，请刷新或切换地点。";
            }
            // 已有画面就保持安静：静默刷新失败不该把用户已经看到的内容换成一句报错。
        }
        finally
        {
            if (Current())
            {
                _load = null;
                IsRequestingLocation = false;
                RefreshButton.IsEnabled = true;
            }
        }
    }

    /// <summary>
    /// 用上次地点的磁盘缓存先画一版，好在定位链跑完之前就有内容。
    /// 返回 true 表示已经渲染出可显示的数据。
    /// </summary>
    private async Task<bool> PaintFromCacheAsync(bool device, WeatherPlace? manual, Func<bool> current)
    {
        var place = (!device ? manual : null) ?? _displayedPlace ?? _settings?.WeatherLastPlace;
        if (place is null || string.IsNullOrWhiteSpace(place.Name)) return false;

        try
        {
            // forceRefresh: false 才会命中 MsnWeatherService 的磁盘缓存；新鲜时连网络都不发。
            var cached = await _weather.GetForecastAsync(place, forceRefresh: false, CancellationToken.None);
            if (!current() || cached.Days.Count == 0) return false;
            _forecast = cached;
            _displayedPlace = place;
            ChipPlace.Text = place.Name;
            PlaceDetail.Text = string.Join(" · ", new[] { "上次地点", place.Region, Coords(place) }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
            UpdateInfo.Text = $"已缓存 · 当地 {cached.FetchedAtLocal:MM/dd HH:mm} · {cached.Provider}";
            StatusText.Text = "";
            ForecastBody.Visibility = Visibility.Visible;
            Render();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"读取天气缓存失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 自动定位链，行为对齐 Windows 自带天气：
    /// 1) Windows 定位（精确，可获取误差半径）；2) 网络出口 IP 推断城市；3) 上次成功使用的地点。
    /// 返回 null 表示全部失败。
    /// </summary>
    private async Task<(WeatherPlace Place, string Detail)?> LocateAsync(
        CancellationToken token, Func<bool> current, bool quiet = false)
    {
        IsRequestingLocation = true;
        try
        {
            var fix = await WeatherLocationService.GetCurrentAsync(token);
            if (!current()) return null;
            IsRequestingLocation = false;
            var place = await _weather.DescribeAsync(fix.Latitude, fix.Longitude, token) ?? new WeatherPlace(
                "当前位置", "", fix.Latitude, fix.Longitude);
            string radius = fix.AccuracyMeters < 1000
                ? $"{Math.Ceiling(fix.AccuracyMeters):0} 米"
                : $"{fix.AccuracyMeters / 1000:0.0} 公里";
            return (place, $"Windows 定位 · 误差半径约 {radius} · {Coords(place)}");
        }
        catch (WeatherLocationException)
        {
            if (!current()) return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!current()) return null;
        }

        // 系统定位不可用（未授权/无数据/精度不足）：改用网络位置，不打断用户。
        // quiet=true 时连这行提示也不写——画面已经有内容，定位只是背后的补充。
        if (!quiet) StatusText.Text = "系统定位不可用，正在按网络位置推断…";
        var byIp = await WeatherIpLocator.TryLocateAsync(token);
        if (!current()) return null;
        if (byIp is not null)
        {
            var named = await _weather.DescribeAsync(byIp.Latitude, byIp.Longitude, token) ?? byIp;
            if (!current()) return null;
            return (named, string.Join(" · ", new[] { "网络估算 · 城市级", named.Region, Coords(named) }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()));
        }

        if (_settings?.WeatherLastPlace is { } cached && !string.IsNullOrWhiteSpace(cached.Name))
            return (cached, string.Join(" · ", new[] { "上次地点", cached.Region, Coords(cached) }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()));
        return null;
    }

    // ---------------- 渲染 ----------------

    internal sealed record DayCard(string DayNumber, string Title, string High, string Low, ImageSource Image, string AccessibleLabel);

    /// <summary>详细信息卡片模板生成后，按指标绘制右侧指示图形。</summary>
    private void OnDetailCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WeatherDetail detail } card)
            WeatherDetailVisuals.Draw(card, detail);
    }

    private void OnDetailCardChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement { IsLoaded: true } card)
            WeatherDetailVisuals.Draw(card, e.NewValue as WeatherDetail);
    }

    /// <summary>
    /// 一次渲染需要的全部数据：文案、已冻结的矢量图与详情卡片。
    /// 这里只做纯计算、不碰任何界面对象，所以可以在后台线程准备；
    /// UI 线程只负责在 <see cref="ApplyRenderPlan"/> 里赋值。
    /// </summary>
    internal sealed record RenderPlan(
        DayCard[] Cards, int SelectedDay,
        string HeroPeriod, string HeroTemp, string HeroDescription, ImageSource HeroArt,
        string HeroHigh, string HeroLow, string Summary, string DetailsTime,
        IReadOnlyList<WeatherDetail> Details, string ChartCaption, string MoonText);
    private void Render()
    {
        if (_forecast is not { } forecast) return;
        ApplyRenderPlan(BuildRenderPlan(forecast, _fahrenheit, _selectedDay, SystemParameters.HighContrast));
    }

    /// <summary>
    /// 请求完成后的一次性加工移到后台线程：七日卡片、主视觉与应用详情都在池线程算完，
    /// UI 线程只面对已经准备好的数据，不会因为解析结果落地而多排一次布局。
    /// </summary>
    private async Task<RenderPlan> BuildRenderPlanAsync(WeatherForecast forecast, int selectedDay, CancellationToken token)
    {
        // 界面相关的静态属性只在 UI 线程取快照；后台只用这两个值。
        var highContrast = SystemParameters.HighContrast;
        var fahrenheit = _fahrenheit;
        return await Task.Run(() => BuildRenderPlan(forecast, fahrenheit, selectedDay, highContrast), token);
    }

    internal static RenderPlan BuildRenderPlan(WeatherForecast forecast, bool fahrenheit, int selectedDay, bool highContrast)
    {
        var today = LocalDay(forecast, DateTimeOffset.UtcNow);
        var cards = forecast.Days.Select(day => new DayCard(
            day.Date.Day.ToString(CultureInfo.InvariantCulture), DayTitle(day.Date, today),
            TempText(day.MaxC, fahrenheit), TempText(day.MinC, fahrenheit),
            WeatherArtwork.ImageFor(day.Symbol, day.Description, highContrast),
            $"{day.Date:MM/dd} {DayTitle(day.Date, today)} · {day.Description} · 最高 {TempText(day.MaxC, fahrenheit)} / 最低 {TempText(day.MinC, fahrenheit)}")).ToArray();

        var todayCard = forecast.Days[0];
        var now = forecast.Now;
        var description = now?.Description is { Length: > 0 } text ? text : todayCard.Description;
        var heroArt = WeatherArtwork.ImageFor(string.IsNullOrWhiteSpace(now?.Symbol) ? todayCard.Symbol : now.Symbol, description, highContrast);
        var checkedDay = Math.Clamp(selectedDay, 0, Math.Max(0, forecast.Days.Count - 1));
        var chartDay = forecast.Days[checkedDay];
        var observed = now is null ? "今日预报 · 暂无实况" : $"当前实况 · 当地 {forecast.LocalTimeAt(now.ObservedAt):HH:mm}";
        return new RenderPlan(
            cards, cards.Length == 0 ? -1 : checkedDay,
            now is null ? "今日预报 · 最高温" : observed,
            TempText(now?.TempC ?? todayCard.MaxC, fahrenheit, withDegree: false),
            description, heroArt,
            TempText(todayCard.MaxC, fahrenheit), TempText(todayCard.MinC, fahrenheit),
            BuildSummary(forecast), observed,
            WeatherDetailBuilder.Build(forecast, fahrenheit),
            $"{chartDay.Date:MM/dd}  ·  {(selectedDay == 0 ? "从当前小时起" : DayTitle(chartDay.Date, forecast.Days[0].Date))}",
            string.IsNullOrWhiteSpace(chartDay.MoonPhase) ? "" : $"月相：{chartDay.MoonPhase}");
    }

    private void ApplyRenderPlan(RenderPlan plan)
    {
        _updatingDayStrip = true;
        try
        {
            DayStrip.ItemsSource = plan.Cards;
            DayStrip.SelectedIndex = plan.SelectedDay;
        }
        finally { _updatingDayStrip = false; }

        HeroPeriod.Text = plan.HeroPeriod;
        HeroTemp.Text = plan.HeroTemp;
        HeroDescription.Text = plan.HeroDescription;
        HeroArt.Source = plan.HeroArt;
        HeroHigh.Text = plan.HeroHigh;
        HeroLow.Text = plan.HeroLow;
        SummaryText.Text = plan.Summary;
        SummaryRow.Visibility = plan.Summary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DetailsTime.Text = plan.DetailsTime;
        DetailCards.ItemsSource = plan.Details;
        ChartDayCaption.Text = plan.ChartCaption;
        MoonText.Text = plan.MoonText;
        MoonText.Visibility = MoonGlyph.Visibility = plan.MoonText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 数据已经上屏，骨架同时退场；两者不会同时占据画面。
        HideSkeleton();
        DrawChart();
    }

    /// <summary>
    /// 请求还在后台跑时的占位：页面轮廓立刻可见，等待不再表现为一片空白。
    /// 只在手上没有可显示数据时出现；已有画面时保持原来的静默刷新。
    /// </summary>
    private void ShowSkeleton(string message)
    {
        LoadingText.Text = message;
        LoadingSkeleton.Visibility = Visibility.Visible;
    }

    private void HideSkeleton()
    {
        if (LoadingSkeleton.Visibility == Visibility.Visible) LoadingSkeleton.Visibility = Visibility.Collapsed;
    }


    private void UpdateChartCaption()
    {
        if (_forecast is not { Days.Count: > 0 } forecast) return;
        var day = forecast.Days[Math.Clamp(_selectedDay, 0, forecast.Days.Count - 1)];
        ChartDayCaption.Text = $"{day.Date:MM/dd}  ·  {(_selectedDay == 0 ? "从当前小时起" : DayTitle(day.Date, forecast.Days[0].Date))}";
        MoonText.Text = string.IsNullOrWhiteSpace(day.MoonPhase) ? "" : $"月相：{day.MoonPhase}";
        MoonText.Visibility = MoonGlyph.Visibility = MoonText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string DayTitle(DateOnly date, DateOnly today)
    {
        if (date == today) return "今天";
        if (date == today.AddDays(1)) return "明天";
        return "周" + "日一二三四五六"[(int)date.DayOfWeek];
    }

    private string FormatTemp(double celsius, bool withDegree = true) => TempText(celsius, _fahrenheit, withDegree);

    private static string TempText(double celsius, bool fahrenheit, bool withDegree = true)
    {
        var value = fahrenheit ? celsius * 9 / 5 + 32 : celsius;
        var rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return withDegree ? $"{rounded}°" : rounded.ToString(CultureInfo.InvariantCulture);
    }

    private static string BuildSummary(WeatherForecast forecast)
    {
        if (forecast.Summary.Length > 0) return forecast.Summary;
        // 没有临近降水文案时，用最近一天有降水量的预报兜底。
        var wet = forecast.Days.Skip(1).FirstOrDefault(day => day.RainMm is > 0);
        return wet is { RainMm: { } mm }
            ? $"{DayTitle(wet.Date, forecast.Days[0].Date)}预计有 {mm:0.#} mm 的降雨"
            : "";
    }

    // ---------------- 图表 ----------------

    private sealed record HourPoint(DateTimeOffset Time, WeatherHour? Hour, double? Value, double? Secondary, int? Chance);
    private IReadOnlyList<HourPoint> _chartHours = [];
    private Rect _chartPlot;
    private double _chartMin, _chartSpan;
    private DateTimeOffset _chartNextHour;
    private int _chartIndex = -1, _chartNow = -1;
    private string _chartMetric = "", _chartUnit = "";
    private Line? _chartGuide;
    private Ellipse? _chartDot;
    private TextBlock? _chartHint;

    private void DrawChart()
    {
        DateTimeOffset? previous = _chartIndex >= 0 && _chartIndex < _chartHours.Count ? _chartHours[_chartIndex].Time : null;
        ChartCanvas.Children.Clear();
        ChartCanvas.ToolTip = null;
        _chartHours = [];
        _chartIndex = _chartNow = -1;
        _chartGuide = null;
        _chartDot = null;
        _chartHint = null;
        System.Windows.Automation.AutomationProperties.SetItemStatus(ChartCanvas, "");
        if (!_active || _forecast is not { Days.Count: > 0 } forecast || ChartCanvas.ActualWidth < 80 || ChartCanvas.ActualHeight < 100) return;
        var day = forecast.Days[Math.Clamp(_selectedDay, 0, forecast.Days.Count - 1)];
        var now = forecast.LocalTimeAt(DateTimeOffset.UtcNow);
        _chartNextHour = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerHour)).AddHours(1);
        _chartHours = SelectHours(forecast, day, now);
        (_chartMetric, _chartUnit) = _metric switch
        {
            Metric.Precipitation => ("降水量", "mm"), Metric.Wind => ("风速", "km/h"),
            Metric.Humidity => ("湿度", "%"), Metric.Pressure => ("气压", "hPa"),
            Metric.Uv => ("紫外线指数", ""), Metric.Visibility => ("能见度", "km"),
            _ => ("温度", _fahrenheit ? "°F" : "°C"),
        };
        var width = ChartCanvas.ActualWidth;
        var height = ChartCanvas.ActualHeight;
        bool hasSecondary = _metric == Metric.Overview && _chartHours.Any(p => p.Secondary.HasValue);
        LegendText.Text = _chartUnit.Length == 0 ? _chartMetric : $"{_chartMetric}（{_chartUnit}）";
        FeelsLikeLegend.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
        RainLegend.Visibility = _chartHours.Any(p => p.Chance.HasValue) ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetHelpText(ChartCanvas, "使用左右方向键查看逐小时预报，Home 和 End 跳至首尾。");
        if (_chartHours.Count == 0)
        {
            const string empty = "所选时段暂无逐小时预报";
            AddChartText(empty, 12, "WeatherMuted", width / 2, height / 2 - 9);
            System.Windows.Automation.AutomationProperties.SetItemStatus(ChartCanvas, empty);
            return;
        }

        _chartPlot = new Rect(39, 68, Math.Max(1, width - 64), Math.Max(1, height - 128));
        int count = _chartHours.Count;
        int columns = Math.Min(count, Math.Max(1, (int)(_chartPlot.Width / 52) + 1));
        var visible = new HashSet<int>();
        for (int i = 0; i < columns; i++)
        {
            int index = columns == 1 ? 0 : (int)Math.Round(i * (count - 1d) / (columns - 1));
            visible.Add(index);
            if (i == 0) continue;
            double x = _chartPlot.Left + _chartPlot.Width * (i - .5) / (columns - 1);
            var divider = new Line { X1 = x, X2 = x, Y1 = 1, Y2 = _chartPlot.Bottom + 17, StrokeThickness = 1, Opacity = .4, IsHitTestVisible = false };
            ChartBrush(divider, Shape.StrokeProperty, "WeatherGrid");
            ChartCanvas.Children.Add(divider);
        }
        var values = _chartHours.Where(p => p.Value.HasValue).Select(p => p.Value!.Value);
        if (hasSecondary) values = values.Concat(_chartHours.Where(p => p.Secondary.HasValue).Select(p => p.Secondary!.Value));
        var all = values.ToArray();
        var (low, high, step) = _metric == Metric.Humidity ? (0d, 100d, 25d)
            : all.Length == 0 ? (0d, 1d, .25d) : NiceScale(all.Min(), all.Max(), ticks: 4);
        if (_metric != Metric.Overview) low = Math.Max(0, low);
        _chartMin = low;
        _chartSpan = Math.Max(step, high - low);
        if (all.Length != 0)
        {
            for (var tick = 0; tick < 9 && low + tick * step <= high + step * .001; tick++)
            {
                var value = low + tick * step;
                var y = ChartY(value);
                var grid = new Line { X1 = _chartPlot.Left, X2 = _chartPlot.Right, Y1 = y, Y2 = y, StrokeThickness = 1, IsHitTestVisible = false };
                ChartBrush(grid, Shape.StrokeProperty, "WeatherGrid");
                ChartCanvas.Children.Add(grid);
                AddChartText(value.ToString("0.##", CultureInfo.CurrentCulture), 10, "WeatherMuted", 2, y - 7, center: false);
            }
            DrawSeries(secondary: false);
            if (hasSecondary) DrawSeries(secondary: true);
        }
        else AddChartText($"所选时段暂无{_chartMetric}数据", 12, "WeatherMuted", width / 2, _chartPlot.Top + _chartPlot.Height * .45);

        var barBase = _chartPlot.Bottom + 17;
        var lastLabeledDate = day.Date;
        for (var i = 0; i < count; i++)
        {
            var p = _chartHours[i];
            var x = ChartX(i);
            var isNow = p.Time <= now && now < p.Time.AddHours(1);
            if (isNow) _chartNow = i;
            if (visible.Contains(i))
            {
                var labelDate = DateOnly.FromDateTime(p.Time.DateTime);
                var label = isNow ? "当前" : labelDate != lastLabeledDate ? $"次日 {p.Time:HH}时" : p.Time.ToString("HH:mm", CultureInfo.InvariantCulture);
                AddChartText(label, 11, isNow ? "WeatherInk" : "WeatherMuted", x, 2);
                lastLabeledDate = labelDate;
                if (p.Hour is { } h && (!string.IsNullOrWhiteSpace(h.Symbol) || !string.IsNullOrWhiteSpace(h.Description)))
                {
                    var art = WeatherArtwork.Make(h.Symbol, h.Description, 22);
                    art.IsHitTestVisible = false;
                    Canvas.SetLeft(art, x - 11);
                    Canvas.SetTop(art, 21);
                    ChartCanvas.Children.Add(art);
                }
                var suffix = _metric == Metric.Overview ? "°" : _metric == Metric.Humidity ? "%" : "";
                AddChartText(p.Value is double v ? ChartNumber(v) + suffix : "—", 11, "WeatherInk", x, 46);
            }
            if (p.Chance is int chance)
            {
                if (chance > 0)
                {
                    var bar = new Rectangle { Width = Math.Clamp(_chartPlot.Width / count * .6, 2, 28), Height = 13d * chance / 100, RadiusX = 1.5, RadiusY = 1.5, Opacity = .7, IsHitTestVisible = false };
                    ChartBrush(bar, Shape.FillProperty, "WeatherRain");
                    Canvas.SetLeft(bar, x - bar.Width / 2);
                    Canvas.SetTop(bar, barBase - bar.Height);
                    ChartCanvas.Children.Add(bar);
                }
                if (visible.Contains(i)) AddChartText($"{chance}%", 10, "WeatherRain", x, barBase + 1);
            }
        }
        _chartGuide = new Line { Y1 = _chartPlot.Top, Y2 = _chartPlot.Bottom, StrokeThickness = 1, IsHitTestVisible = false, Visibility = Visibility.Hidden };
        ChartBrush(_chartGuide, Shape.StrokeProperty, "WeatherMuted");
        ChartCanvas.Children.Add(_chartGuide);
        _chartDot = new Ellipse { Width = 7, Height = 7, StrokeThickness = 1.5, IsHitTestVisible = false, Visibility = Visibility.Hidden };
        ChartBrush(_chartDot, Shape.FillProperty, "WeatherLine");
        ChartBrush(_chartDot, Shape.StrokeProperty, "WeatherInk");
        ChartCanvas.Children.Add(_chartDot);
        _chartHint = AddChartText("", 11, "WeatherInk", 6, height - 19, center: false);
        _chartHint.Width = Math.Max(1, width - 12);
        _chartHint.TextTrimming = TextTrimming.CharacterEllipsis;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_chartHint, System.Windows.Automation.AutomationLiveSetting.Polite);
        if (ChartCanvas.IsKeyboardFocusWithin)
        {
            int keep = previous.HasValue ? Array.FindIndex(_chartHours.ToArray(), p => p.Time == previous.Value) : -1;
            SelectChartHour(keep >= 0 ? keep : Math.Max(0, _chartNow));
        }
    }

    /// <summary>
    /// 把任意区间扩成整齐刻度：步长只取 1/2/2.5/5/10 × 10ⁿ，
    /// 保证纵轴出现 0°、5°、10° 这样的读数，而不是自动缩放后的零散数值。
    /// </summary>
    private static (double Min, double Max, double Step) NiceScale(double min, double max, int ticks)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max)) return (0, 1, 1);
        if (max - min < .000001) { var mid = (max + min) / 2; min = mid - 0.5; max = mid + 0.5; }
        var raw = (max - min) / Math.Max(1, ticks);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var normalized = raw / magnitude;
        var step = (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 2.5 ? 2.5 : normalized <= 5 ? 5 : 10) * magnitude;
        var low = Math.Floor(min / step) * step;
        var high = Math.Ceiling(max / step) * step;
        if (high - low < step) high = low + step;
        return (low, high, step);
    }

    private TextBlock AddChartText(string text, double size, string color, double x, double y, bool center = true)
    {
        var block = new TextBlock { Text = text, FontSize = size, IsHitTestVisible = false };
        ChartBrush(block, TextBlock.ForegroundProperty, color);
        if (center) block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(block, center ? Math.Max(0, x - block.DesiredSize.Width / 2) : x);
        Canvas.SetTop(block, y);
        ChartCanvas.Children.Add(block);
        return block;
    }

    private void ChartBrush(FrameworkElement target, DependencyProperty property, string key)
    {
        var (themeKey, fallback) = key switch
        {
            "WeatherInk" => ("BrushTextPrimary", Brushes.WhiteSmoke),
            "WeatherMuted" => ("BrushTextSecondary", Brushes.LightSlateGray),
            "WeatherGrid" => ("BrushDivider", Brushes.SlateGray),
            "WeatherArea" => ("BrushAccentSofter", Brushes.SteelBlue),
            "WeatherSecondary" => ("BrushTextSecondary", Brushes.LightSkyBlue),
            _ => ("BrushAccent", Brushes.DodgerBlue),
        };
        // 保持 DynamicResource 关联；切换主题不需要重新创建折线和标签。
        if (TryFindResource(key) is Brush) target.SetResourceReference(property, key);
        else if (TryFindResource(themeKey) is Brush) target.SetResourceReference(property, themeKey);
        else target.SetValue(property, fallback);
    }

    private double? MetricValue(WeatherHour hour) => _metric switch
    {
        Metric.Precipitation => hour.PrecipitationMm,
        Metric.Wind => hour.WindKph,
        Metric.Humidity => hour.Humidity,
        Metric.Pressure => hour.PressureHpa,
        Metric.Uv => hour.Uv,
        Metric.Visibility => hour.VisibilityKm,
        _ => ToDisplay(hour.TempC),
    };

    private double? ToDisplay(double? celsius) => _fahrenheit ? celsius * 9 / 5 + 32 : celsius;
    private string ChartNumber(double value) =>
        value.ToString(_metric == Metric.Precipitation ? "0.##" : "0.#", CultureInfo.CurrentCulture);
    private double ChartX(int index) => _chartPlot.Left + _chartPlot.Width * (_chartHours.Count < 2 ? .5 : (double)index / (_chartHours.Count - 1));
    private double ChartY(double value) => _chartPlot.Bottom - _chartPlot.Height * Math.Clamp((value - _chartMin) / _chartSpan, 0, 1);

    private void DrawSeries(bool secondary)
    {
        var line = new StreamGeometry();
        var area = secondary ? null : new StreamGeometry();
        double? At(int i) => secondary ? _chartHours[i].Secondary : _chartHours[i].Value;
        using (var stroke = line.Open())
        using (var fill = area?.Open())
        {
            for (int i = 0; i < _chartHours.Count;)
            {
                if (At(i) is not double value) { i++; continue; }
                var first = i;
                var p = new Point(ChartX(i), ChartY(value));
                stroke.BeginFigure(p, false, false);
                fill?.BeginFigure(new Point(p.X, _chartPlot.Bottom), true, true);
                fill?.LineTo(p, true, false);
                for (i++; i < _chartHours.Count && At(i) is double next; i++)
                {
                    p = new Point(ChartX(i), ChartY(next));
                    stroke.LineTo(p, true, false);
                    fill?.LineTo(p, true, false);
                }
                fill?.LineTo(new Point(p.X, _chartPlot.Bottom), true, false);
                // 孤立的有效测点没有可连接的线段，仍应可见。
                if (i == first + 1)
                {
                    var dot = new Ellipse { Width = 5, Height = 5, IsHitTestVisible = false };
                    ChartBrush(dot, Shape.FillProperty, secondary ? "WeatherSecondary" : "WeatherLine");
                    Canvas.SetLeft(dot, p.X - 2.5);
                    Canvas.SetTop(dot, p.Y - 2.5);
                    ChartCanvas.Children.Add(dot);
                }
            }
        }
        if (area is not null)
        {
            area.Freeze();
            var wash = new Path { Data = area, Opacity = .65, IsHitTestVisible = false };
            ChartBrush(wash, Shape.FillProperty, "WeatherArea");
            ChartCanvas.Children.Add(wash);
        }
        line.Freeze();
        var path = new Path
        {
            Data = line, StrokeThickness = secondary ? 1.5 : 2.25, IsHitTestVisible = false,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        if (secondary) path.StrokeDashArray = new DoubleCollection { 3, 3 };
        ChartBrush(path, Shape.StrokeProperty, secondary ? "WeatherSecondary" : "WeatherLine");
        ChartCanvas.Children.Add(path);
    }

    private IReadOnlyList<HourPoint> SelectHours(WeatherForecast forecast, WeatherDay day, DateTimeOffset now)
    {
        var isToday = day.Date == DateOnly.FromDateTime(now.DateTime);
        var start = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        var end = start.AddHours(12);
        // “今天”连续显示接下来的 12 小时，跨午夜时读次日；手选其他日期只显示该日。
        IEnumerable<WeatherHour> hours = isToday
            ? forecast.Days.Where(d => d.Date == day.Date || d.Date == day.Date.AddDays(1)).SelectMany(d => d.Hours)
            : day.Hours;
        var result = new List<HourPoint>();
        foreach (var hour in hours.OrderBy(h => h.Time))
        {
            var at = hour.Time; // 数据源的逐时 valid 自带该时刻的当地偏移。
            if (isToday ? at < start || at >= end : DateOnly.FromDateTime(at.DateTime) != day.Date) continue;
            if (result.Count != 0 && at <= result[^1].Time) continue;
            // 按真实瞬时补缺格；夏令时切换不补一个不存在的墙钟时间，也不跳过重复的 01:00。
            var expected = result.Count != 0 ? result[^1].Time.AddHours(1) : isToday ? start : at;
            for (var gap = expected; gap < at.AddMinutes(-1); gap = gap.AddHours(1))
                result.Add(new(forecast.LocalTimeAt(gap), null, null, null, null));
            result.Add(new(at, hour, MetricValue(hour), ToDisplay(hour.FeelsC),
                hour.PrecipitationChance is >= 0 and <= 100 ? hour.PrecipitationChance : null));
        }
        return result;
    }

    private void SelectChartHour(int index, bool announce = false)
    {
        if (_chartGuide is null || _chartDot is null || _chartHint is null) return;
        if (index < 0 || index >= _chartHours.Count) index = -1;
        if (index == _chartIndex) return;
        _chartIndex = index;
        string description = "";
        _chartGuide.Visibility = index < 0 ? Visibility.Hidden : Visibility.Visible;
        _chartDot.Visibility = Visibility.Hidden;
        if (index >= 0)
        {
            var p = _chartHours[index];
            var x = ChartX(index);
            _chartGuide.X1 = _chartGuide.X2 = x;
            var describeValue = p.Value is double v ? $"{ChartNumber(v)}{_chartUnit}" : "暂无数据";
            var parts = new List<string> { p.Time.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) };
            if (p.Hour?.Description is { Length: > 0 } weather) parts.Add(weather);
            parts.Add($"{_chartMetric} {describeValue}");
            if (_metric == Metric.Overview)
                parts.Add(p.Secondary is double apparent ? $"体感 {ChartNumber(apparent)}{_chartUnit}" : "体感暂无数据");
            if (p.Chance is int chance) parts.Add($"降水概率 {chance}%");
            description = string.Join("  ·  ", parts);
            if (p.Value is double marker)
            {
                Canvas.SetLeft(_chartDot, x - 3.5);
                Canvas.SetTop(_chartDot, ChartY(marker) - 3.5);
                _chartDot.Visibility = Visibility.Visible;
            }
        }
        _chartHint.Text = description;
        ChartCanvas.ToolTip = index < 0 ? null : description;
        System.Windows.Automation.AutomationProperties.SetItemStatus(ChartCanvas, description);
        if (announce && System.Windows.Automation.Peers.AutomationPeer.ListenerExists(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged))
            System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(_chartHint)
                ?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    private int ChartHourAt(double x) => _chartHours.Count == 0 ? -1 :
        (int)Math.Round(Math.Clamp((x - _chartPlot.Left) / _chartPlot.Width, 0, 1) * (_chartHours.Count - 1));
    private void OnChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        => SelectChartHour(ChartHourAt(e.GetPosition(ChartCanvas).X));
    private void OnChartMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!ChartCanvas.IsKeyboardFocusWithin) SelectChartHour(-1);
    }
    private void OnChartMouseDown(object sender, MouseButtonEventArgs e)
    {
        ChartCanvas.Focus();
        SelectChartHour(ChartHourAt(e.GetPosition(ChartCanvas).X));
    }
    private void OnChartFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.NewFocus, ChartCanvas)) SelectChartHour(_chartIndex >= 0 ? _chartIndex : Math.Max(0, _chartNow), true);
        else if (!ChartCanvas.IsMouseOver) SelectChartHour(-1);
    }
    private void OnChartKeyDown(object sender, KeyEventArgs e)
    {
        if (_chartHours.Count == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        int last = _chartHours.Count - 1, current = Math.Max(0, _chartIndex);
        int index = e.Key switch { Key.Left => Math.Max(0, current - 1), Key.Right => Math.Min(last, current + 1),
            Key.Home => 0, Key.End => last, _ => -1 };
        if (index < 0) return;
        SelectChartHour(index, true);
        e.Handled = true;
    }

    private void RefreshChartHour(DateTimeOffset now)
    {
        if (now >= _chartNextHour && ChartCanvas.IsVisible && _selectedDay == 0) DrawChart();
    }

    // ---------------- 生命周期 ----------------

    private static DateOnly LocalDay(WeatherForecast forecast, DateTimeOffset now) =>
        DateOnly.FromDateTime(forecast.LocalTimeAt(now).DateTime);

    private void OnCalendarTick(object? sender, EventArgs e)
    {
        if (!_active || _forecast is not { } forecast || _load is not null) return;
        var now = DateTimeOffset.UtcNow;
        if (forecast.Now is { } observation && now - observation.ObservedAt > MsnWeatherService.CurrentMaxAge)
        {
            _forecast = forecast with { Now = null };
            Render();
        }
        if (now >= _nextUpdate || LocalDay(forecast, now) != forecast.Days[0].Date)
            _ = LoadAsync(_useDevice, _manual);
        else RefreshChartHour(now);
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!_active || Picker.Visibility != Visibility.Visible) return;
        CancelLookup();
        PlaceResults.ItemsSource = null;
        PickerStatus.Text = "";
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || _composing
            || Environment.TickCount64 < _ignoreEnterUntil) return;
        e.Handled = true;
        _ = SearchAsync();
    }

    private void OnSearch(object sender, RoutedEventArgs e) => _ = SearchAsync();

    private async Task SearchAsync()
    {
        if (!_active || Picker.Visibility != Visibility.Visible || _lookup is not null) return;
        var query = PlaceQuery.Text.Trim();
        PlaceResults.ItemsSource = null;
        if (TryReadCoordinates(query, out var coordinate))
        {
            if (coordinate is not null) PlaceResults.ItemsSource = new[] { coordinate };
            PickerStatus.Text = coordinate is null ? "纬度须在 −90～90，经度须在 −180～180；请按“纬度, 经度”输入。" : "确认坐标后，点击下方地点。";
            return;
        }
        if (query.Length < 2) { PickerStatus.Text = "请至少输入两个字，或输入纬度和经度。"; return; }
        using var request = new CancellationTokenSource();
        _lookup = request;
        SearchButton.IsEnabled = false;
        PickerStatus.Text = "正在查找地点…";
        try
        {
            var places = await _weather.SearchPlacesAsync(query, request.Token);
            if (!_active || !ReferenceEquals(request, _lookup)) return;
            PlaceResults.ItemsSource = places;
            PickerStatus.Text = places.Count == 0 ? "未找到地点。可尝试城市名、区县简称或直接输入经纬度。" : "请选择行政区域匹配的地点。";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(request, _lookup))
                PickerStatus.Text = ex is InvalidOperationException or ArgumentException ? ex.Message : "暂时无法查找地点。";
        }
        finally
        {
            if (ReferenceEquals(request, _lookup)) { _lookup = null; SearchButton.IsEnabled = true; }
        }
    }

    private static bool TryReadCoordinates(string query, out WeatherPlace? result)
    {
        result = null;
        var parts = query.Replace('，', ',').Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        bool latOk = double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat);
        bool lonOk = double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon);
        if (!latOk && !lonOk) return false;
        if (parts.Length == 2 && latOk && lonOk && lat is >= -90 and <= 90 && lon is >= -180 and <= 180)
        {
            var p = new WeatherPlace("指定坐标", "", lat, lon);
            result = p with { Region = Coords(p) };
        }
        return true;
    }

    private static string Coords(WeatherPlace p) => FormattableString.Invariant(
        $"{Math.Abs(p.Latitude):0.000}°{(p.Latitude < 0 ? "S" : "N")}, {Math.Abs(p.Longitude):0.000}°{(p.Longitude < 0 ? "W" : "E")}");

    // ---------------- 图标 ----------------

    private static Geometry Drawing(string data) { var g = Geometry.Parse(data); g.Freeze(); return g; }
    private const string CloudShape = "M6 16.2A3.7 3.7 0 0 1 5.4 8.8A5.1 5.1 0 0 1 15.4 8A4.2 4.2 0 1 1 17 16.2Z ";
    private static readonly Geometry Sun = Drawing("M16.8 12A4.8 4.8 0 1 1 7.2 12A4.8 4.8 0 1 1 16.8 12Z M12 1.5V4 M12 20V22.5 M1.5 12H4 M20 12H22.5 M4.5 4.5L6.3 6.3 M17.7 17.7L19.5 19.5 M4.5 19.5L6.3 17.7 M17.7 6.3L19.5 4.5");
    private static readonly Geometry Cloud = Drawing(CloudShape);
    private static readonly Geometry Rain = Drawing(CloudShape + "M8.5 18.4L7.2 21 M13 18.4L11.7 21 M17.5 18.4L16.2 21");
    private static readonly Geometry Snow = Drawing(CloudShape + "M8 18.3V21.5 M6.6 19.1L9.4 20.7 M9.4 19.1L6.6 20.7 M16 18.3V21.5 M14.6 19.1L17.4 20.7 M17.4 19.1L14.6 20.7");
    private static readonly Geometry Storm = Drawing(CloudShape + "M12.4 13.8L9.7 18.8H13L10.8 23");
    private static readonly Geometry Fog = Drawing(CloudShape + "M3 19H16 M8 22H21");
    private static readonly Geometry Moon = Drawing("M15.5 3.2A8.6 8.6 0 1 0 20.8 15A6.8 6.8 0 0 1 15.5 3.2Z");
    private static readonly Geometry Partly = Drawing(
        "M16.8 9.4A4.4 4.4 0 1 1 8 9.4A4.4 4.4 0 1 1 16.8 9.4Z M7.4 17.4A3.3 3.3 0 0 1 6.8 10.8A4.6 4.6 0 0 1 15.8 10.2A3.8 3.8 0 1 1 17.2 17.4Z");

    /// <summary>
    /// MSN 符号形如 d000（白天）/ n000（夜间），后三位是天气组：
    /// 000 晴、100 晴间多云、200 局部多云、300 多云、400 阴、500 雾霾、600+ 降水。
    /// 中文描述作为兜底，避免新增符号码被误判成晴。
    /// </summary>
    internal static Geometry Glyph(string symbol, string description)
    {
        var night = symbol.StartsWith('n');
        var group = symbol.Length >= 4 && int.TryParse(symbol.AsSpan(1), out var code) ? code / 100 : -1;
        if (description.Contains('雷')) return Storm;
        if (description.Contains('雪') || description.Contains('冰')) return Snow;
        if (description.Contains('雨') || description.Contains("阵雨") || description.Contains("毛毛")) return Rain;
        if (description.Contains('雾') || description.Contains('霾') || description.Contains('沙') || description.Contains('尘')) return Fog;
        return group switch
        {
            0 or 1 => night ? Moon : Sun,
            2 => Partly,
            3 or 4 => Cloud,
            5 => Fog,
            >= 6 => Rain,
            _ => night ? Moon : Sun,
        };
    }
}
