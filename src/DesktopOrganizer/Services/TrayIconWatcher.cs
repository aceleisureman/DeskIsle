using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Interop.UIAutomationClient;

namespace DesktopOrganizer.Services;

/// <summary>托盘快照变化事件。集合没变时只更新补到的位图和闪动状态。</summary>
internal sealed class TrayIconsChangedEventArgs : EventArgs
{
    public IReadOnlyList<TrayIconEntry> Icons { get; init; } = Array.Empty<TrayIconEntry>();

    public IReadOnlySet<string> FlashingKeys { get; init; } = new HashSet<string>();

    public bool IconSetChanged { get; init; }
}

/// <summary>
/// 界面只持有最近一次提交的快照。每次启动独立采集，停用后旧任务的回调不能覆盖新状态。
/// </summary>
internal sealed class TrayIconWatcher : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly bool _includeOverflow;
    private TrayCaptureSession? _session;
    private TrayCaptureSession.Snapshot? _current;
    private TrayAppIconResolver.App[] _runningApps = [];
    private int _targetPixels = 35;
    private bool _disposed;

    public TrayIconWatcher(Dispatcher dispatcher, bool includeOverflow = false)
    {
        _dispatcher = dispatcher;
        _includeOverflow = includeOverflow;
    }

    public event EventHandler<TrayIconsChangedEventArgs>? Changed;
    public bool StructureEventsHooked => _session?.StructureEventsHooked == true;
    public BitmapSource? GetGlyph(string key) => _current?.Glyphs.GetValueOrDefault(key);

    public void Start()
    {
        if (_disposed || _session is not null) return;
        _session = new TrayCaptureSession(_dispatcher, Apply, _targetPixels, _includeOverflow);
        _session.Start();
    }

    public void Stop()
    {
        _session?.Stop();
        _session = null;
        _current = null;
        _runningApps = [];
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    private void Apply(TrayCaptureSession session, TrayCaptureSession.Snapshot next)
    {
        if (_session != session) return;
        var entriesChanged = !ReferenceEquals(_current?.Icons, next.Icons);
        _current = next;
        Changed?.Invoke(this, new TrayIconsChangedEventArgs
        {
            Icons = next.Icons,
            FlashingKeys = next.FlashingKeys,
            IconSetChanged = entriesChanged,
        });
    }

    public void RefreshNow() => _session?.RequestRefresh(manual: true);
    internal void ResetShell() => _session?.RequestRefresh(manual: false);
    internal void Activate(TrayIconEntry entry, bool rightButton) => _session?.Activate(entry, rightButton);

    internal void SetDpiScale(double scale)
    {
        // 与 TrayStripView 的 26 DIP 图标和 1.32 倍悬停动画一致。
        var pixels = (int)Math.Ceiling(26 * 1.32 * scale);
        if (_targetPixels == pixels) return;
        _targetPixels = pixels;
        _session?.SetTargetPixels(pixels);
    }

    internal void UpdateRunningApps(IReadOnlyList<RunningDockApp> apps)
    {
        if (_session is null) return;
        var next = apps.Where(app => app.ExecutablePath is { Length: > 0 } path && !path.StartsWith(@"\\", StringComparison.Ordinal))
            .OrderBy(app => app.Key, StringComparer.OrdinalIgnoreCase)
            .Select(app => new TrayAppIconResolver.App(app.ExecutablePath!, app.DisplayName,
                app.Icon is BitmapSource { IsFrozen: true } bitmap ? bitmap : null))
            .ToArray();
        if (_runningApps.SequenceEqual(next)) return;
        _runningApps = next;
        _session.UpdateRunningApps(next);
    }
}

/// <summary>同一条 MTA 线程串行管理 UIA 订阅、采集、取样和点击。只向界面发布值快照和冻结位图。</summary>
internal sealed class TrayCaptureSession
{
    internal sealed record Snapshot(IReadOnlyList<TrayIconEntry> Icons,
        IReadOnlyDictionary<string, BitmapSource> Glyphs, IReadOnlySet<string> FlashingKeys);

    /// <summary>滚动窗口长度：6 帧 × 500ms ≈ 3 秒。</summary>
    private const int HistoryFrames = 6;

    private const int SampleIntervalMs = 500;

    /// <summary>结构变化去抖：explorer 重排图标时会连发一串事件。</summary>
    private const int StructureDebounceMs = 260;

