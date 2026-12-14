using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

internal static partial class Program
{
    /// <summary>
    /// UI 线程可用性核查：面板里只要有一枚图标在“闪动”，托盘条如果跑无限循环动画，
    /// 就会逼着 AllowsTransparency 的透明窗口每帧软件合成，把 UI 线程占满。
    /// 这里用 Background 优先级计时器的实际间隔来量化——间隔被拉长多少，UI 就被占了多少。
    /// </summary>
    private static async Task VerifyPanelResponsiveness(string output)
    {
        using var strip = new TrayStripViewModel(Dispatcher.CurrentDispatcher);
        strip.Start();
        await Task.Delay(500);

        var view = new TrayStripView { DataContext = strip };
        var backdrop = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x21, 0x25)),
            Child = view,
        };
        backdrop.Measure(new Size(420, 48));
        backdrop.Arrange(new Rect(0, 0, 420, 48));
        backdrop.UpdateLayout();
        await Task.Delay(120);

        // 先把“没有图标在闪”的基线量出来。
        foreach (var item in strip.Items) item.IsFlashing = false;
        view.UpdateLayout();
        var idle = await MeasureTickLatency(TimeSpan.FromMilliseconds(900));

        // 再让所有图标都进入闪动状态，跑同样长的时间。
        foreach (var item in strip.Items) item.IsFlashing = true;
        view.UpdateLayout();
        var flashing = await MeasureTickLatency(TimeSpan.FromMilliseconds(900));

        // 对照组：手工挂一个 RepeatBehavior=Forever 的动画，证明“无限动画”就是元凶。
        var control = new Border
        {
            Width = 100,
            Height = 100,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0x30, 0x90, 0xFF)),
        };
        var host = new Border { Child = control };
        host.Measure(new Size(100, 100));
        host.Arrange(new Rect(0, 0, 100, 100));
        control.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 0.2,
            To = 1.0,
            Duration = TimeSpan.FromSeconds(0.65),
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
        });
        await Task.Delay(80);
        var animated = await MeasureTickLatency(TimeSpan.FromMilliseconds(900));
        control.BeginAnimation(UIElement.OpacityProperty, null);

        Console.WriteLine($"tick latency: idle avg={idle.Average:0.0}ms | flashing avg={flashing.Average:0.0}ms | forever-animation avg={animated.Average:0.0}ms");

        Check(idle.Average < 60, $"静止时 UI 线程可用（平均 {idle.Average:0.0}ms < 60ms）");
        Check(flashing.Average < 60,
            $"闪动标记不会拖慢 UI 线程（平均 {flashing.Average:0.0}ms < 60ms，动画已改为静态外观）");
        Check(flashing.Average - idle.Average < 30,
            $"闪动与静止的 UI 开销接近（差 {flashing.Average - idle.Average:0.0}ms < 30ms）");
        Check(animated.Average > flashing.Average,
            $"对照组证明无限动画更贵（{animated.Average:0.0}ms vs {flashing.Average:0.0}ms）");

        Directory.CreateDirectory(output);
        WriteJson(Path.Combine(output, "panel-responsiveness.json"), new
        {
            CapturedAt = DateTimeOffset.Now,
            Idle = new { Average = Math.Round(idle.Average, 1), Max = Math.Round(idle.Max, 1), idle.Samples },
            Flashing = new { Average = Math.Round(flashing.Average, 1), Max = Math.Round(flashing.Max, 1), flashing.Samples },
            ForeverAnimation = new { Average = Math.Round(animated.Average, 1), Max = Math.Round(animated.Max, 1), animated.Samples },
        });

        strip.Stop();
    }

    /// <summary>按 20ms 打点，返回实际间隔与标称值的偏差统计。偏差越大，UI 线程越忙。</summary>
    private static async Task<(double Average, double Max, int Samples)> MeasureTickLatency(TimeSpan duration)
    {
        var nominal = 20.0;
        var latencies = new List<double>();
        var previous = Stopwatch.GetTimestamp();
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * duration.TotalSeconds);

        while (Stopwatch.GetTimestamp() < deadline)
        {
            await Task.Delay(20);
            // 让 Dispatcher 有机会把 Background 优先级的活干完，模拟真实排队。
            await Dispatcher.Yield(DispatcherPriority.Background);
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - previous) * 1000.0 / Stopwatch.Frequency;
            previous = now;
            latencies.Add(Math.Max(0, elapsed - nominal));
        }

        if (latencies.Count == 0) return (0, 0, 0);
        return (latencies.Average(), latencies.Max(), latencies.Count);
    }
}
