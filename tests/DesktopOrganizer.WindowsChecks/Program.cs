using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;
using Microsoft.Win32;

internal static partial class Program
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _checks;
    private static readonly List<string> Passed = new();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--emit-win-event") return EmitWinEvent(args);
        var output = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
            ?? "artifacts/frequent-taskbar-20261207/verification");
        Directory.CreateDirectory(output);
        var app = new CheckApplication { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // 界面检查与正式入口共用字体、输入框和浮层资源。
        app.Resources = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/DesktopOrganizer;component/Views/AppStyles.xaml"),
        };
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (args.Contains("--settings-only"))
                {
                    await VerifySettingsPersistence(output);
                }
                else if (args.Contains("--about-only"))
                {
                    await VerifyAboutUI(output);
                }
                else if (args.Contains("--dock-only"))
                {
                    VerifyIconNormalization();
                    await VerifyRunningDockRender(output);
                }
                else if (args.Contains("--wechat-probe"))
                {
                    await ProbeWeChatFromDock(output);
                }
                else if (args.Contains("--wechat-restore"))
                {
                    await VerifyWeChatRestoreFromTray(output);
                }
                else if (args.Contains("--glyph-metrics-only"))
                {
                    await VerifyTrayGlyphMetrics(output);
                }
                else if (args.Contains("--hidden-tray-only"))
                {
                    await VerifyHiddenTrayIcons(output);
                }
                else if (args.Contains("--active-border-only"))
                {
                    await VerifyPreviewActiveBorder(output);
                }
                else if (args.Contains("--deactivate-only"))
                {
                    await VerifyPanelDeactivationHide(output);
                }
                else if (args.Contains("--dock-tray-only"))
                {
                    await VerifyDockTrayStripLayout(output);
                }
                else if (args.Contains("--close-stability-only"))
                {
                    await VerifyPreviewCloseStability(output);
                }
                else if (args.Contains("--preview-only"))
                {
                    await VerifyWindowPreview(output);
                }
                else if (args.Contains("--switch-only"))
                {
                    await VerifyDirectorySwitch(output);
                    await VerifyDirectorySwitchInWindow(output);
                    await VerifyPanelResponsiveness(output);
                }
                else if (args.Contains("--thumb-cache-only"))
                {
                    await VerifyThumbnailCache(output);
                    await VerifyPreviewOpacity();
                }
                else if (args.Contains("--capture-only"))
                {
                    await VerifyThumbnailDiagnostics(Path.Combine(output, "captures"));
                }
                else if (args.Contains("--weather-only"))
                {
                    await VerifyMsnWeather();
                    await VerifyWeatherPage(output);
                }
                else if (args.Contains("--search-only"))
                {
                    await VerifyPinyinSearch();
                    await VerifyLaunchDeduplication();
                }
                else if (args.Contains("--bookmarks-only"))
                {
                    await VerifyChromeBookmarks(output);
                    await VerifyChromeBookmarksUI(output);
                }
                else if (args.Contains("--tray-only"))
                {
                    await VerifyTrayIcons(output, includeOverflow: args.Contains("--with-overflow"));
                    await VerifyTrayStrip(output);
                    await VerifyTrayEventLog(output);
                }
                else
                {
                    await VerifyTaskbarHooks(app, output);
                    if (!args.Contains("--hooks-only"))
                    {
                        VerifyMatching();
                        await VerifyPagingAndUI(output);
                        VerifyNativeEmbedding();
                        await VerifyHiddenTaskbarLayout(app);
                        await VerifyWindowPreview(output);
                        await VerifyLiveRecords(output);
                        await VerifyChromeBookmarks(output);
                        await VerifyChromeBookmarksUI(output);
                        await VerifyAboutUI(output);
                        await VerifyPinyinSearch();
                        await VerifyLaunchDeduplication();
                        await VerifyMsnWeather();
                        await VerifyWeatherPage(output);
                    }
                }
                WriteJson(Path.Combine(output, "checks.json"), new { Checks = _checks, Passed });
                Console.WriteLine($"PASS: {_checks} Windows checks. Output: {output}");
                app.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                app.Shutdown(1);
            }
        });
        return app.Run();
    }

    private static AppSettings Settings()
    {
        var settings = new AppSettings();
        typeof(AppSettings).GetField("_savingBlocked", PrivateInstance)!.SetValue(settings, true);
        return settings;
    }

    private static PanelDataService Fixture(AppSettings settings, InstalledApp[] installed,
        InstalledApp[] catalog, params (string Id, long Count, DateTime Time)[] records)
    {
        var service = new PanelDataService(settings);
        foreach (var app in installed) service.InstalledApps.Add(app);
        typeof(PanelDataService).GetField("_systemStartApps", PrivateInstance)!.SetValue(service, catalog);
        typeof(PanelDataService).GetField("_systemUsage", PrivateInstance)!.SetValue(service,
            records.ToDictionary(r => r.Id, r => new SystemAppUsageReader.Usage(r.Count, r.Time), StringComparer.OrdinalIgnoreCase));
        typeof(PanelDataService).GetField("_lastUsageReadUtc", PrivateInstance)!.SetValue(service, DateTime.UtcNow);
        service.LoadRecentApps();
        return service;
    }

    private static void VerifyMatching()
    {
        var now = DateTime.Now;
        var app = new InstalledApp { Name = "Recorded", ExePath = @"C:\Fixture\recorded.exe" };
        var local = new RecentApp { Name = "Local", ExePath = app.ExePath, LaunchCount = 999, LastUsed = now };
        var settings = Settings();
        settings.RecentApps.Add(local);
        settings.RecentApps.Add(new RecentApp { Name = "Local only", ExePath = @"C:\Fixture\local.exe", LaunchCount = 5000, LastUsed = now });
        var service = Fixture(settings, [app], [], (app.ExePath!, 0, now.AddDays(-1)));
        Check(service.RecentApps.Count == 2 && service.RecentApps[0].IsSystemUsage
            && service.RecentApps[0].UsageCount == 0 && service.RecentApps[0].LaunchCount == 999,
            "Zero system count is preserved separately from a larger local count");
        Check(service.RecentApps[0].DisplayLastUsed == now.AddDays(-1), "Windows timestamp determines system order, not a local launch");
        Check(service.RecentApps[1].Name == "Local only", "Local-only history follows Windows records");

        var shortcut = new InstalledApp { Name = "Profile", ExePath = @"C:\Fixture\profile.lnk", AppUserModelId = "Fixture.App",
            UsageTargetPath = @"C:\Fixture\app.exe", CanMatchUsageTarget = false };
        var shell = new InstalledApp { Name = "Shell app", ExePath = @"shell:AppsFolder\Fixture.App",
            AppUserModelId = "Fixture.App", UsageTargetPath = shortcut.UsageTargetPath };
        service = Fixture(Settings(), [shortcut], [shell], ("Fixture.App", 5, now.AddMinutes(-1)),
            (shortcut.ExePath!, 3, now.AddHours(-1)), (shell.UsageTargetPath!, 4, now));
        Check(service.RecentApps.Count == 1 && service.RecentApps[0].UsageCount == 5
            && service.RecentApps[0].DisplayLastUsed == now && service.RecentApps[0].ExePath == shortcut.ExePath,
            "Exact AppID/shortcut/exe aliases merge without double counting and retain launch parameters");
        service = Fixture(Settings(), [], [shell], ("Fixture.App.unknown", 999, now));
        Check(service.RecentApps.Count == 0, "Unknown AppID is not guessed by prefix");
        service = Fixture(Settings(), [new InstalledApp { Name = "A", ExePath = @"C:\Fixture\a.lnk", UsageTargetPath = @"C:\Fixture\shared.exe", CanMatchUsageTarget = true },
            new InstalledApp { Name = "B", ExePath = @"C:\Fixture\b.lnk", UsageTargetPath = @"C:\Fixture\shared.exe" }], [],
            (@"C:\Fixture\shared.exe", 999, now));
        Check(service.RecentApps.Count == 0, "Ambiguous parameterized shortcuts are not guessed");

        service = Fixture(Settings(), [app], [], (app.ExePath!, 1, now));
        service.RemoveRecent(service.RecentApps[0]);
        Check(service.RecentApps.Count == 0, "Removed system cards remain hidden after reload");
        service.RecordRecentApp("Recorded", app.ExePath);
        Check(service.RecentApps.Count == 1, "Launching again restores a hidden system card");
        var older = new InstalledApp { Name = "Older frequent", ExePath = @"C:\Fixture\older.exe" };
        var tie = new InstalledApp { Name = "Same time", ExePath = @"C:\Fixture\tie.exe" };
        service = Fixture(Settings(), [app, older, tie], [], (app.ExePath!, 1, now), (older.ExePath!, 9000, now.AddDays(-3)), (tie.ExePath!, 5, now));
        Check(service.RecentApps[0].Name == "Same time" && service.RecentApps[^1].Name == "Older frequent",
            "Recency precedes count; system count breaks equal timestamps");
    }

    private static async Task VerifyPagingAndUI(string output)
    {
        var now = DateTime.Now;
        var apps = Enumerable.Range(0, 73).Select(i => new InstalledApp { Name = $"App {i:D2}", ExePath = $@"C:\Fixture\app{i:D2}.exe" }).ToArray();
        var service = Fixture(Settings(), apps, [], apps.Select((app, i) => (app.ExePath!, (long)i, now.AddMinutes(-i))).ToArray());
        var vm = new ShellPanelViewModel(service);
        var window = new ShellPanelWindow { Width = 1280, Height = 720, Left = -20000, Top = -20000,
            ShowActivated = false, Topmost = false };
        window.SetViewModel(vm);
        vm.SwitchView(ActiveViewType.FrequentApps);
        window.Show();
        await Drain();
        Check(vm.FilteredRecentApps.Count == 24 && vm.HasMoreRecentApps && vm.RecentAppsCountLabel == "24 / 73",
            "Default page displays 24 of 73 and exposes expansion actions");
        var notifications = new HashSet<string?>();
        vm.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        var more = (Button)window.FindName("ShowMoreRecentAppsButton");
        Check(more.IsVisible, "Show more button is present in the actual WPF view");
        Capture(window, Path.Combine(output, "frequent-initial.png"));
        Invoke(more);
        await Drain();
        Check(vm.FilteredRecentApps.Count == 48 && vm.CanCollapseRecentApps && notifications.Contains(nameof(vm.RecentAppsStatus)),
            "Actual show-more action displays 48 and notifies footer bindings");
        Invoke((Button)window.FindName("ShowAllRecentAppsButton"));
        await Drain();
        Check(vm.FilteredRecentApps.Count == 73 && !vm.HasMoreRecentApps && !more.IsVisible && vm.CanCollapseRecentApps,
            "Actual show-all action displays every record and hides exhausted actions");
        Capture(window, Path.Combine(output, "frequent-all.png"));
        Invoke((Button)window.FindName("CollapseRecentAppsButton"));
        await Drain();
        Check(vm.FilteredRecentApps.Count == 24 && !vm.CanCollapseRecentApps, "Actual collapse action returns to first 24");
        vm.SearchText = "App 72";
        ApplyFilter(vm);
        Check(vm.FilteredRecentApps.Count == 1 && vm.FilteredRecentApps[0].Name == "App 72" && !vm.ShowRecentAppsFooter,
            "Search finds an item beyond the first page");
        Check(!vm.ShowMoreRecentAppsCommand.CanExecute(null) && !vm.ShowAllRecentAppsCommand.CanExecute(null),
            "Expansion commands are disabled during full-history search");
        vm.SearchText = "App";
        ApplyFilter(vm);
        Check(vm.FilteredRecentApps.Count == 73, "Search displays all matches across all pages");
        vm.SearchText = "missing";
        ApplyFilter(vm);
        Check(vm.ShowEmptyState && vm.RecentAppsCountLabel == "0 项匹配", "Empty search updates count and empty state");
        vm.SearchText = "";
        Check(vm.FilteredRecentApps.Count == 24 && vm.HasMoreRecentApps, "Clearing search restores the prior page limit");
        vm.ShowAllRecentAppsCommand.Execute(null);
        service.RemoveRecent(service.RecentApps[0]);
        Check(vm.FilteredRecentApps.Count == 72 && !vm.HasMoreRecentApps, "Removing a card preserves show-all state and total count");
        vm.SwitchView(ActiveViewType.InstalledApps);
        vm.SwitchView(ActiveViewType.FrequentApps);
        Check(vm.FilteredRecentApps.Count == 72, "Switching views preserves the expansion state");
        window.Close();

        foreach (var count in new[] { 0, 1, 24, 25 })
        {
            service = Fixture(Settings(), apps.Take(count).ToArray(), [], apps.Take(count)
                .Select((app, i) => (app.ExePath!, 1L, now.AddMinutes(-i))).ToArray());
            vm = new ShellPanelViewModel(service);
            vm.Initialize();
            vm.SwitchView(ActiveViewType.FrequentApps);
            Check(vm.FilteredRecentApps.Count == Math.Min(24, count) && vm.HasMoreRecentApps == (count > 24),
                $"Pagination boundary {count} records");
        }
    }

    private static void VerifyNativeEmbedding()
    {
        var host = new Window { Width = 500, Height = 140, Left = -18000, Top = -18000, WindowStyle = WindowStyle.None,
            ShowActivated = false, ShowInTaskbar = false };
        var button = new HotZoneWindow { Left = -17000, Top = -18000, ShowActivated = false, Topmost = false };
        host.Show();
        button.Show();
        var hostHwnd = new WindowInteropHelper(host).Handle;
        var hwnd = new WindowInteropHelper(button).Handle;
        NativeMethods.GetClientRect(hostHwnd, out var client);
        var origin = new NativeMethods.POINT { X = client.Left, Y = client.Top };
        NativeMethods.ClientToScreen(hostHwnd, ref origin);
        var target = new ScreenRect(origin.X + 20, origin.Y + 20, origin.X + 86, origin.Y + 74);
        button.MoveTo(target);
        var originalStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
        var originalExStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        var originalParent = NativeMethods.GetParent(hwnd);
        var embedder = new ExperimentalTaskbarEmbedder(() => (hostHwnd, "fixture"));
        Check(embedder.TryAttach(button) && embedder.IsAttached, "Native attach establishes the expected parent relationship");
        Check(embedder.TryMoveInHost(target), "Embedded move matches the physical screen target");
        var outside = target with { Right = target.Left + 10000 };
        Check(!embedder.TryMoveInHost(outside), "A too-small host returns failure instead of silently relocating the entry");
        embedder.Detach();
        Check(NativeMethods.GetParent(hwnd) == originalParent
            && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) == originalStyle
            && NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) == originalExStyle,
            "Detach restores parent, style and extended style exactly");
        Check(embedder.TryAttach(button), "Repeated attach works after restoration");
        NativeMethods.SetParent(hwnd, IntPtr.Zero);
        Check(!embedder.IsAttached, "Attachment detects unexpected reparenting");
        embedder.Detach();
        var missingHost = new ExperimentalTaskbarEmbedder(() => (new IntPtr(0x12345), "missing"));
        Check(!missingHost.TryAttach(button) && NativeMethods.GetParent(hwnd) == originalParent,
            "Invalid host leaves the entry as a usable top-level window");
        button.MoveTo(target with { Left = target.Left - 3, Right = target.Right - 3 });
        NativeMethods.GetWindowRect(hwnd, out var actual);
        Check(actual.Left == target.Left - 3 && actual.Right == target.Right - 3 && actual.Bottom - actual.Top == target.Height,
            "Overlay move retains exact physical size and coordinates");
        Check(embedder.TryAttach(button), "Attach before simulated host loss");
        host.Close();
        Check(!embedder.IsAttached, "Host destruction is detected without restarting Explorer");
        embedder.Detach();
        try { button.Close(); } catch (InvalidOperationException) { }
    }

    // 复用生产 App 的定位实现，隔离启动、注册热键、配置写入和退出副作用。
    private sealed class CheckApplication : DesktopOrganizer.App
    {
        protected override void OnStartup(StartupEventArgs e) { }
        protected override void OnExit(ExitEventArgs e) { }
    }

    private sealed class SnapshotProvider : ITaskbarInfoProvider
    {
        private readonly TaskbarSnapshot _snapshot;
        public SnapshotProvider(TaskbarSnapshot snapshot) => _snapshot = snapshot;
        public TaskbarSnapshot? TryGetSnapshot() => _snapshot;
    }

    private static async Task VerifyHiddenTaskbarLayout(DesktopOrganizer.App application)
    {
        var snapshot = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(-20000, -20046, -17440, -19998),
            StartButton = new ScreenRect(-19109, -20046, -19064, -19998),
            WorkArea = new ScreenRect(-20000, -20000, -17440, -18560),
            Edge = TaskbarEdge.Top, DpiScale = 1, IsVisible = false,
        };
        var panel = new ShellPanelWindow { Left = -22000, Top = -22000, ShowActivated = false, Topmost = false };
        var entry = new HotZoneWindow { Left = -22000, Top = -22000, ShowActivated = false, Topmost = false };
        var appType = typeof(DesktopOrganizer.App);
        var replacements = new Dictionary<string, object?>
        {
            ["_anchor"] = new TaskbarAnchor(), ["_provider"] = new SnapshotProvider(snapshot),
            ["_panel"] = panel, ["_fakeButton"] = entry, ["_settings"] = Settings(),
            ["_usingEmbed"] = false, ["_shellSuppressed"] = false,
        };
        var original = replacements.Keys.ToDictionary(name => name, name => appType.GetField(name, PrivateInstance)!.GetValue(application));
        try
        {
            entry.Show();
            foreach (var (name, value) in replacements) appType.GetField(name, PrivateInstance)!.SetValue(application, value);
            appType.GetMethod("Reposition", PrivateInstance)!.Invoke(application, null);
            var expected = new TaskbarAnchor().Compute(snapshot, (int)Math.Round(panel.Width), (int)Math.Round(panel.Height), centerPanel: true).Panel;
            var hwnd = new WindowInteropHelper(panel).EnsureHandle();
            NativeMethods.GetWindowRect(hwnd, out var actual);
            Check(new ScreenRect(actual.Left, actual.Top, actual.Right, actual.Bottom) == expected,
                "Production reposition updates panel coordinates while the taskbar is automatically hidden");
            panel.Show();
            await Drain();
            NativeMethods.GetWindowRect(hwnd, out actual);
            Check(new ScreenRect(actual.Left, actual.Top, actual.Right, actual.Bottom) == expected
                && !NativeMethods.IsWindowVisible(new WindowInteropHelper(entry).Handle),
                "Prepared panel opens at its corrected position while the hidden taskbar entry stays hidden");
        }
        finally
        {
            foreach (var (name, value) in original) appType.GetField(name, PrivateInstance)!.SetValue(application, value);
            panel.Close();
            entry.Close();
        }
    }

    private static async Task VerifyLiveRecords(string output)
    {
        var snapshot = SystemAppUsageReader.ReadSnapshot();
        var verified = 0;
        foreach (var usage in snapshot.Records.Values)
        {
            foreach (var evidence in usage.Evidence)
            {
                // 独立从注册表重读二进制，不调用生产解析器。
                var path = evidence.RegistryPath["HKEY_CURRENT_USER\\".Length..];
                using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
                if (key?.GetValue(evidence.ValueName) is not byte[] bytes || bytes.Length != 72)
                    throw new InvalidOperationException("System evidence disappeared while verifying");
                var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
                var time = DateTime.FromFileTimeUtc(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(60, 8)));
                if (count != evidence.Count || time != evidence.LastUsedUtc)
                    throw new InvalidOperationException("Registry evidence changed during verification; rerun checks");
                verified++;
            }
        }
        Check(verified >= snapshot.Records.Count, "Live Windows counters and FILETIME independently match the retained evidence");
        var service = new PanelDataService(Settings());
        await service.ScanInstalledAppsAsync();
        Check(service.RecentApps.Where(a => a.SystemLastUsed.HasValue).All(a => a.SystemEvidence.Count > 0),
            "Every live system card retains a verifiable registry source");
        var ordered = service.RecentApps.ToArray();
        Check(ordered.Zip(ordered.Skip(1)).All(pair =>
            (pair.First.SystemLastUsed.HasValue && !pair.Second.SystemLastUsed.HasValue)
            || (pair.First.SystemLastUsed.HasValue == pair.Second.SystemLastUsed.HasValue
                && pair.First.DisplayLastUsed >= pair.Second.DisplayLastUsed)), "All live cards follow descending system recency");
        var vm = new ShellPanelViewModel(service);
        var window = new ShellPanelWindow { Width = 1280, Height = 720, Left = -20000, Top = -20000,
            ShowActivated = false, Topmost = false };
        window.SetViewModel(vm);
        vm.SwitchView(ActiveViewType.FrequentApps);
        window.Show();
        await Drain();
        var initialCount = vm.FilteredRecentApps.Count;
        Capture(window, Path.Combine(output, "windows-recent-initial.png"));
        vm.ShowAllRecentAppsCommand.Execute(null);
        await Drain();
        Check(vm.FilteredRecentApps.Count == service.RecentApps.Count, "Show all exposes every live matched Windows record");
        service.EnsureRecentAppIcons(service.RecentApps);
        Capture(window, Path.Combine(output, "windows-recent-all.png"));
        var provider = new Win32TaskbarInfoProvider();
        var taskbar = provider.TryGetSnapshot();
        for (var attempt = 0; taskbar is null && attempt < 30; attempt++)
        {
            await Task.Delay(100);
            taskbar = provider.TryGetSnapshot();
        }
        Check(taskbar is not null && taskbar.StartButtonSource is "native-window" or "accessibility",
            "Live taskbar uses a native or accessible start-button rectangle instead of a fixed estimate");
        var tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
        var tree = new List<object>();
        var matchesNativeStart = false;
        NativeMethods.EnumChildWindows(tray, (hwnd, _) =>
        {
            var name = new System.Text.StringBuilder(256);
            NativeMethods.GetClassName(hwnd, name, name.Capacity);
            NativeMethods.GetWindowRect(hwnd, out var rect);
            if (name.ToString() is "Start" or "StartButton")
                matchesNativeStart |= taskbar!.StartButton == new ScreenRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
            tree.Add(new { ClassName = name.ToString(), Visible = NativeMethods.IsWindowVisible(hwnd),
                rect.Left, rect.Top, rect.Right, rect.Bottom });
            return true;
        }, IntPtr.Zero);
        if (taskbar!.StartButtonSource == "native-window")
            Check(matchesNativeStart, "Live start-button coordinates match the native proxy even when Win11 hides that proxy");
        WriteJson(Path.Combine(output, "taskbar-window-tree.json"), tree);
        if (taskbar is { IsVisible: true })
        {
            var bar = taskbar.Taskbar;
            using var capture = new System.Drawing.Bitmap(bar.Width, bar.Height);
            using var graphics = System.Drawing.Graphics.FromImage(capture);
            graphics.CopyFromScreen(bar.Left, bar.Top, 0, 0, new System.Drawing.Size(bar.Width, bar.Height));
            capture.Save(Path.Combine(output, "taskbar-live.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        WriteJson(Path.Combine(output, "windows-evidence.json"), new
        {
            RecordedAt = DateTimeOffset.Now, snapshot.Status, RawIdentities = snapshot.Records.Count, VerifiedRegistryValues = verified,
            MatchedCards = service.RecentApps.Count, InitialCards = initialCount,
            CardsWithIcons = service.RecentApps.Count(a => a.Icon is not null),
            Taskbar = taskbar,
            Apps = service.RecentApps.Select(a => new { a.Name, a.ExePath, a.SystemLastUsed, a.UsageCount, a.LaunchCount, a.HistorySourceLabel, a.SystemEvidence })
        });
        window.Close();
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button)
        .GetPattern(PatternInterface.Invoke)!).Invoke();
    private static void ApplyFilter(ShellPanelViewModel vm) => typeof(ShellPanelViewModel)
        .GetMethod("ApplySearchFilter", PrivateInstance)!.Invoke(vm, null);
    private static async Task Drain() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
    private static void WriteJson(string path, object value) => File.WriteAllText(path,
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    private static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException("FAIL: " + name);
        _checks++;
        Passed.Add(name);
        Console.WriteLine("PASS: " + name);
    }
}