    private readonly Dispatcher _dispatcher;
    private readonly Action<TrayCaptureSession, Snapshot> _apply;
    private readonly bool _includeOverflow;
    private Snapshot? _pending;
    private readonly Queue<Action> _commands = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool IsStopping => _shutdown.IsCancellationRequested;
    private bool _manualPending;
    private bool _resetPending;
    private long _structureDue = long.MaxValue;
    private long _visibleDue;
    private long _overflowDue = long.MaxValue;
    private long _sampleDue;
    private int _targetPixels;
    private readonly Dictionary<string, IconTrack> _tracks = new(StringComparer.Ordinal);
    private readonly List<TrayGlyphSampler> _sampleBatch = new();
    private readonly TrayGlyphSampler.FrameBuffer _sampleFrame = new();
    private readonly HashSet<string> _flashingKeys = new(StringComparer.Ordinal);
    private IReadOnlyList<TrayIconEntry> _icons = Array.Empty<TrayIconEntry>();
    private IReadOnlyList<TrayIconEntry> _visibleIcons = [];
    private bool _published;
    private bool _visibleValid;
    private long? _emptySince;
    private int _visibleFailures;
    private IntPtr _taskbar;
    private IUIAutomation? _automation;
    private IUIAutomationElement? _root;
    private UiaStructureHandler? _handler;
    private volatile bool _structureEventsHooked;
    private bool _overflowRequested;
    private int _overflowAttempts;
    private bool _observedOverflow;
    private IReadOnlyList<TrayIconEntry> _overflowIcons = Array.Empty<TrayIconEntry>();
    private Dictionary<string, BitmapSource> _overflowGlyphs = new(StringComparer.Ordinal);
    // 高清图独立于采样原图。应用退出或匹配失效时，原图仍可立即显示。
    private readonly TrayAppIconResolver _resolver = new();
    private Dictionary<string, BitmapSource> _hdGlyphs = new(StringComparer.Ordinal);
    private Dictionary<string, Guid> _knownIds = new(StringComparer.Ordinal);
    private TrayAppIconResolver.Target[] _targets = [];
    private TrayAppIconResolver.App[] _runningApps = [];
    private int _hdVersion;
    private bool _resolving;
    private bool _hdPending;
    private bool _reloadRequested;
    private long _retryAt;
    private int _sampleSeq;

    public TrayCaptureSession(Dispatcher dispatcher, Action<TrayCaptureSession, Snapshot> apply, int targetPixels,
        bool includeOverflow = false)
    {
        _dispatcher = dispatcher;
        _apply = apply;
        _targetPixels = targetPixels;
        _includeOverflow = includeOverflow;
        _overflowRequested = includeOverflow;
    }

    public bool StructureEventsHooked => _structureEventsHooked;

    public void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "Dock tray capture" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Stop()
    {
        lock (_commands)
        {
            _shutdown.Cancel();
            _commands.Clear();
            Monitor.Pulse(_commands);
        }
    }

    private void Post(Action action)
    {
        lock (_commands)
        {
            if (IsStopping) return;
            _commands.Enqueue(action);
            Monitor.Pulse(_commands);
        }
    }

    public void RequestRefresh(bool manual)
    {
        lock (_commands)
        {
            if (IsStopping) return;
            if (manual) _manualPending = true;
            else _resetPending = true;
            Monitor.Pulse(_commands);
        }
    }

    public void SetTargetPixels(int pixels) => Post(() =>
    {
        _targetPixels = pixels;
        QueueHdIcons();
    });

    public void UpdateRunningApps(TrayAppIconResolver.App[] apps) => Post(() =>
    {
        _runningApps = apps;
        QueueHdIcons();
    });

    public void Activate(TrayIconEntry entry, bool rightButton)
    {
        var requested = Environment.TickCount64;
        Post(() =>
        {
            // 拒绝积压的操作和已被替换的快照。实际点击还会在 Catalog 中重新核对目标。
            if (Environment.TickCount64 - requested > 1500 || !_icons.Contains(entry)
                || (!_visibleValid && entry.Zone == TrayIconZone.Visible))
            {
                _visibleDue = Environment.TickCount64;
                return;
            }
            var id = _knownIds.GetValueOrDefault(TrayIconCatalog.Key(entry));
            var ok = TrayIconCatalog.ActivateVerified(entry, rightButton, id, _shutdown.Token, RefreshOpenOverflow);
            if (!ok) _visibleDue = Environment.TickCount64;
        });
    }

