using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

internal static partial class Program
{
    /// <summary>
    /// 工作目录切换的性能核查：模拟用户点 STM32 → ESP32，量出“点了之后到列表出现”的真实耗时，
    /// 并把耗时拆到扫描、整理、发布、图标四段，落进 panel-events.log。
    /// </summary>
    private static async Task VerifyDirectorySwitch(string output)
    {
        var root = Path.Combine(Path.GetTempPath(), "dsh-panel-switch-" + Guid.NewGuid().ToString("N")[..8]);
        // 两个目录故意做成不同量级：小目录 12 项、大目录 400 项，用来对比扫描成本。
        var small = Path.Combine(root, "PCB");
        var large = Path.Combine(root, "STM32");
        Directory.CreateDirectory(small);
        Directory.CreateDirectory(large);
        for (var i = 0; i < 12; i++) File.WriteAllText(Path.Combine(small, $"board-{i:00}.kicad_pcb"), "x");
        for (var i = 0; i < 400; i++) File.WriteAllText(Path.Combine(large, $"fw-{i:000}.bin"), "x");

        var settings = new AppSettings();
        var data = new PanelDataService(settings);
        var vm = new ShellPanelViewModel(data);
        try
        {
            var smallDir = data.AddUserDirectory("PCB", small);
            var largeDir = data.AddUserDirectory("STM32", large);
            await Task.Delay(200);
            await Drain();

            var timings = new List<(string Name, double Ms)>();
            foreach (var (dir, label) in new[] { (smallDir, "PCB"), (largeDir, "STM32"), (smallDir, "PCB") })
            {
                var stamp = Stopwatch.GetTimestamp();
                var completed = new TaskCompletionSource();
                void Handler(string dirId, List<DirectoryEntry> entries, string? error)
                {
                    if (dirId == dir.Id) completed.TrySetResult();
                }

                data.OnEntriesLoaded += Handler;
                try
                {
                    vm.SwitchDirectoryCommand.Execute(dir);
                    // 等数据落地 + 一次 UI 布局，才是用户真正看到列表的时间点。
                    var wait = Task.WhenAny(completed.Task, Task.Delay(5000));
                    await wait;
                    await Drain();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
                finally
                {
                    data.OnEntriesLoaded -= Handler;
                }
                var ms = (Stopwatch.GetTimestamp() - stamp) * 1000.0 / Stopwatch.Frequency;
                timings.Add((label, ms));
                Console.WriteLine($"switch → {label}: {ms:0.0}ms entries={vm.CurrentEntries.Count} rows={vm.DirectoryRows.Count}");
            }

            Check(timings[0].Ms < 1500, $"小目录切换不卡顿（{timings[0].Ms:0.0}ms < 1500ms）");
            Check(timings[1].Ms < 3000, $"大目录切换可接受（{timings[1].Ms:0.0}ms < 3000ms，400 项）");
            Check(timings[2].Ms < timings[1].Ms,
                $"回切到已看过的小目录更快或相当（{timings[2].Ms:0.0}ms vs {timings[1].Ms:0.0}ms）");

            // 图标请求次数：每次切换都应该只为可见行请求一次，重复请求就是浪费。
            Console.WriteLine($"icon requests on last switch: {vm.DirectoryIconRequests}");
            Check(vm.DirectoryIconRequests <= 2,
                $"一次切换只为可见行请求图标一次（{vm.DirectoryIconRequests} 次）");

            Directory.CreateDirectory(output);
            var path = PanelEventLog.Path;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var lines = reader.ReadToEnd().Replace("\r\n", "\n").Split('\n')
                    .Where(line => line.Length > 0).ToArray();
                File.WriteAllLines(Path.Combine(output, "panel-events.log"), lines);
                Console.WriteLine($"panel-events.log: {lines.Length} 行 → {Path.Combine(output, "panel-events.log")}");
                Check(lines.Length > 3, "切换过程留下了事件时间线");
            }

            WriteJson(Path.Combine(output, "directory-switch.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                Switches = timings.Select(t => new { t.Name, Ms = Math.Round(t.Ms, 1) }),
                IconRequests = vm.DirectoryIconRequests,
            });
        }
        finally
        {
            data.CancelDirectoryScan();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// 真实面板里的切换耗时：窗口 + 视觉树都摆好，点一下标签直到列表真正画出来。
    /// 这是用户能感知的那段时间，数据管线本身不是瓶颈。
    /// </summary>
    private static async Task VerifyDirectorySwitchInWindow(string output)
    {
        var root = Path.Combine(Path.GetTempPath(), "dsh-panel-ui-" + Guid.NewGuid().ToString("N")[..8]);
        var small = Path.Combine(root, "PCB");
        var large = Path.Combine(root, "STM32");
        Directory.CreateDirectory(small);
        Directory.CreateDirectory(large);
        for (var i = 0; i < 12; i++) File.WriteAllText(Path.Combine(small, $"board-{i:00}.kicad_pcb"), "x");
        // 用户截图里是大目录，用 400 项对齐真实量级。
        for (var i = 0; i < 400; i++) File.WriteAllText(Path.Combine(large, $"fw-{i:000}.bin"), "x");

        var settings = new AppSettings();
        var data = new PanelDataService(settings);
        var vm = new ShellPanelViewModel(data);
        var window = new ShellPanelWindow
        {
            Width = 1280,
            Height = 720,
            Left = -20000,
            Top = -20000,
            ShowActivated = false,
            Topmost = false,
        };
        window.SetViewModel(vm);
        try
        {
            var smallDir = data.AddUserDirectory("PCB", small);
            var largeDir = data.AddUserDirectory("STM32", large);
            window.Show();
            await Drain();

            var results = new List<(string Name, double Ms, int Rows)>();
            foreach (var (dir, label) in new[] { (smallDir, "PCB"), (largeDir, "STM32"), (smallDir, "PCB") })
            {
                var stamp = Stopwatch.GetTimestamp();
                var completed = new TaskCompletionSource();
                void Handler(string dirId, List<DirectoryEntry> entries, string? error)
                {
                    if (dirId == dir.Id) completed.TrySetResult();
                }

                data.OnEntriesLoaded += Handler;
                try
                {
                    vm.SwitchDirectoryCommand.Execute(dir);
                    await Task.WhenAny(completed.Task, Task.Delay(6000));
                    // 数据到了还不算完：整理 + 绑定 + 布局之后列表才真正出现行。
                    // 这里等到 rows 有内容，量出来的才是用户感知的时间。
                    var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 6);
                    while (vm.DirectoryRows.Count == 0 && Stopwatch.GetTimestamp() < deadline)
                    {
                        await Task.Delay(8);
                        await Drain();
                    }
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
                finally
                {
                    data.OnEntriesLoaded -= Handler;
                }
                var ms = (Stopwatch.GetTimestamp() - stamp) * 1000.0 / Stopwatch.Frequency;
                results.Add((label, ms, vm.DirectoryRows.Count));
                Console.WriteLine($"window switch → {label}: {ms:0.0}ms rows={vm.DirectoryRows.Count} entries={vm.CurrentEntries.Count}");
            }

            Check(results[0].Rows > 0, "切换后列表真的生成了行");
            Check(results[0].Ms < 1200, $"小目录在真实面板里切换不卡（{results[0].Ms:0.0}ms < 1200ms）");
            Check(results[1].Ms < 2500, $"400 项目录在真实面板里切换可接受（{results[1].Ms:0.0}ms < 2500ms）");

            Directory.CreateDirectory(output);
            Capture(window, Path.Combine(output, "switch-final.png"));
            WriteJson(Path.Combine(output, "directory-switch-ui.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                Switches = results.Select(r => new { r.Name, Ms = Math.Round(r.Ms, 1), r.Rows }),
            });
        }
        finally
        {
            data.CancelDirectoryScan();
            try { window.Close(); } catch (InvalidOperationException) { }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
