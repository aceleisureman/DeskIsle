using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;
using DesktopOrganizer.Native;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

namespace DesktopOrganizer;

public partial class App : System.Windows.Application
{
    private HotZoneWindow? _fakeButton;
    private ShellPanelWindow? _panel;
    private QuickLauncherWindow? _quickLauncher;
    private ClipboardHistoryWindow? _clipboardWindow;
    private ClipboardHistoryService? _clipboardService;
    private RunningDockWindow? _runningDock;
    private PopupController? _controller;
    private TaskbarAnchor? _anchor;
    private ITaskbarInfoProvider? _provider;
    private ExperimentalTaskbarEmbedder? _embedder;
    private AppSettings? _settings;
    private AppUpdateViewModel? _updates;
    private PanelDataService? _panelData;
    private ShellPanelViewModel? _panelVm;
    private SettingsWindow? _settingsWindow;
    private HotKeyService? _hotKey;
    private HotKeyService? _mainPanelHotKey;
    private HotKeyService? _clipboardHotKey;
    private DispatcherTimer? _repositionTimer;
    private DispatcherTimer? _themeTimer;
    private bool _lastLightTheme;
    private string _lastAppearance = "WhiteGlass";
    private System.Windows.Media.Color? _lastAccent;
    private DispatcherTimer? _deactivationCloseTimer;
    private TaskbarEventHook? _taskbarHook;
    private TaskbarIconService? _iconService;
    private ShellOverlayWatcher? _overlayWatcher;
    private System.Diagnostics.Stopwatch? _hoverEnteredAt;
    private bool _shellSuppressed;
    private IntPtr _windowIcon;
    private bool _forceExit;
    private bool _usingEmbed;
    private DateTime _nextEmbedAttemptUtc;
    private long _nextDockRecoveryRefresh;
    private bool _isRepositioning;
    private Mutex? _singleInstanceMutex;