    private void Run()
    {
        var stamp = TrayEventLog.Stamp();
        try
        {
            TrayEventLog.Mark("watch.start");
            while (!IsStopping)
            {
                var action = NextAction();
                if (action is null || IsStopping) break;
                try { action(); }
                catch (Exception ex)
                {
                    // Explorer 的对象可能在两次调用之间失效。保留最后一次提交，稍后再枚举。
                    TrayEventLog.Mark("watch.failed", ex.GetType().Name);
                    InvalidateVisible();
                    _sampleDue = Environment.TickCount64 + SampleIntervalMs;
                }
                if (stamp >= 0 && _visibleDue != 0)
                {
                    TrayEventLog.Event("watch.start.total", TrayEventLog.Elapsed(stamp), $"icons={_icons.Count} hook={_structureEventsHooked}");
                    stamp = -1;
                }
            }
        }
        finally
        {
            UnhookStructureEvents();
            _sampleFrame.Dispose();
            foreach (var track in _tracks.Values) track.Dispose();
            TrayEventLog.Mark("watch.stop", $"icons={_icons.Count} samples={_sampleSeq}");
            TrayEventLog.Flush();
        }
    }

    // 只在取任务时持锁。慢速 UIA 和屏幕读取期间，界面可以随时投递新请求或停止监听。
    private Action? NextAction()
    {
        lock (_commands)
        {
            while (!IsStopping)
            {
                if (_resetPending || _manualPending)
                {
                    var reset = _resetPending;
                    var manual = _manualPending;
                    _resetPending = _manualPending = false;
                    _structureDue = long.MaxValue;
                    return () => Refresh(manual ? "manual" : "shell", reset);
                }
                if (_commands.TryDequeue(out var action)) return action;
                var now = Environment.TickCount64;
                var refreshAt = Math.Min(_visibleDue, _structureDue);
                if (now >= refreshAt)
                {
                    var reason = _visibleDue == 0 ? "start" : _structureDue <= now ? "uia" : "poll";
                    _structureDue = long.MaxValue;
                    return () => Refresh(reason);
                }
                if (now >= _overflowDue) return ReadOverflow;
                if (now >= _sampleDue) return OnSampleTick;
                var due = Math.Min(refreshAt, Math.Min(_overflowDue, _sampleDue));
                Monitor.Wait(_commands, (int)Math.Min(due - now, SampleIntervalMs));
            }
            return null;
        }
    }

