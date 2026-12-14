using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.ViewModels;

/// <summary>面板底部那一条托盘图标镜像：图标集合来自 <see cref="TrayIconWatcher"/>，闪动状态驱动高亮。</summary>
internal sealed class TrayStripViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly TrayIconWatcher _watcher;
    private readonly Dictionary<string, TrayStripItem> _byKey = new(StringComparer.Ordinal);
    private bool _disposed;

    public TrayStripViewModel(Dispatcher dispatcher, bool includeOverflow = false)
    {
        _watcher = new TrayIconWatcher(dispatcher, includeOverflow);
        _watcher.Changed += OnTrayChanged;
    }

    public ObservableCollection<TrayStripItem> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    public bool HasFlashing => Items.Any(item => item.IsFlashing);

    /// <summary>结构变化事件挂没挂上（没挂上时内部按轮询兜底）。</summary>
    public bool StructureEventsHooked => _watcher.StructureEventsHooked;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Start()
    {
        if (_disposed) return;
        var stamp = TrayEventLog.Stamp();
        _watcher.Start();
        TrayEventLog.Event("strip.start", TrayEventLog.Elapsed(stamp), $"items={Items.Count}");
    }

    public void Stop() => _watcher.Stop();

    /// <summary>请求重新读取常驻图标和隐藏图标。</summary>
    public void RefreshNow() => _watcher.RefreshNow();

    internal void ResetShell() => _watcher.ResetShell();

    internal void SetDpiScale(double scale) => _watcher.SetDpiScale(scale);

    internal void UpdateRunningApps(IReadOnlyList<RunningDockApp> apps)
    {
        if (!_disposed) _watcher.UpdateRunningApps(apps);
    }

    private void OnTrayChanged(object? sender, TrayIconsChangedEventArgs e)
    {
        var stamp = TrayEventLog.Stamp();
        var hadFlashing = HasFlashing;
        if (e.IconSetChanged) Reconcile(e.Icons);

        var flashingChanged = false;
        foreach (var item in Items)
        {
            if (!e.IconSetChanged && _watcher.GetGlyph(item.Key) is { } glyph) item.SetIcon(glyph);
            var flashing = e.FlashingKeys.Contains(item.Key);
            if (item.IsFlashing == flashing) continue;
            item.IsFlashing = flashing;
            flashingChanged = true;
        }
        if (hadFlashing != HasFlashing) OnPropertyChanged(nameof(HasFlashing));

        TrayEventLog.Event("strip.update", TrayEventLog.Elapsed(stamp),
            $"icons={Items.Count} flashing={e.FlashingKeys.Count} flashingChanged={(flashingChanged ? 1 : 0)} setChanged={(e.IconSetChanged ? 1 : 0)}");
    }

    private void Reconcile(IReadOnlyList<TrayIconEntry> icons)
    {
        var stamp = TrayEventLog.Stamp();
        var ordered = new List<TrayStripItem>(icons.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var added = 0;
        foreach (var icon in icons)
        {
            var key = TrayIconCatalog.Key(icon);
            if (!seen.Add(key)) continue;
            var bitmap = _watcher.GetGlyph(key);
            if (_byKey.TryGetValue(key, out var existing))
            {
                existing.UpdateEntry(icon, bitmap);
                ordered.Add(existing);
                continue;
            }

            var item = new TrayStripItem(icon, bitmap, _watcher.Activate);
            _byKey[key] = item;
            ordered.Add(item);
            added++;
        }

        var prepareMs = TrayEventLog.Elapsed(stamp);
        var collectionStamp = TrayEventLog.Stamp();
        var countChanged = Items.Count != ordered.Count;
        // 保留未变化的容器、鼠标状态和滚动位置。先移除已退出项，避免后面的图标逐个前移。
        var removed = 0;
        for (var index = Items.Count - 1; index >= 0; index--)
        {
            var item = Items[index];
            if (seen.Contains(item.Key)) continue;
            _byKey.Remove(item.Key);
            Items.RemoveAt(index);
            removed++;
        }
        var moved = 0;
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            if (index < Items.Count && ReferenceEquals(Items[index], item)) continue;
            var previous = Items.IndexOf(item);
            if (previous < 0) Items.Insert(index, item);
            else
            {
                Items.Move(previous, index);
                moved++;
            }
        }
        var collectionMs = TrayEventLog.Elapsed(collectionStamp);
        if (countChanged) OnPropertyChanged(nameof(HasItems));
        TrayEventLog.Event("strip.rebuild", TrayEventLog.Elapsed(stamp),
            $"items={ordered.Count} new={added} removed={removed} moved={moved} missing={ordered.Count(item => item.Icon is null)} " +
            $"prepare={prepareMs:0.000}ms collection={collectionMs:0.000}ms");
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Changed -= OnTrayChanged;
        _watcher.Dispose();
        Items.Clear();
        _byKey.Clear();
    }
}

/// <summary>一条托盘图标：位图源 + 闪动标记 + 转发点击。</summary>
internal sealed class TrayStripItem : INotifyPropertyChanged
{
    private TrayIconEntry _entry;
    private ImageSource? _icon;
    private bool _isFlashing;

    public TrayStripItem(TrayIconEntry entry, ImageSource? icon, Action<TrayIconEntry, bool> activate)
    {
        _entry = entry;
        Key = TrayIconCatalog.Key(entry);
        _icon = icon;
        InvokeCommand = new RelayCommand(_ => activate(_entry, false));
        ContextMenuCommand = new RelayCommand(_ => activate(_entry, true));
    }

    public string Key { get; }

    public TrayIconEntry Entry => _entry;

    public string Name => string.IsNullOrWhiteSpace(_entry.Name) ? "托盘图标" : _entry.Name;

    public bool IsSystemChrome => _entry.Zone == TrayIconZone.SystemChrome;

    /// <summary>
    /// 隐藏图标（收在「显示隐藏的图标」浮层里）。界面上压暗一档，点击时先展开原生浮层再动作，
    /// 所以和常驻图标要能一眼区分开，避免用户以为点了没反应。
    /// </summary>
    public bool IsHidden => _entry.Zone == TrayIconZone.Overflow;

    public ImageSource? Icon => _icon;

    public void SetIcon(ImageSource? icon)
    {
        if (ReferenceEquals(_icon, icon)) return;
        _icon = icon;
        OnPropertyChanged(nameof(Icon));
    }

    public bool IsFlashing
    {
        get => _isFlashing;
        set
        {
            if (_isFlashing == value) return;
            _isFlashing = value;
            OnPropertyChanged();
        }
    }

    public ICommand InvokeCommand { get; }

    public ICommand ContextMenuCommand { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>短暂取图失败时保留已有位图，同位置更换应用后清掉旧图。</summary>
    public void UpdateEntry(TrayIconEntry entry, ImageSource? icon)
    {
        var renamed = entry.Name != _entry.Name;
        var changed = renamed || entry.ClassName != _entry.ClassName || entry.AutomationId != _entry.AutomationId;
        _entry = entry;
        if (icon is not null || changed || entry.Name.Length == 0) SetIcon(icon);
        if (renamed) OnPropertyChanged(nameof(Name));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