    private static readonly string SingleInstanceMutexName = typeof(App).FullName!;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        "桌面整理工具-log.txt");
    private static readonly object LogLock = new();

    /// <summary>appsettings.json → PerfLog，开启后记录关键路径耗时。</summary>
    internal static bool PerfLogEnabled { get; set; }

    internal static void LogPerf(string tag, double ms)
    {
        if (!PerfLogEnabled)
        {
            return;
        }

        Log($"perf: {tag} {ms:0.0}ms");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (!TryAcquireSingleInstance())
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log("DispatcherUnhandledException: " + args.Exception);
            System.Windows.MessageBox.Show(args.Exception.Message, "桌面整理工具错误");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log("UnhandledException: " + args.ExceptionObject);

        try
        {
            Log("OnStartup begin pid=" + Environment.ProcessId);
            // VS Code 调试器可能把此变量传给 WPF 宿主，随后经 Shell 启动的
            // Electron 应用会继承它并进入 Node 模式。只清理本进程的环境。
            if (Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE") is not null)
            {
                Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null, EnvironmentVariableTarget.Process);
                Log("startup: cleared inherited ELECTRON_RUN_AS_NODE for child applications");
            }
            AppSettings.PersistenceFailed += ReportSettingsError;
            _settings = AppSettings.Load();
            _updates = new AppUpdateViewModel(_settings, ShutdownApp);
            PerfLogEnabled = _settings.PerfLog;
            // 先准备应用级颜色，避免窗口和列表模板初始化时找不到主题资源。
            RefreshTheme(force: true);
            var taskbarProvider = new Win32TaskbarInfoProvider();
            taskbarProvider.SnapshotReady += () =>
            {
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(RefreshShellWindows));
            };
            _provider = taskbarProvider;
            _anchor = new TaskbarAnchor();
            _embedder = new ExperimentalTaskbarEmbedder();

            _panel = new ShellPanelWindow(new ChromeBookmarkService(), _settings);
            _fakeButton = CreateEntryWindow();

            // 任务栏入口图标：主题自适应 + 外部文件热注入 + Win32 图标下发
            _iconService = new TaskbarIconService(_settings, Dispatcher);
            _iconService.Changed += ApplyTaskbarIcon;

            // 初始化面板数据服务与 ViewModel
            _panelData = new PanelDataService(_settings);
            _panelData.Initialize();
            _panelVm = new ShellPanelViewModel(_panelData);
            _panel.SetViewModel(_panelVm);
            _panelData.OnInstalledAppsLoaded += _panel.WarmUp;
            _panel.WarmUp();

            var scheduler = new DispatcherDelayScheduler(Dispatcher);
            _controller = new PopupController(
                scheduler,
                open: () =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    Reposition();
                    _panel.SetPanelVisible(true);
                    RefreshRunningDock();
                    _fakeButton.SetActiveLook(true);
                    LogPerf("open(reposition+show)", sw.Elapsed.TotalMilliseconds);
                    _panel.Dispatcher.BeginInvoke(
                        DispatcherPriority.Loaded,
                        new Action(() =>
                        {
                            LogPerf("open(first-frame)", sw.Elapsed.TotalMilliseconds);
                            if (_hoverEnteredAt is not null)
                            {
                                LogPerf("hover→first-frame(含 debounce)", _hoverEnteredAt.Elapsed.TotalMilliseconds);
                                _hoverEnteredAt = null;
                            }
                        }));
                },
                close: () =>
                {
                    _panel.SetPanelVisible(false);
                    RefreshRunningDock();
                    _fakeButton.SetActiveLook(false);
                },
                isAutoHideBlocked: () =>
                    (_panel?.IsChildDialogOpen ?? false)
                    || (_panel?.IsContextMenuOpen ?? false)
                    || (_panel?.IsSearchInteractionActive ?? false));

            _panelVm.RequestPanelClose += () => _controller?.RequestCloseImmediate();

            _deactivationCloseTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150),
            };
            _deactivationCloseTimer.Tick += (_, _) => CheckPanelDeactivation();

            _panel.PointerEnteredPanel += () => _controller.OnPanelEnter();
            _panel.PointerExitedPanel += () => _controller.OnPanelLeave();
            _panel.EscapePressed += () => _controller.RequestCloseImmediate();
            _panel.SettingsRequested += OpenSettings;
            _panel.DockSettingsRequested += OpenDockSettings;
            _panel.Activated += (_, _) => _deactivationCloseTimer?.Stop();
            _panel.Deactivated += (_, _) =>
            {
                _deactivationCloseTimer?.Stop();
                _deactivationCloseTimer?.Start();
            };
            _panel.Closing += (_, args) =>
            {
                if (_forceExit)
                {
                    return;
                }

                args.Cancel = true;
                _controller.RequestCloseImmediate();
            };

            // 托盘图标已禁用（不需要系统托盘）
            // _tray = new TrayService();
            // _tray.Initialize(_settings.ExperimentalTaskbarEmbed);
            // _tray.SettingsClicked += OpenSettings;
            // _tray.ShowClicked += () =>
            // {
            //     Reposition();
            //     if (!_controller.IsOpen)
            //     {
            //         _controller.Toggle();
            //     }
            //     _panel.SetPanelVisible(true);
            //     _controller.OnPanelEnter();
            // };
            // _tray.LeftClickToggle += () =>
            // {
            //     Reposition();
            //     _controller.Toggle();
            //     if (_controller.IsOpen)
            //     {
            //         _controller.OnPanelEnter();
            //     }
            // };
            // _tray.ExitClicked += ShutdownApp;

            // 先 Show 再尝试嵌入（需要 HWND）
            _fakeButton.Show();
            Reposition();
            ApplyTaskbarIcon();
            SetupHotKey();
            if (_settings is not null)
            {
                RefreshTheme(force: true);
                _panel.SetPanelOpacity(_settings.PanelOpacity);
            }

            // 系统主题/强调色变化时跟着换（3s 轮询，够快且几乎无开销）
            _themeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            _themeTimer.Tick += (_, _) => RefreshTheme();
            _themeTimer.Start();
            ApplyEmbedMode(_settings?.ExperimentalTaskbarEmbed ?? true);

            // 先判断覆盖层，再恢复入口，避免旧的 suppress 状态拖到下一次轮询。
            _overlayWatcher = new ShellOverlayWatcher(Dispatcher, enablePolling: false);
            _overlayWatcher.Changed += OnShellOverlayChanged;
            _overlayWatcher.Refresh();
            _taskbarHook = new TaskbarEventHook(Dispatcher, RefreshShellWindows, ResetShellEnvironment);
            Log(_taskbarHook.Start() ? "taskbar hook: foreground/z-order/visibility ready"
                : "taskbar hook: unavailable; recovery polling active");

            LogFakeButton();

            // Hook 是主路径；低频计时器兼顾漏报、注册失败和 Explorer 恢复。
            _repositionTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            { Interval = TimeSpan.FromSeconds(1.5) };
            _repositionTimer.Tick += (_, _) => RefreshShellWindows(refreshDockApps: false);
            _repositionTimer.Start();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(ApplyRunningDockPreference));

            Log("OnStartup done mode=" + (_usingEmbed ? "experimental-embed" : "fake"));

            if (Environment.GetEnvironmentVariable("DSH_SELFTEST_MENU") == "1")
            {
                var menuTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(42),
                };
                menuTimer.Tick += (_, _) =>
                {
                    menuTimer.Stop();
                    var ok = _panel?.OpenFirstTileMenuForTest() == true;
                    Log("selftest: menu " + (ok ? "opened" : "no-tile"));
                };
                menuTimer.Start();
            }

            var selfTest = Environment.GetEnvironmentVariable("DSH_SELFTEST_OPEN");
            if (Environment.GetEnvironmentVariable("DSH_SELFTEST_SETTINGS") == "1")
            {
                var openSettings = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(3),
                };
                openSettings.Tick += (_, _) =>
                {
                    openSettings.Stop();
                    Log("selftest: settings");
                    OpenSettings();

                    if (Environment.GetEnvironmentVariable("DSH_SELFTEST_RENDER") == "1")
                    {
                        var render = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher)
                        {
                            Interval = TimeSpan.FromSeconds(2),
                        };
                        render.Tick += (_, _) =>
                        {
                            render.Stop();
                            try
                            {
                                var w = _settingsWindow;
                                if (w is null)
                                {
                                    return;
                                }

                                w.UpdateLayout();
                                var width = (int)Math.Ceiling(w.ActualWidth);
                                var height = (int)Math.Ceiling(w.ActualHeight);
                                if (width <= 0 || height <= 0)
                                {
                                    return;
                                }

                                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                                    width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                                rtb.Render(w);
                                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                                var path = Path.Combine(
                                    Path.GetTempPath(),
                                    $"settings-{(_lastLightTheme ? "light" : "dark")}.png");
                                using var fs = File.Create(path);
                                encoder.Save(fs);
                                Log("selftest: rendered " + path);
                            }
                            catch (Exception ex)
                            {
                                Log("selftest: render failed " + ex.Message);
                            }
                        };
                        render.Start();
                    }
                };
                openSettings.Start();
            }
            if (selfTest is "1" or "2")
            {
                var once = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(4),
                };
                once.Tick += (_, _) =>
                {
                    once.Stop();
                    Log("selftest: open");
                    _controller?.Toggle();

                    if (Environment.GetEnvironmentVariable("DSH_SELFTEST_RENDER") == "1" && _panel is not null)
                    {
                        var renderPanel = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher)
                        {
                            Interval = TimeSpan.FromSeconds(3),
                        };
                        renderPanel.Tick += (_, _) =>
                        {
                            renderPanel.Stop();
                            try
                            {
                                _panel.UpdateLayout();
                                var w = (int)Math.Ceiling(_panel.ActualWidth);
                                var h = (int)Math.Ceiling(_panel.ActualHeight);
                                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                                    w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                                rtb.Render(_panel);
                                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                                var path = Path.Combine(Path.GetTempPath(), "panel.png");
                                using var fs = File.Create(path);
                                enc.Save(fs);
                                Log("selftest: panel rendered " + path);
                            }
                            catch (Exception ex)
                            {
                                Log("selftest: panel render failed " + ex.Message);
                            }
                        };
                        renderPanel.Start();
                    }

                    if (selfTest == "2")
                    {
                        return; // 保持打开，便于截图/人工检查
                    }

                    var close = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                    {
                        Interval = TimeSpan.FromSeconds(10),
                    };
                    close.Tick += (_, _) =>
                    {
                        close.Stop();
                        Log("selftest: close");
                        _controller?.RequestCloseImmediate();
                    };
                    close.Start();
                };
                once.Start();
            }
        }
        catch (Exception ex)
        {
            Log("OnStartup FAILED: " + ex);
            System.Windows.MessageBox.Show(ex.ToString(), "桌面整理工具启动失败");
        }
    }

    private HotZoneWindow CreateEntryWindow()
    {
        var entry = new HotZoneWindow();
        entry.PointerEnteredHotZone += () =>
        {
            if (_quickLauncher?.IsVisible == true) return;
            _hoverEnteredAt = System.Diagnostics.Stopwatch.StartNew();
            Reposition();
            _controller?.OnHotZoneEnter();
        };
        entry.PointerExitedHotZone += () => _controller?.OnHotZoneLeave();
        entry.Clicked += () =>
        {
            _quickLauncher?.Dismiss();
            Reposition();
            _controller?.Toggle();
            if (_controller?.IsOpen == true) _controller.OnPanelEnter();
        };
        entry.ShowClicked += () =>
        {
            _quickLauncher?.Dismiss();
            Reposition();
            if (_controller?.IsOpen == false) _controller.Toggle();
            _panel?.SetPanelVisible(true);
            _controller?.OnPanelEnter();
        };
        entry.SettingsClicked += OpenSettings;
        entry.ExitClicked += ShutdownApp;
        entry.PositionInvalidated += Reposition;
        return entry;
    }

    private bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
            if (createdNew)
            {
                return true;
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return false;
        }
        catch (Exception)
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            return true;
        }
    }

    private bool IsFakeButtonActive()
    {
        if (_fakeButton is null)
        {
            return false;
        }

        var hwnd = new System.Windows.Interop.WindowInteropHelper(_fakeButton).Handle;
        return hwnd != IntPtr.Zero && NativeMethods.GetActiveWindow() == hwnd;
    }

    private void CheckPanelDeactivation()
    {
        if (_panel is null || _controller?.IsOpen != true)
        {
            _deactivationCloseTimer?.Stop();
            return;
        }

        if (_panel.IsActive || _panel.IsKeyboardFocusWithin)
        {
            _deactivationCloseTimer?.Stop();
            return;
        }

        if (_panel.IsChildDialogOpen
            || _panel.IsContextMenuOpen
            || _panel.IsSearchInteractionActive
            || (_fakeButton is not null && IsFakeButtonActive()))
        {
            return;
        }

        _deactivationCloseTimer?.Stop();
        _controller.RequestCloseImmediate();
    }

    private void ApplyEmbedMode(bool wantEmbed)
    {
        if (_fakeButton is null || _embedder is null) return;
        if (!wantEmbed) FallbackToFake();
        _nextEmbedAttemptUtc = DateTime.MinValue;
        Reposition();
    }

    private void FallbackToFake()
    {
        _embedder?.Detach();
        _usingEmbed = false;
    }
    private void LogFakeButton()
    {
        var snapshot = _provider?.TryGetSnapshot();
        if (snapshot is null || _anchor is null)
        {
            Log("taskbar: unavailable; entry hidden until recovery");
            return;
        }
        var rects = _anchor.Compute(snapshot);
        Log($"start=({snapshot.StartButton.Left},{snapshot.StartButton.Top}) source={snapshot.StartButtonSource}");
        Log($"taskbar=({snapshot.Taskbar.Left},{snapshot.Taskbar.Top}) {snapshot.Taskbar.Width}x{snapshot.Taskbar.Height} edge={snapshot.DockEdge} dpi={snapshot.DpiScale:0.##} visible={snapshot.IsVisible}");
        Log($"btn=({rects.HotZone.Left},{rects.HotZone.Top}) {rects.HotZone.Width}x{rects.HotZone.Height}");
    }
    /// <summary>
    /// 开始菜单 / 搜索 / 全屏应用出现时收起入口按钮，消失后再放回任务栏。
    /// 常驻 TopMost 的叠层窗口如果不管，会压在开始菜单和全屏应用上面。
    /// </summary>
    private void OnShellOverlayChanged(ShellOverlayKind kind)
    {
        var suppress = kind != ShellOverlayKind.None;
        if (suppress == _shellSuppressed)
        {
            return;
        }

        _shellSuppressed = suppress;

        try
        {
            if (_fakeButton is not null)
            {
                if (suppress)
                {
                    _controller?.RequestCloseImmediate();
                    _fakeButton.SetActiveLook(false);
                }

                if (suppress) Native.WindowChrome.SetVisible(_fakeButton, false);
            }
        }
        catch (Exception ex)
        {
            Log("overlay: apply failed " + ex.Message);
        }

        Log($"overlay: {kind} suppress={suppress}");

        if (!suppress)
        {
            Reposition();
        }
        RefreshRunningDock();
    }

    /// <summary>
    /// 把当前图标应用到入口按钮：矢量/注入图 → 界面，同时下发真实 Win32 窗口图标。
    /// </summary>
    private void ApplyTaskbarIcon()
    {
        if (_fakeButton is null || _iconService is null)
        {
            return;
        }

        try
        {
            _fakeButton.ApplyIcon(
                _iconService.Style,
                _iconService.IsLightTaskbar,
                _iconService.OverrideImage);
            ApplyWindowIcon();
            Log($"icon: {_iconService.Status} style={_iconService.Style} light={_iconService.IsLightTaskbar}");
        }
        catch (Exception ex)
        {
            Log("icon: apply failed " + ex.Message);
        }
    }

    private void ApplyWindowIcon()
    {
        if (_fakeButton is null)
        {
            return;
        }

        var hwnd = new System.Windows.Interop.WindowInteropHelper(_fakeButton).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var hicon = _fakeButton.RenderIconHicon(32);
        if (hicon == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, new IntPtr(NativeMethods.ICON_BIG), hicon);
        NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, new IntPtr(NativeMethods.ICON_SMALL), hicon);
        NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, new IntPtr(NativeMethods.ICON_SMALL2), hicon);
        NativeMethods.SetClassIconPtr(hwnd, NativeMethods.GCLP_HICON, hicon);
        NativeMethods.SetClassIconPtr(hwnd, NativeMethods.GCLP_HICONSM, hicon);

        if (_windowIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_windowIcon);
        }

        _windowIcon = hicon;
    }

    /// <summary>
    /// 按系统明暗 + 系统强调色（或设置里的覆盖值）刷新面板配色。
    /// </summary>
    private void RefreshTheme(bool force = false)
    {
        if (_settings is null)
        {
            return;
        }

        var mode = (_settings?.ThemeMode ?? "System").Trim();
        var light = mode.Equals("Light", StringComparison.OrdinalIgnoreCase)
            ? true
            : mode.Equals("Dark", StringComparison.OrdinalIgnoreCase)
                ? false
                : SystemTheme.IsLightApps();
        var appearance = PanelPalette.NormalizeAppearance(_settings?.PanelAppearance);

        System.Windows.Media.Color accent;
        if (_settings is { UseSystemAccent: false }
            && ThemePalette.TryNormalize(_settings.ThemeColor, out var normalized)
            && System.Windows.Media.ColorConverter.ConvertFromString(normalized) is System.Windows.Media.Color custom)
        {
            accent = custom;
        }
        else
        {
            accent = SystemTheme.AccentColor();
        }
        // 白色强调色在深色背景使用白色，浅色背景使用中性深灰以保持可读。
        if (light && _settings is { UseSystemAccent: false } && accent == System.Windows.Media.Colors.White)
            accent = System.Windows.Media.Color.FromRgb(0x48, 0x48, 0x4E);

        if (!force && light == _lastLightTheme && _lastAccent == accent && appearance == _lastAppearance)
        {
            return;
        }

        _lastLightTheme = light;
        _lastAppearance = appearance;
        _lastAccent = accent;
        double opacity = _settings?.PanelOpacity ?? 1.0;
        var palette = PanelPalette.Create(light, accent, appearance);
        ThemeApplier.ApplyMenuPalette(Resources, palette);
        _panel?.ApplyPalette(palette);
        _settingsWindow?.ApplyPalette(palette);
        _quickLauncher?.ApplyPalette(palette, opacity);
        _clipboardWindow?.ApplyPalette(palette, opacity);
        _runningDock?.ApplyPalette(light, opacity, palette);
        Log($"theme: {(light ? "light" : "dark")} accent=#{accent.R:X2}{accent.G:X2}{accent.B:X2}");
    }

    private bool _settingsErrorPending;

    private void ReportSettingsError(string message)
    {
        Log(message);
        if (_settingsErrorPending) return;
        _settingsErrorPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                System.Windows.MessageBox.Show(message, "配置保存与恢复",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { _settingsErrorPending = false; }
        }));
    }

    internal static void Log(string message)
    {
        try
        {
            lock (LogLock)
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // ignore
        }
    }

    private void SetupHotKey()
    {
        _hotKey = new HotKeyService();
        _mainPanelHotKey = new HotKeyService(firstHotKeyId: 3);
        _clipboardHotKey = new HotKeyService(firstHotKeyId: 5);
        if (_panel is null) return;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(_panel).EnsureHandle();
        if (hwnd == IntPtr.Zero) return;
        var source = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
        if (source is null) return;

        _clipboardService = new ClipboardHistoryService(Dispatcher);
        _clipboardService.Attach(source);

        source.AddHook(_hotKey.HandleWindowMessage);
        _hotKey.Source = source;
        source.AddHook(_mainPanelHotKey.HandleWindowMessage);
        _mainPanelHotKey.Source = source;
        source.AddHook(_clipboardHotKey.HandleWindowMessage);
        _clipboardHotKey.Source = source;
        _mainPanelHotKey.HotKeyPressed += ShowMainPanel;
        _clipboardHotKey.HotKeyPressed += ToggleClipboardHistory;
        _hotKey.HotKeyPressed += () =>
        {
            if (_panelData is null || _panel?.IsChildDialogOpen == true) return;
            _clipboardWindow?.Dismiss();
            if (_quickLauncher?.IsVisible == true)
            {
                _quickLauncher.Dismiss();
                return;
            }
            _controller?.RequestCloseImmediate();
            EnsureQuickLauncher()?.ShowLauncher();
        };

        if (_settings is { HotKeyEnabled: true }
            && HotKeyCombo.TryParse(_settings.HotKeyCombo, out var combo)
            && combo is not null)
        {
            var error = _hotKey.Apply(combo);
            if (error is not null) Log("hotkey: " + error);
        }
        if (_settings is { MainPanelHotKeyEnabled: true }
            && HotKeyCombo.TryParse(_settings.MainPanelHotKeyCombo, out var mainCombo)
            && mainCombo is not null)
        {
            var error = mainCombo.Modifiers == _hotKey.Current?.Modifiers
                && mainCombo.VirtualKey == _hotKey.Current?.VirtualKey
                ? "主界面快捷键与快捷启动重复，请在设置中修改。"
                : _mainPanelHotKey.Apply(mainCombo);
            if (error is not null) Log("main panel hotkey: " + error);
        }
        if (_settings is { ClipboardHotKeyEnabled: true }
            && HotKeyCombo.TryParse(_settings.ClipboardHotKeyCombo, out var clipCombo)
            && clipCombo is not null)
        {
            var duplicate = (clipCombo.Modifiers == _hotKey.Current?.Modifiers && clipCombo.VirtualKey == _hotKey.Current?.VirtualKey)
                || (clipCombo.Modifiers == _mainPanelHotKey.Current?.Modifiers && clipCombo.VirtualKey == _mainPanelHotKey.Current?.VirtualKey);
            var error = duplicate
                ? "剪贴板快捷键与其它快捷键重复，请在设置中修改。"
                : _clipboardHotKey.Apply(clipCombo);
            if (error is not null) Log("clipboard hotkey: " + error);
        }
        // 空闲时准备 HWND 和索引；不显示窗口、不抢焦点，首次热键不再承担全部初始化。
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (_forceExit || _settings?.HotKeyEnabled != true) return;
            try { EnsureQuickLauncher()?.PrepareLauncher(); }
            catch (Exception ex) { Log("launcher warmup: " + ex.Message); }
        }));
    }

    private void ShowMainPanel()
    {
        if (_forceExit || _panel is null || _controller is null || _panel.IsChildDialogOpen) return;
        _quickLauncher?.Dismiss();
        _clipboardWindow?.Dismiss();
        Reposition();
        if (!_controller.IsOpen) _controller.Toggle();
        else _panel.SetPanelVisible(true);
        _controller.OnPanelEnter();
        _panel.Activate();
        _panel.Focus();
    }

    private QuickLauncherWindow? EnsureQuickLauncher()
    {
        if (_quickLauncher is not null || _panelData is null || _forceExit) return _quickLauncher;
        var launcher = new QuickLauncherWindow(_panelData);
        _quickLauncher = launcher;
        launcher.MainPanelRequested += ShowMainPanel;
        launcher.Closed += (_, _) => { if (ReferenceEquals(_quickLauncher, launcher)) _quickLauncher = null; };
        var accent = _lastAccent ?? System.Windows.Media.Colors.White;
        var palette = PanelPalette.Create(_lastLightTheme, accent, _lastAppearance);
        launcher.ApplyPalette(palette, _settings?.PanelOpacity ?? 1.0);
        return launcher;
    }

    private void ToggleClipboardHistory()
    {
        if (_forceExit || _clipboardService is null || _panel?.IsChildDialogOpen == true) return;
        if (_clipboardWindow?.IsVisible == true)
        {
            _clipboardWindow.Dismiss();
            return;
        }
        _quickLauncher?.Dismiss();
        _controller?.RequestCloseImmediate();
        var window = EnsureClipboardWindow();
        if (window is null) return;
        window.SetHotKeyLabel(_settings?.ClipboardHotKeyCombo);
        window.ShowWindow();
    }

    private ClipboardHistoryWindow? EnsureClipboardWindow()
    {
        if (_clipboardWindow is not null || _clipboardService is null || _forceExit) return _clipboardWindow;
        var window = new ClipboardHistoryWindow(_clipboardService);
        _clipboardWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_clipboardWindow, window)) _clipboardWindow = null; };
        var accent = _lastAccent ?? System.Windows.Media.Colors.White;
        var palette = PanelPalette.Create(_lastLightTheme, accent, _lastAppearance);
        window.ApplyPalette(palette, _settings?.PanelOpacity ?? 1.0);
        return window;
    }

    private void ApplyPanelOpacity(double opacity)
    {
        _panel?.SetPanelOpacity(opacity);
        _quickLauncher?.SetBackgroundOpacity(opacity);
        _clipboardWindow?.SetBackgroundOpacity(opacity);
        // Dock 卡片与主面板共用同一套调色板：主题模式、配色风格、强调色在设置里改一次，全局生效。
        var accent = _lastAccent ?? System.Windows.Media.Colors.White;
        _runningDock?.ApplyPalette(_lastLightTheme, opacity,
            PanelPalette.Create(_lastLightTheme, accent, _lastAppearance));
    }

    private void ApplyRunningDockPreference()
    {
        if (_forceExit || _settings is null) return;
        if (!_settings.RunningDockEnabled)
        {
            CloseRunningDock();
            return;
        }

        if (_runningDock is null)
        {
            var dock = new RunningDockWindow();
            dock.MainPanelRequested += ShowMainPanel;
            // Dock 的工作目录卡片与主面板左栏共用同一份配置，新增目录后自动反映。
            dock.FolderProvider = BuildDockFolders;
            dock.FolderOpenRequested += OpenDockFolder;
            dock.SetPinned(_settings.DockPinned);
            dock.Closed += (_, _) => { if (ReferenceEquals(_runningDock, dock)) _runningDock = null; };
            dock.ApplyPalette(_lastLightTheme, _settings.PanelOpacity,
                PanelPalette.Create(_lastLightTheme, _lastAccent ?? System.Windows.Media.Colors.White, _lastAppearance));
            _runningDock = dock;        }
        RefreshRunningDock();
    }

    /// <summary>Dock 卡片显示的目录：自定义工作目录在前，桌面与下载在后。</summary>
    private IReadOnlyList<DockFolder> BuildDockFolders()
    {
        var folders = new List<DockFolder>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string? path)
        {
            // 这里只收集标签，路径是否可用由 Dock 在后台枚举时判断。
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!seen.Add(Path.TrimEndingDirectorySeparator(path))) return;
            folders.Add(new DockFolder(name, path));
        }

        var userDirectories = _panelData is null ? null : _panelData.UserDirectories;
        foreach (var dir in userDirectories ?? Enumerable.Empty<UserDirectory>())
            Add(dir.Name, dir.Path);
        Add("桌面", Environment.GetFolderPath(Environment.SpecialFolder.Desktop, Environment.SpecialFolderOption.DoNotVerify));
        if (_panelData is not null)
            foreach (var builtin in _panelData.GetBuiltinDirectories())
                if (!builtin.IsBuiltin || builtin.Path.Length > 0) Add(builtin.Name, builtin.Path);
        return folders;
    }

    private static void OpenDockFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"打开工作目录失败：{ex.Message}");
        }
    }

    private void RefreshRunningDock(bool refreshApps = true)
    {
        if (_runningDock is null || _forceExit) return;
        var now = Environment.TickCount64;
        if (refreshApps || now >= _nextDockRecoveryRefresh)
        {
            refreshApps = true;
            _nextDockRecoveryRefresh = now + 8_000;
        }
        else
            refreshApps = false;
        var wasVisible = _runningDock.IsDockVisible;
        // Dock 开启后保持常驻置顶；主面板展开或 Shell 状态变化不再让它自动隐藏。
        _runningDock.SetDockVisible(true);
        if (refreshApps && wasVisible) _runningDock.QueueRefresh();
    }

    private void CloseRunningDock()
    {
        var dock = _runningDock;
        if (dock is null) return;
        _runningDock = null;
        dock.MainPanelRequested -= ShowMainPanel;
        dock.Close();
    }

    private void OpenDockSettings()
    {
        if (_settings is null || _panelData is null || _hotKey is null || _mainPanelHotKey is null || _panel is null) return;
        _panel.ShowSettingsPage(new SettingsViewModel(
            _settings, _panelData, _hotKey, _mainPanelHotKey,
            () => RefreshTheme(force: true),
            ApplyPanelOpacity, _updates, ApplyRunningDockPreference, _clipboardHotKey));
    }

    private void OpenSettings()
    {
        if (_settings is null || _panelData is null || _hotKey is null || _mainPanelHotKey is null) return;

        if (_settingsWindow is null || !_settingsWindow.IsLoaded)
        {
            var vm = new SettingsViewModel(
                _settings,
                _panelData,
                _hotKey,
                _mainPanelHotKey,
                () => RefreshTheme(force: true),
                ApplyPanelOpacity, _updates, ApplyRunningDockPreference, _clipboardHotKey);
            _settingsWindow = new SettingsWindow
            {
                DataContext = vm,
                ShowActivated = true,
            };
            RefreshTheme(force: true);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            _settingsWindow.Activate();
            _settingsWindow.Focus();
        }
        else
        {
            _settingsWindow.Show();
            _settingsWindow.Activate();
            _settingsWindow.Focus();
        }
    }

    private void ResetShellEnvironment()
    {
        _nextEmbedAttemptUtc = DateTime.MinValue;
        if (_provider is Win32TaskbarInfoProvider nativeProvider) nativeProvider.InvalidateShellCache();
        _runningDock?.ResetTray();
    }

    private void RefreshShellWindows() => RefreshShellWindows(refreshDockApps: true);

    private void RefreshShellWindows(bool refreshDockApps)
    {
        if (_forceExit) return;
        try
        {
            _overlayWatcher?.Refresh();
            Reposition();
            RefreshRunningDock(refreshDockApps);
        }
        catch (Exception ex)
        {
            Log("shell refresh error: " + ex.Message);
        }
    }

    private void Reposition()
    {
        if (_isRepositioning || _forceExit || _anchor is null || _provider is null || _fakeButton is null || _panel is null) return;
        _isRepositioning = true;
        try
        {
            if (_fakeButton.NeedsRecreation)
            {
                FallbackToFake();
                var previous = _fakeButton;
                _fakeButton = CreateEntryWindow();
                _fakeButton.Show();
                ApplyTaskbarIcon();
                try { previous.Close(); } catch (InvalidOperationException) { }
                _nextEmbedAttemptUtc = DateTime.MinValue;
                Log("entry: recreated after native window loss");
            }
            if (_usingEmbed && _embedder is { IsAttached: false })
            {
                FallbackToFake();
                _nextEmbedAttemptUtc = DateTime.MinValue;
                Log("embed: host lost; using overlay until recovery");
            }
            var snapshot = _provider.TryGetSnapshot();
            if (_shellSuppressed || snapshot is null)
            {
                WindowChrome.SetVisible(_fakeButton, false);
                return;
            }
            _panel.PrepareTaskbarLayout(snapshot.WorkArea, snapshot.DpiScale);
            var panelW = (int)Math.Round(_panel.Width * snapshot.DpiScale);
            var panelH = (int)Math.Round(_panel.Height * snapshot.DpiScale);
            var probe = System.Diagnostics.Stopwatch.StartNew();
            var rects = _anchor.Compute(snapshot, panelW, panelH, centerPanel: true);
            LogPerf("reposition.anchor", probe.Elapsed.TotalMilliseconds);
            if (!snapshot.IsVisible)
            {
                // 热键可在任务栏隐藏时展开面板，面板仍需使用当前显示器的布局。
                WindowChrome.SetVisible(_fakeButton, false);
                _panel.MoveTo(rects.Panel, rects.HotZone);
                return;
            }
            _fakeButton.PreparePixelSize(rects.HotZone);
            if (!_usingEmbed && _settings?.ExperimentalTaskbarEmbed == true && _embedder is not null
                && DateTime.UtcNow >= _nextEmbedAttemptUtc)
            {
                // 从准确屏幕位置进入子窗口模式；失败时不弹窗、不改用户偏好。
                _fakeButton.MoveTo(rects.HotZone);
                _nextEmbedAttemptUtc = DateTime.UtcNow.AddSeconds(10);
                _usingEmbed = _embedder.TryAttach(_fakeButton);
                Log(_usingEmbed ? "embed: attached host=" + _embedder.HostKind
                    : "embed: compatibility overlay; " + _embedder.LastError);
            }
            if (_usingEmbed && _embedder is not null)
            {
                if (!_embedder.TryMoveInHost(rects.HotZone))
                {
                    Log("embed: move failed; " + _embedder.LastError);
                    FallbackToFake();
                }
            }
            if (!_usingEmbed) _fakeButton.MoveTo(rects.HotZone);
            _panel.MoveTo(rects.Panel, rects.HotZone);
        }
        finally { _isRepositioning = false; }
    }
    /// <summary>最小化所有可见的顶层窗口（相当于显示桌面）。</summary>
    private const int SwMinimize = 6;

    private void MinimizeAllWindows()
    {
        try
        {
            var own = _panel is null
                ? IntPtr.Zero
                : new System.Windows.Interop.WindowInteropHelper(_panel).Handle;
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                if (hwnd == IntPtr.Zero || hwnd == own) return true;
                if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                // 跳过工具窗口与无标题窗口，避免把桌面/任务栏一起最小化。
                var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
                if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;
                NativeMethods.ShowWindow(hwnd, SwMinimize);
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log($"最小化失败：{ex.Message}");
        }
    }

    private void ShutdownApp()
    {
        Log("ShutdownApp");
        _forceExit = true;
        _updates?.CancelForShutdown();
        _hotKey?.Dispose();
        _mainPanelHotKey?.Dispose();
        _clipboardHotKey?.Dispose();
        _clipboardService?.Dispose();
        _repositionTimer?.Stop();
        _deactivationCloseTimer?.Stop();
        _taskbarHook?.Dispose();
        try
        {
            _embedder?.Detach();
        }
        catch
        {
            // ignore
        }

        try
        {
            _settingsWindow?.Close();
            _quickLauncher?.Close();
            _clipboardWindow?.Close();
            CloseRunningDock();
            _fakeButton?.Close();
            _panel?.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            _iconService?.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            _overlayWatcher?.Dispose();
        }
        catch
        {
            // ignore
        }

        if (_windowIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_windowIcon);
            _windowIcon = IntPtr.Zero;
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ShortcutShellLauncher.Shutdown();
        _hotKey?.Dispose();
        _mainPanelHotKey?.Dispose();
        _clipboardHotKey?.Dispose();
        _clipboardService?.Dispose();
        _updates?.CancelForShutdown();
        // 保存工作线程不依赖 Dispatcher；释放单实例锁前完成已提交的配置写入。
        _settings?.FlushPendingSavesAsync().GetAwaiter().GetResult();
        AppSettings.PersistenceFailed -= ReportSettingsError;
        _panelData?.CancelDirectoryScan();
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // The mutex may no longer be owned during shutdown.
        }
        finally
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        }
        Log("OnExit");
        _repositionTimer?.Stop();
        _deactivationCloseTimer?.Stop();
        _taskbarHook?.Dispose();
        try
        {
            _embedder?.Detach();
        }
        catch
        {
            // ignore
        }

        try
        {
            _iconService?.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            _overlayWatcher?.Dispose();
        }
        catch
        {
            // ignore
        }

        if (_windowIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_windowIcon);
            _windowIcon = IntPtr.Zero;
        }

        base.OnExit(e);
    }
}