    private void HookStructureEvents()
    {
        var stamp = TrayEventLog.Stamp();
        try
        {
            var trayWindow = Native.NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (trayWindow == IntPtr.Zero)
            {
                TrayEventLog.Mark("uia.hook", "Shell_TrayWnd 未找到");
                return;
            }
            _automation = (IUIAutomation)new CUIAutomationClass();
            _root = _automation.ElementFromHandle(trayWindow);
            if (_root is null)
            {
                TrayEventLog.Mark("uia.hook", "ElementFromHandle 返回 null");
                return;
            }
            _handler = new UiaStructureHandler(OnStructureChanged);
            _automation.AddStructureChangedEventHandler(_root, TreeScope.TreeScope_Subtree, null, _handler);
            _structureEventsHooked = true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            // 少数环境挂不上事件：保留滚动采样，Refresh 退化成由采样节流触发。
            _structureEventsHooked = false;
            _handler = null;
            _root = null;
            _automation = null;
            TrayEventLog.Mark("uia.hook.failed", ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            TrayEventLog.Event("uia.hook", TrayEventLog.Elapsed(stamp), $"ok={_structureEventsHooked}");
        }
    }

    private void UnhookStructureEvents()
    {
        if (_structureEventsHooked && _automation is not null && _root is not null && _handler is not null)
        {
            try
            {
                _automation.RemoveStructureChangedEventHandler(_root, _handler);
            }
            catch (COMException)
            {
                // explorer 重启后 root 会失效，忽略。
            }
        }
        _structureEventsHooked = false;
        _handler = null;
        _root = null;
        _automation = null;
    }

    // 从首个事件起合并 260ms 内的重排。持续到达的新事件不能无限推迟枚举。
    private void OnStructureChanged(StructureChangeType changeType, int runtimeIdLength)
    {
        lock (_commands)
        {
            if (IsStopping || _structureDue != long.MaxValue) return;
            _structureDue = Environment.TickCount64 + StructureDebounceMs;
            Monitor.Pulse(_commands);
        }
    }

    private bool StructurePending
    {
        get { lock (_commands) return _structureDue != long.MaxValue || _resetPending; }
    }

    private void OnSampleTick()
    {
        var stamp = TrayEventLog.Stamp();
        var taskbar = Native.NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (taskbar != _taskbar)
        {
            Refresh("shell", reset: true);
            return;
        }
        if (_visibleValid && !TrayIconCatalog.IsTaskbarReadable(taskbar)) InvalidateVisible();
        if (_includeOverflow)
        {
            var open = TrayIconCatalog.IsOverflowVisible();
            if (open && !_observedOverflow)
            {
                if (!_overflowRequested) _overflowAttempts = 0;
                _overflowDue = Math.Min(_overflowDue, Environment.TickCount64 + 220);
            }
            _observedOverflow = open;
        }
        var changed = _visibleValid && SampleIcons();
        if (_visibleValid && !_resolving && _hdGlyphs.Count < _targets.Length && Environment.TickCount64 >= _retryAt)
            QueueHdIcons();
        if (changed) Publish();
        _sampleDue = Environment.TickCount64 + SampleIntervalMs;
        // 保留启动样本和状态变化，平稳期每 60 帧写一次，避免空闲时持续写盘。
        _sampleSeq++;
        if (_sampleSeq <= HistoryFrames || changed || _sampleSeq % 60 == 0)
            TrayEventLog.Event("sample", TrayEventLog.Elapsed(stamp),
                $"#{_sampleSeq} tracks={_tracks.Count} flashing={_flashingKeys.Count} changed={(changed ? 1 : 0)} valid={_visibleValid}");
    }

    private void InvalidateVisible()
    {
        if (_visibleValid && _resolving) _hdVersion++;
        _visibleValid = false;
        if (!_observedOverflow) _overflowDue = long.MaxValue;
        _visibleDue = Environment.TickCount64 + (++_visibleFailures switch { 1 => 300, 2 => 900, _ => 4000 });
        if (_flashingKeys.Count == 0) return;
        _flashingKeys.Clear();
        Publish();
    }

    private void Refresh(string reason, bool reset = false)
    {
        var stamp = TrayEventLog.Stamp();
        // GUID 坐标来自实时任务栏，不能将跨越重排的匹配结果提交给旧按钮。
        if (_resolving && (reset || reason == "uia")) _hdVersion++;
        var taskbar = Native.NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (reset || taskbar != _taskbar)
        {
            UnhookStructureEvents();
            if (taskbar != _taskbar)
            {
                _taskbar = taskbar;
                _overflowRequested = _includeOverflow;
                _overflowAttempts = 0;
                _emptySince = null;
                _observedOverflow = false;
            }
        }
        if (reason == "manual" && _includeOverflow)
        {
            _overflowRequested = true;
            _overflowAttempts = 0;
        }
        if (!_structureEventsHooked && taskbar != IntPtr.Zero) HookStructureEvents();
        var success = TrayIconCatalog.TryCaptureVisible(out var visible);
        var now = Environment.TickCount64;
        if (taskbar != Native.NativeMethods.FindWindow("Shell_TrayWnd", null)) success = false;
        var suspectEmpty = success && visible.Count == 0 && _visibleIcons.Count != 0;
        if (suspectEmpty) _emptySince ??= now;
        else _emptySince = null;
        // 真实空集合必须在任务栏可读时再次确认。读取失败永远不清空上次图标。
        if (!success || (_emptySince is long since && now - since < 300))
        {
            InvalidateVisible();
            TrayEventLog.Event("refresh.deferred", TrayEventLog.Elapsed(stamp),
                $"reason={reason} empty={suspectEmpty} kept={_visibleIcons.Count} failures={_visibleFailures}");
            return;
        }
        if (IsStopping) return;
        _emptySince = null;
        _visibleFailures = 0;
        _visibleDue = now + (_structureEventsHooked ? 15000 : 4000);
        if (!_visibleValid || reset)
            foreach (var track in _tracks.Values) track.ResetHistory();
        _visibleValid = true;
        _visibleIcons = visible;
        // 同名可能是两个实例。只有运行时身份和按钮属性都一致，才移除跨区移动后的旧缓存。
        if (_overflowIcons.Count > 0)
        {
            var moved = _overflowIcons.Where(old => old.RuntimeIdentity.Length > 0 && old.Name.Length > 0
                && visible.Any(icon => icon.RuntimeIdentity == old.RuntimeIdentity && icon.Name == old.Name
                    && icon.AutomationId == old.AutomationId && icon.ClassName == old.ClassName)).ToHashSet();
            if (moved.Count > 0)
            {
                foreach (var icon in moved) _overflowGlyphs.Remove(TrayIconCatalog.Key(icon));
                _overflowIcons = _overflowIcons.Where(icon => !moved.Contains(icon)).ToArray();
            }
        }
        if (_includeOverflow && _overflowRequested && (_overflowDue == long.MaxValue || reason == "manual"))
            _overflowDue = now;
        ApplyCapture(reason, stamp);
    }

    // 点击时发现隐藏图标已经变化，使用当前已展开的浮层同步一次，绝不再次展开或重放点击。
    private void RefreshOpenOverflow()
    {
        _overflowRequested = false;
        _overflowAttempts = 0;
        ReadOverflow();
    }

    private void ReadOverflow()
    {
        _overflowDue = long.MaxValue;
        if (!_includeOverflow || IsStopping) return;
        var open = TrayIconCatalog.IsOverflowVisible();
        if (!open && (!_overflowRequested || !_visibleValid)) return;
        var stamp = TrayEventLog.Stamp();
        if (open) _overflowRequested = false;
        var allowOpen = _overflowRequested && _visibleValid;
        IReadOnlyList<TrayIconEntry>? captured = null;
        Dictionary<string, BitmapSource>? originals = null;
        var success = false;
        try
        {
            success = TrayIconCatalog.TryCaptureOverflow(allowOpen, hidden =>
            {
                if (IsStopping) return;
                captured = hidden;
                originals = TrayGlyphImage.CaptureScreenMany(hidden);
                // 浮层动画或图标刚加载时可能暂时只有背景。在同一个浮层里只重读缺图项。
                if (originals.Count < hidden.Count && !IsStopping)
                {
                    Thread.Sleep(80);
                    if (IsStopping || !TrayIconCatalog.IsOverflowVisible()) return;
                    var missing = hidden.Where(icon => !originals.ContainsKey(TrayIconCatalog.Key(icon)));
                    foreach (var (key, image) in TrayGlyphImage.CaptureScreenMany(missing)) originals[key] = image;
                }
            }, _shutdown.Token);
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException)
        {
            TrayEventLog.Mark("overflow.failed", ex.GetType().Name);
        }
        if (IsStopping) return;
        _observedOverflow = TrayIconCatalog.IsOverflowVisible();
        // Catalog 已在同一个浮层内二次确认空集合。成功返回空集合时直接提交，
        // 不要关闭浮层后再重新展开一次，避免合法空列表造成额外闪屏。
        if (!success || captured is null || originals is null)
        {
            // 用户自行展开时只在浮层仍可见期间重读。启动和手动刷新至多额外尝试两次。
            if (++_overflowAttempts <= 2 && (_observedOverflow || allowOpen))
                _overflowDue = Environment.TickCount64 + (_observedOverflow ? 300 : _overflowAttempts == 1 ? 1500 : 5000);
            else _overflowRequested = false;
            TrayEventLog.Event("overflow.deferred", TrayEventLog.Elapsed(stamp), $"attempt={_overflowAttempts} kept={_overflowIcons.Count}");
            return;
        }
        _overflowRequested = false;
        _overflowAttempts = 0;
        foreach (var icon in captured)
        {
            var key = TrayIconCatalog.Key(icon);
            if (icon.Name.Length > 0 && !originals.ContainsKey(key) && _overflowGlyphs.TryGetValue(key, out var previous)
                && _overflowIcons.Any(old => TrayIconCatalog.Key(old) == key && old.Name == icon.Name))
                originals[key] = previous;
        }
        _overflowGlyphs = originals;
        _overflowIcons = captured;
        ApplyCapture("overflow", stamp);
    }

    private void ApplyCapture(string reason, long stamp)
    {
        var beforeCount = _tracks.Count;
        var captureMs = TrayEventLog.Elapsed(stamp);
        var icons = (_includeOverflow ? _visibleIcons.Concat(_overflowIcons) : _visibleIcons)
            .DistinctBy(TrayIconCatalog.Key).ToArray();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        foreach (var icon in icons)
        {
            if (icon.Zone == TrayIconZone.Overflow) continue;
            var key = TrayIconCatalog.Key(icon);
            if (!seen.Add(key)) continue;
            if (_tracks.TryGetValue(key, out var track))
            {
                if (track.Icon.Bounds == icon.Bounds)
                {
                    if (track.Icon.Name != icon.Name || track.Icon.ClassName != icon.ClassName || track.Icon.AutomationId != icon.AutomationId
                        || (icon.Name.Length == 0 && icon.RuntimeIdentity.Length == 0 && reason == "uia"))
                    {
                        track.ResetHistory();
                        track.Glyph = null;
                        _flashingKeys.Remove(key);
                    }
                    else if (reason == "manual") track.RefreshGlyph = true;
                    track.Icon = icon;
                    continue;
                }
                track.Dispose();
                _tracks.Remove(key);
                _flashingKeys.Remove(key);
            }
            var sampler = TrayGlyphSampler.TryCreate(icon, foregroundOnly: true);
            if (sampler is null) continue;
            _tracks[key] = new IconTrack(key, icon, sampler);
            added++;
        }

        var removed = 0;
        foreach (var key in _tracks.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            _tracks[key].Dispose();
            _tracks.Remove(key);
            _flashingKeys.Remove(key);
            removed++;
        }

        // 另一枚图标发生变化时，保留未变项的对象身份，避免误丢仍然有效的排队点击。
        var previous = _icons.ToDictionary(TrayIconCatalog.Key, StringComparer.Ordinal);
        var changed = icons.Length != _icons.Count;
        for (var index = 0; index < icons.Length; index++)
        {
            var icon = icons[index];
            if (previous.TryGetValue(TrayIconCatalog.Key(icon), out var old) && old.Bounds == icon.Bounds
                && old.Name == icon.Name && old.AutomationId == icon.AutomationId && old.ClassName == icon.ClassName)
                icons[index] = old;
            if (!changed && !ReferenceEquals(icons[index], _icons[index])) changed = true;
        }
        if (changed) _icons = icons;
        var targets = icons.Select(icon => new TrayAppIconResolver.Target(TrayIconCatalog.Key(icon), icon.Name,
            icon.Zone == TrayIconZone.Visible ? icon.Bounds : null)).ToArray();
        if (changed || reason is "manual" or "shell"
            || (reason == "uia" && targets.Any(target => target.VisibleBounds.HasValue && target.Name.Length == 0)))
        {
            // 同一个按钮仅发生位移时沿用高清图。坐标发生变化后，GUID 仍会在点击前实时核对。
            var retained = new HashSet<string>(StringComparer.Ordinal);
            foreach (var icon in icons)
            {
                var key = TrayIconCatalog.Key(icon);
                if (!previous.TryGetValue(key, out var old)) continue;
                if (icon.Name.Length == 0 && (reason == "uia" || old.Bounds != icon.Bounds)) continue;
                if (old.Name == icon.Name && old.AutomationId == icon.AutomationId && old.ClassName == icon.ClassName)
                    retained.Add(key);
            }
            foreach (var key in _knownIds.Keys.Where(key => !retained.Contains(key)).ToArray()) _knownIds.Remove(key);
            foreach (var key in _hdGlyphs.Keys.Where(key => !retained.Contains(key)).ToArray())
            {
                _hdGlyphs.Remove(key);
                changed = true;
            }
            _targets = targets;
            QueueHdIcons(reload: reason == "manual");
        }
        else if (_hdPending && !_resolving) QueueHdIcons();
        var sampleStamp = TrayEventLog.Stamp();
        // 任务栏其它按钮的结构通知也会到达。图标未改变时保持原采样节拍。
        if (reason != "overflow" && (reason != "uia" || changed || added > 0 || Environment.TickCount64 >= _sampleDue))
        {
            changed |= SampleIcons();
            _sampleDue = Environment.TickCount64 + SampleIntervalMs;
        }
        var sampleMs = TrayEventLog.Elapsed(sampleStamp);

        var totalMs = TrayEventLog.Elapsed(stamp);
        var detail = $"reason={reason} icons={icons.Length} added={added} removed={removed} " +
                     $"tracked={beforeCount}->{_tracks.Count} capture={captureMs:0.0}ms sample={sampleMs:0.0}ms";
        TrayEventLog.Event("refresh", totalMs, detail);
        if (!_published || changed || reason is "overflow" or "manual") Publish();
    }

    /// <summary>共用一帧完成闪动检测和缺图补采，任一有更新时通知界面。</summary>
    private bool SampleIcons()
    {
        if (!_visibleValid || StructurePending || IsStopping) return false;
        var cursorKnown = Native.NativeMethods.GetCursorPos(out var cursor);

        // 先把没被光标盖住的图标收进一批，整条托盘只抓一次屏。
        // 隐藏（溢出）图标必须排除：溢出浮层收起后它们的坐标指向的是背后的桌面，
        // 采到的像素和图标无关，判定出来的“闪动”是假的。
        _sampleBatch.Clear();
        foreach (var track in _tracks.Values)
        {
            track.Sample = null;
            var bounds = track.Icon.Bounds;
            if (track.Icon.Zone != TrayIconZone.Visible || (cursorKnown && bounds.Contains(cursor.X, cursor.Y))
                || !TrayIconCatalog.IsIconExposed(_taskbar, bounds)) continue;
            _sampleBatch.Add(track.Sampler);
        }

        var comparable = 0;
        var transitions = 0;
        var captured = _sampleBatch.Count > 0 && _sampleFrame.TryCapture(_sampleBatch);
        foreach (var sampler in _sampleBatch)
        {
            if (IsStopping) return false;
            // 整帧不可用时仍允许逐枚恢复，读到的值在整帧校验通过后才提交。
            uint fingerprint;
            var read = captured
                ? sampler.TryReadFrom(_sampleFrame, out fingerprint) || sampler.TryRead(out fingerprint)
                : sampler.TryRead(out fingerprint);
            if (!read) continue;
            var track = _tracks[sampler.Key];
            track.Sample = fingerprint;
            if (track.LastFrame is not { } last) continue;
            comparable++;
            if (last != fingerprint) transitions++;
        }

        // 截图过程中托盘也可能重排。旧坐标读到的像素不要进入闪动历史或覆盖原图。
        if (StructurePending || IsStopping || _taskbar != Native.NativeMethods.FindWindow("Shell_TrayWnd", null)) return false;
        // 同一帧大部分图标一起变化通常是任务栏整体动画或被覆盖，不能当成新图案。
        var groupChange = comparable >= 3 && transitions * 4 >= comparable * 3;
        var changed = false;
        foreach (var track in _tracks.Values)
        {
            if (groupChange || track.Sample is not { } fingerprint)
            {
                track.ResetHistory();
                changed |= _flashingKeys.Remove(track.Key);
                continue;
            }
            track.Push(fingerprint);
            changed |= track.IsFlashing ? _flashingKeys.Add(track.Key) : _flashingKeys.Remove(track.Key);
            // 首次缺图直接补采，已有原图待新图案连续稳定两帧再更新。高清图优先级不变。
            var hasHd = _hdGlyphs.ContainsKey(track.Key);
            if (track.NeedsGlyph(hasHd) && TrayGlyphImage.FromSample(track.Sampler) is { } glyph)
            {
                track.SetGlyph(glyph, fingerprint);
                changed |= !hasHd;
            }
        }
        return changed;
    }

    private void Publish()
    {
        if (IsStopping || _dispatcher.HasShutdownStarted) return;
        _published = true;
        var glyphs = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        foreach (var entry in _icons)
        {
            var key = TrayIconCatalog.Key(entry);
            var source = _hdGlyphs.GetValueOrDefault(key) ?? (_tracks.TryGetValue(key, out var track)
                ? track.Glyph : _overflowGlyphs.GetValueOrDefault(key));
            if (source is { IsFrozen: true }) glyphs[key] = source;
        }
        var snapshot = new Snapshot(_icons, glyphs, new HashSet<string>(_flashingKeys, StringComparer.Ordinal));
        // UI 暂忙时只排一个回调。每次提交完整快照，新结果覆盖旧结果也不会丢掉结构变化。
        if (Interlocked.Exchange(ref _pending, snapshot) is not null) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var latest = Interlocked.Exchange(ref _pending, null);
            if (!IsStopping && latest is not null) _apply(this, latest);
        }));
    }

    // 只让一个后台任务读注册表和 Shell。发生重排时合并请求，只回填最新快照。
    private void QueueHdIcons(bool reload = false)
    {
        if (IsStopping) return;
        var version = ++_hdVersion;
        _reloadRequested |= reload;
        _hdPending = _targets.Length > 0;
        if (!_hdPending || _resolving || !_visibleValid || StructurePending) return;

        _hdPending = false;
        _resolving = true;
        var forceReload = _reloadRequested;
        _reloadRequested = false;
        var targets = _targets;
        var apps = _runningApps;
        var pixels = _targetPixels;
        _ = Task.Run(() =>
        {
            TrayAppIconResolver.Resolution? result = null;
            try { result = _resolver.Resolve(targets, apps, forceReload, pixels); }
            catch (Exception ex) { TrayEventLog.Mark("glyph.resolve.failed", ex.GetType().Name); }

            Post(() =>
            {
                _resolving = false;
                if (version != _hdVersion || !_visibleValid || StructurePending)
                {
                    QueueHdIcons();
                    return;
                }
                _retryAt = Environment.TickCount64 + 30_000;
                if (result is null) return;
                _knownIds = result.Ids;
                if (result.Icons.Count == _hdGlyphs.Count && result.Icons.All(pair =>
                    ReferenceEquals(pair.Value, _hdGlyphs.GetValueOrDefault(pair.Key)))) return;
                foreach (var key in _hdGlyphs.Keys)
                    if (!result.Icons.ContainsKey(key) && _tracks.TryGetValue(key, out var track)) track.RefreshGlyph = true;
                _hdGlyphs = result.Icons;
                Publish();
            });
        });
    }

    private sealed class IconTrack : IDisposable
    {
        private readonly Queue<uint> _history = new(HistoryFrames);

        public IconTrack(string key, TrayIconEntry icon, TrayGlyphSampler sampler)
        {
            Key = key;
            Icon = icon;
            Sampler = sampler;
        }

        public string Key { get; }

        public TrayIconEntry Icon { get; set; }

        public BitmapSource? Glyph { get; set; }

        public bool RefreshGlyph { get; set; }

        public TrayGlyphSampler Sampler { get; }

        private uint? _glyphFrame;
        private int _stableFrames;
        public uint? Sample { get; set; }
        public uint? LastFrame { get; private set; }
        public bool IsFlashing { get; private set; }

        public bool NeedsGlyph(bool hasHd) => Glyph is null || RefreshGlyph ||
            (!hasHd && !IsFlashing && _stableFrames >= 2 && LastFrame != _glyphFrame);

        public void SetGlyph(BitmapSource glyph, uint fingerprint)
        {
            Glyph = glyph;
            _glyphFrame = fingerprint;
            RefreshGlyph = false;
        }

        public void ResetHistory()
        {
            _history.Clear();
            LastFrame = null;
            IsFlashing = false;
            _stableFrames = 0;
        }

        public void Push(uint fingerprint)
        {
            _stableFrames = LastFrame == fingerprint ? _stableFrames + 1 : 1;
            LastFrame = fingerprint;
            _history.Enqueue(fingerprint);
            while (_history.Count > HistoryFrames) _history.Dequeue();
            // A→B→A 才算一次往返，持续变化的动画和状态切换不会凭两次变化就高亮。
            uint? previous = null, before = null;
            IsFlashing = false;
            foreach (var frame in _history)
            {
                if (previous == frame) continue;
                if (before == frame) IsFlashing = true;
                before = previous;
                previous = frame;
            }
        }

        public void Dispose() => Sampler.Dispose();
    }

    /// <summary>UIA 结构变化回调。事件在 UIA 自己的线程上到达。</summary>
    private sealed class UiaStructureHandler : IUIAutomationStructureChangedEventHandler
    {
        private readonly Action<StructureChangeType, int> _onChanged;

        public UiaStructureHandler(Action<StructureChangeType, int> onChanged) => _onChanged = onChanged;

        public void HandleStructureChangedEvent(IUIAutomationElement sender, StructureChangeType changeType, int[] runtimeId)
        {
            _onChanged(changeType, runtimeId?.Length ?? 0);
        }
    }
}
