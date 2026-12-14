using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using DesktopOrganizer.Core;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;
using WpfMessageBox = System.Windows.MessageBox;

namespace DesktopOrganizer.ViewModels;

/// <summary>设置窗口视图模型。改即存即应用。</summary>
internal sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly AppSettings _settings;
    private readonly PanelDataService _data;
    private readonly HotKeyService _hotKey;
    private readonly HotKeyService _mainPanelHotKey;
    private readonly HotKeyService? _clipboardHotKey;
    private readonly Action _applyTheme;
    private readonly Action<double> _applyOpacity;
    private readonly Action? _applyRunningDock;

    private string _statusText = string.Empty;
    private bool _statusIsError;
    private bool _autoStart;
    private int _autoStartReadVersion;
    private bool _hotKeyEnabled;
    private string _hotKeyText;
    private bool _mainPanelHotKeyEnabled;
    private string _mainPanelHotKeyText;
    private bool _clipboardHotKeyEnabled;
    private string _clipboardHotKeyText;
    private string _selectedTheme;
    private double _panelOpacity;
    private bool _isPanelOpacityDragging;
    private bool _panelOpacitySavePending;

    public ObservableCollection<ShortcutItem> Shortcuts => _data.Shortcuts;
    public ObservableCollection<DirectoryGroup> DirectoryGroups => _data.DirectoryGroups;
    public IReadOnlyList<ThemeColorOption> ThemeOptions => ThemePalette.Options;

    public ICommand AddShortcutCommand { get; }
    public ICommand AddFolderShortcutCommand { get; }
    public ICommand RemoveShortcutCommand { get; }
    public ICommand MoveShortcutUpCommand { get; }
    public ICommand MoveShortcutDownCommand { get; }
    public ICommand AddDirectoryGroupCommand { get; }
    public ICommand RemoveDirectoryGroupCommand { get; }
    public ICommand MoveDirectoryGroupUpCommand { get; }
    public ICommand MoveDirectoryGroupDownCommand { get; }
    public ICommand ApplyHotKeyCommand { get; }
    public ICommand ApplyMainPanelHotKeyCommand { get; }
    public ICommand ApplyClipboardHotKeyCommand { get; }
    public ICommand ResetAppearanceCommand { get; }
    public AppVersionInfo VersionInfo => AppVersionInfo.Current;
    public ICommand CopyVersionInfoCommand { get; }
    public AppUpdateViewModel Updates { get; }

    public SettingsViewModel(
        AppSettings settings,
        PanelDataService data,
        HotKeyService hotKey,
        HotKeyService mainPanelHotKey,
        Action applyTheme,
        Action<double> applyOpacity,
        AppUpdateViewModel? updates = null,
        Action? applyRunningDock = null,
        HotKeyService? clipboardHotKey = null)
    {
        _settings = settings;
        _data = data;
        _hotKey = hotKey;
        _mainPanelHotKey = mainPanelHotKey;
        _clipboardHotKey = clipboardHotKey;
        _applyTheme = applyTheme;
        _applyOpacity = applyOpacity;
        _applyRunningDock = applyRunningDock;
        Updates = updates ?? new AppUpdateViewModel();

        _autoStart = settings.AutoStart;
        _hotKeyEnabled = settings.HotKeyEnabled;
        _hotKeyText = settings.HotKeyCombo;
        _mainPanelHotKeyEnabled = mainPanelHotKey.Current is not null;
        _mainPanelHotKeyText = settings.MainPanelHotKeyCombo;
        _clipboardHotKeyEnabled = clipboardHotKey?.Current is not null;
        _clipboardHotKeyText = settings.ClipboardHotKeyCombo;
        _selectedTheme = ThemePalette.IsKnown(settings.ThemeColor) ? settings.ThemeColor : ThemePalette.Options[0].Hex;
        _panelOpacity = Math.Clamp(settings.PanelOpacity, 0.3, 1.0);

        AddShortcutCommand = new RelayCommand(_ => AddShortcutFiles());
        AddFolderShortcutCommand = new RelayCommand(_ => AddFolderShortcut());
        RemoveShortcutCommand = new RelayCommand(p => RemoveShortcut(p as ShortcutItem), p => p is ShortcutItem);
        MoveShortcutUpCommand = new RelayCommand(p => MoveShortcut(p as ShortcutItem, -1), p => CanMoveShortcut(p as ShortcutItem, -1));
        MoveShortcutDownCommand = new RelayCommand(p => MoveShortcut(p as ShortcutItem, 1), p => CanMoveShortcut(p as ShortcutItem, 1));
        AddDirectoryGroupCommand = new RelayCommand(_ => AddDirectoryGroup());
        RemoveDirectoryGroupCommand = new RelayCommand(p => RemoveDirectoryGroup(p as DirectoryGroup), p => p is DirectoryGroup);
        MoveDirectoryGroupUpCommand = new RelayCommand(p => MoveDirectoryGroup(p as DirectoryGroup, -1), p => CanMoveDirectoryGroup(p as DirectoryGroup, -1));
        MoveDirectoryGroupDownCommand = new RelayCommand(p => MoveDirectoryGroup(p as DirectoryGroup, 1), p => CanMoveDirectoryGroup(p as DirectoryGroup, 1));
        ApplyHotKeyCommand = new RelayCommand(_ => ApplyHotKey());
        ApplyMainPanelHotKeyCommand = new RelayCommand(_ => ApplyMainPanelHotKey());
        ApplyClipboardHotKeyCommand = new RelayCommand(_ => ApplyClipboardHotKey());
        ResetAppearanceCommand = new RelayCommand(_ => ResetAppearance());
        CopyVersionInfoCommand = new RelayCommand(_ => CopyVersionInfo());
        if (settings.MainPanelHotKeyEnabled && !_mainPanelHotKeyEnabled && mainPanelHotKey.Source is not null)
            SetStatus("主界面快捷键未生效，请在快捷键页面更换组合后保存。", isError: true);
        _ = RefreshAutoStartAsync();
    }

    private async Task RefreshAutoStartAsync()
    {
        var version = ++_autoStartReadVersion;
        try
        {
            var enabled = await Task.Run(AutoStartService.IsEnabled);
            // 页面已允许编辑时，不用稍晚返回的读取结果覆盖用户操作。
            if (version != _autoStartReadVersion) return;
            _autoStart = enabled;
            OnPropertyChanged(nameof(AutoStart));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"读取开机启动状态失败：{ex}"); }
    }

    public bool AutoStart
    {
        get => _autoStart;
        set
        {
            ++_autoStartReadVersion;
            if (_autoStart == value) return;
            if (!AutoStartService.SetEnabled(value))
            {
                SetStatus("开机自启设置失败，请检查当前用户权限。", isError: true);
                OnPropertyChanged(nameof(AutoStart)); // 回滚 UI 勾选
                return;
            }

            _autoStart = value;
            OnPropertyChanged();
            _settings.AutoStart = value;
            SaveWithStatus(value ? "已启用开机自启。" : "已关闭开机自启。");
        }
    }

    public bool RunningDockEnabled
    {
        get => _settings.RunningDockEnabled;
        set
        {
            if (_settings.RunningDockEnabled == value) return;
            _settings.RunningDockEnabled = value;
            OnPropertyChanged();
            _applyRunningDock?.Invoke();
            SaveWithStatus(value ? "已显示桌面 Dock。" : "已隐藏桌面 Dock。");
        }
    }

    public bool HotKeyEnabled
    {
        get => _hotKeyEnabled;
        set
        {
            if (_hotKeyEnabled == value) return;
            _hotKeyEnabled = value;
            OnPropertyChanged();

            if (!value)
            {
                _hotKey.Clear();
                _settings.HotKeyEnabled = false;
                SaveWithStatus("全局热键已停用。");
                return;
            }

            ApplyHotKey();
        }
    }

    public string HotKeyText
    {
        get => _hotKeyText;
        set
        {
            if (_hotKeyText == value) return;
            _hotKeyText = value;
            OnPropertyChanged();
        }
    }

    public bool MainPanelHotKeyEnabled
    {
        get => _mainPanelHotKeyEnabled;
        set
        {
            if (_mainPanelHotKeyEnabled == value) return;
            _mainPanelHotKeyEnabled = value;
            OnPropertyChanged();

            if (!value)
            {
                _mainPanelHotKey.Clear();
                _settings.MainPanelHotKeyEnabled = false;
                SaveWithStatus("主界面快捷键已停用。");
                return;
            }

            ApplyMainPanelHotKey();
        }
    }

    public string MainPanelHotKeyText
    {
        get => _mainPanelHotKeyText;
        set
        {
            if (_mainPanelHotKeyText == value) return;
            _mainPanelHotKeyText = value;
            OnPropertyChanged();
        }
    }

    public bool ClipboardHotKeyEnabled
    {
        get => _clipboardHotKeyEnabled;
        set
        {
            if (_clipboardHotKeyEnabled == value) return;
            _clipboardHotKeyEnabled = value;
            OnPropertyChanged();

            if (!value)
            {
                _clipboardHotKey?.Clear();
                _settings.ClipboardHotKeyEnabled = false;
                SaveWithStatus("剪贴板快捷键已停用。");
                return;
            }

            ApplyClipboardHotKey();
        }
    }

    public string ClipboardHotKeyText
    {
        get => _clipboardHotKeyText;
        set
        {
            if (_clipboardHotKeyText == value) return;
            _clipboardHotKeyText = value;
            OnPropertyChanged();
        }
    }

    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (_selectedTheme == value) return;
            if (!ThemePalette.TryNormalize(value, out var norm)) return;

            _selectedTheme = norm;
            OnPropertyChanged();
            _settings.ThemeColor = norm;
            _settings.AccentPreferenceVersion = 1;
            _settings.UseSystemAccent = false;
            OnPropertyChanged(nameof(UseSystemAccent));
            OnPropertyChanged(nameof(UseCustomAccent));
            _applyTheme();
            SaveWithStatus("主题色已更新。");
        }
    }

    public bool IsSystemTheme
    {
        get => !IsLightTheme && !IsDarkTheme;
        set { if (value) SetThemeMode("System"); }
    }

    public bool IsLightTheme
    {
        get => string.Equals(_settings.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase);
        set { if (value) SetThemeMode("Light"); }
    }

    public bool IsDarkTheme
    {
        get => string.Equals(_settings.ThemeMode, "Dark", StringComparison.OrdinalIgnoreCase);
        set { if (value) SetThemeMode("Dark"); }
    }

    public bool IsGlassAppearance
    {
        get => PanelPalette.NormalizeAppearance(_settings.PanelAppearance) == "WhiteGlass";
        set { if (value) SetAppearance("WhiteGlass"); }
    }

    public bool IsAdaptiveAppearance
    {
        get => PanelPalette.NormalizeAppearance(_settings.PanelAppearance) == "Adaptive";
        set { if (value) SetAppearance("Adaptive"); }
    }

    public bool IsMonochromeAppearance
    {
        get => PanelPalette.NormalizeAppearance(_settings.PanelAppearance) == "Monochrome";
        set { if (value) SetAppearance("Monochrome"); }
    }

    public bool IsWarmSandAppearance
    {
        get => PanelPalette.NormalizeAppearance(_settings.PanelAppearance) == "WarmSand";
        set { if (value) SetAppearance("WarmSand"); }
    }

    private void NotifyAppearanceChanged()
    {
        OnPropertyChanged(nameof(IsGlassAppearance));
        OnPropertyChanged(nameof(IsAdaptiveAppearance));
        OnPropertyChanged(nameof(IsMonochromeAppearance));
        OnPropertyChanged(nameof(IsWarmSandAppearance));
    }

    private void SetAppearance(string appearance)
    {
        if (PanelPalette.NormalizeAppearance(_settings.PanelAppearance) == appearance) return;
        _settings.PanelAppearance = appearance;
        NotifyAppearanceChanged();
        _applyTheme();
        var displayName = appearance switch
        {
            "Adaptive" => "柔和雾蓝",
            "Monochrome" => "石墨 · 珍珠白",
            "WarmSand" => "暖砂 · 琥珀",
            _ => "冷白玻璃",
        };
        SaveWithStatus($"全局配色风格已切换为「{displayName}」。");
    }

    public bool UseSystemAccent
    {
        get => _settings.UseSystemAccent;
        set
        {
            if (_settings.UseSystemAccent == value) return;
            _settings.UseSystemAccent = value;
            _settings.AccentPreferenceVersion = 1;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UseCustomAccent));
            _applyTheme();
            SaveWithStatus(value ? "强调色已跟随 Windows。" : "已启用自定义强调色。");
        }
    }

    public bool UseCustomAccent => !UseSystemAccent;

    private void SetThemeMode(string mode)
    {
        if (string.Equals(_settings.ThemeMode, mode, StringComparison.OrdinalIgnoreCase)) return;
        _settings.ThemeMode = mode;
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        _applyTheme();
        SaveWithStatus(mode == "System" ? "外观已跟随 Windows。" : "外观已更新。");
    }

    public double PanelOpacity
    {
        get => _panelOpacity;
        set
        {
            var v = Math.Clamp(value, 0.3, 1.0);
            if (Math.Abs(_panelOpacity - v) < 0.001) return;

            _panelOpacity = v;
            OnPropertyChanged();
            _settings.PanelOpacity = v;
            _applyOpacity(v);
            _panelOpacitySavePending = true;
            if (!_isPanelOpacityDragging) EndPanelOpacityDrag();
        }
    }

    public void BeginPanelOpacityDrag() => _isPanelOpacityDragging = true;

    public void EndPanelOpacityDrag()
    {
        _isPanelOpacityDragging = false;
        if (!_panelOpacitySavePending) return;
        _panelOpacitySavePending = false;
        SaveWithStatus($"面板透明度已调整为 {_panelOpacity:P0}。");
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set
        {
            if (_statusIsError == value) return;
            _statusIsError = value;
            OnPropertyChanged();
        }
    }

    private void CopyVersionInfo()
    {
        try
        {
            System.Windows.Clipboard.SetText(VersionInfo.Summary);
            SetStatus("版本信息已复制。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus("剪贴板正忙，请稍后重试。", isError: true);
        }
    }

    private void ApplyHotKey()
    {
        if (!HotKeyCombo.TryParse(_hotKeyText, out var combo) || combo is null)
        {
            _hotKeyEnabled = _hotKey.Current is not null;
            OnPropertyChanged(nameof(HotKeyEnabled));
            SetStatus("热键格式无效：至少需要一个修饰键和一个主键。", isError: true);
            return;
        }

        var error = combo.Modifiers == _mainPanelHotKey.Current?.Modifiers
            && combo.VirtualKey == _mainPanelHotKey.Current?.VirtualKey
            ? "此组合已用于打开主界面，请选择不同的快捷键。"
            : combo.Modifiers == _clipboardHotKey?.Current?.Modifiers
                && combo.VirtualKey == _clipboardHotKey?.Current?.VirtualKey
                ? "此组合已用于剪贴板历史，请选择不同的快捷键。"
                : _hotKey.Apply(combo);
        if (error is not null)
        {
            SetStatus(error, isError: true);
            _hotKeyEnabled = _hotKey.Current is not null;
            OnPropertyChanged(nameof(HotKeyEnabled));
            return;
        }

        _settings.HotKeyCombo = combo.Format();
        _settings.HotKeyEnabled = true;
        _hotKeyEnabled = true;
        OnPropertyChanged(nameof(HotKeyEnabled));
        _hotKeyText = combo.Format();
        OnPropertyChanged(nameof(HotKeyText));
        SaveWithStatus($"热键已生效：{combo.Format()}");
    }

    private void ApplyMainPanelHotKey()
    {
        if (!HotKeyCombo.TryParse(_mainPanelHotKeyText, out var combo) || combo is null)
        {
            _mainPanelHotKeyEnabled = _mainPanelHotKey.Current is not null;
            OnPropertyChanged(nameof(MainPanelHotKeyEnabled));
            SetStatus("热键格式无效：至少需要一个修饰键和一个主键。", isError: true);
            return;
        }

        var error = combo.Modifiers == _hotKey.Current?.Modifiers
            && combo.VirtualKey == _hotKey.Current?.VirtualKey
            ? "此组合已用于快捷启动，请选择不同的快捷键。"
            : combo.Modifiers == _clipboardHotKey?.Current?.Modifiers
                && combo.VirtualKey == _clipboardHotKey?.Current?.VirtualKey
                ? "此组合已用于剪贴板历史，请选择不同的快捷键。"
                : _mainPanelHotKey.Apply(combo);
        if (error is not null)
        {
            _mainPanelHotKeyEnabled = _mainPanelHotKey.Current is not null;
            OnPropertyChanged(nameof(MainPanelHotKeyEnabled));
            SetStatus(error, isError: true);
            return;
        }

        _settings.MainPanelHotKeyCombo = combo.Format();
        _settings.MainPanelHotKeyEnabled = true;
        _mainPanelHotKeyEnabled = true;
        _mainPanelHotKeyText = combo.Format();
        OnPropertyChanged(nameof(MainPanelHotKeyEnabled));
        OnPropertyChanged(nameof(MainPanelHotKeyText));
        SaveWithStatus($"主界面快捷键已生效：{combo.Format()}");
    }

    private void ApplyClipboardHotKey()
    {
        if (_clipboardHotKey is null) return;
        if (!HotKeyCombo.TryParse(_clipboardHotKeyText, out var combo) || combo is null)
        {
            _clipboardHotKeyEnabled = _clipboardHotKey.Current is not null;
            OnPropertyChanged(nameof(ClipboardHotKeyEnabled));
            SetStatus("热键格式无效：至少需要一个修饰键和一个主键。", isError: true);
            return;
        }

        var error = combo.Modifiers == _hotKey.Current?.Modifiers && combo.VirtualKey == _hotKey.Current?.VirtualKey
            ? "此组合已用于快捷启动，请选择不同的快捷键。"
            : combo.Modifiers == _mainPanelHotKey.Current?.Modifiers && combo.VirtualKey == _mainPanelHotKey.Current?.VirtualKey
                ? "此组合已用于打开主界面，请选择不同的快捷键。"
                : _clipboardHotKey.Apply(combo);
        if (error is not null)
        {
            SetStatus(error, isError: true);
            _clipboardHotKeyEnabled = _clipboardHotKey.Current is not null;
            OnPropertyChanged(nameof(ClipboardHotKeyEnabled));
            return;
        }

        _settings.ClipboardHotKeyCombo = combo.Format();
        _settings.ClipboardHotKeyEnabled = true;
        _clipboardHotKeyEnabled = true;
        _clipboardHotKeyText = combo.Format();
        OnPropertyChanged(nameof(ClipboardHotKeyEnabled));
        OnPropertyChanged(nameof(ClipboardHotKeyText));
        SaveWithStatus($"剪贴板快捷键已生效：{combo.Format()}");
    }

    private int _saveStatusVersion;

    private async void SaveWithStatus(string successMessage)
    {
        var version = ++_saveStatusVersion;
        var saved = await _settings.SaveAsync();
        if (version != _saveStatusVersion) return;
        if (saved) SetStatus(successMessage);
        else SetStatus($"当前修改已应用，但未保存：{_settings.LastSaveError}", isError: true);
    }

    private void AddShortcutFiles()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择快捷方式或程序",
            Multiselect = true,
            Filter = "快捷方式|*.lnk|程序|*.exe;*.bat;*.cmd|所有文件|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var added = 0;
        var skipped = 0;
        foreach (var path in dlg.FileNames)
        {
            if (Shortcuts.Any(item => PathsEqual(item.TargetPath, path)))
            {
                skipped++;
                continue;
            }

            _data.AddShortcut(new ShortcutItem
            {
                Name = Path.GetFileNameWithoutExtension(path),
                TargetPath = path
            });
            added++;
        }

        SetStatus(skipped == 0
            ? $"已添加 {added} 个快捷启动项。"
            : $"已添加 {added} 个，跳过 {skipped} 个重复项。");
    }

    private void AddFolderShortcut()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "选择要添加的文件夹" };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        if (Shortcuts.Any(item => PathsEqual(item.TargetPath, dlg.SelectedPath)))
        {
            SetStatus("该文件夹已经存在于快捷启动项中。", isError: true);
            return;
        }

        _data.AddShortcut(new ShortcutItem
        {
            Name = Path.GetFileName(dlg.SelectedPath),
            TargetPath = dlg.SelectedPath
        });
        SetStatus("文件夹快捷项已添加。");
    }

    private void RemoveShortcut(ShortcutItem? item)
    {
        if (item is null) return;
        if (WpfMessageBox.Show(
                $"确定从快捷启动项中移除“{item.Name}”吗？",
                "移除快捷项",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _data.RemoveShortcut(item);
        RefreshListCommandStates();
        SetStatus($"已移除“{item.Name}”。");
    }

    private void MoveShortcut(ShortcutItem? item, int offset)
    {
        if (!CanMoveShortcut(item, offset)) return;
        _data.MoveShortcut(item!, offset);
        RefreshListCommandStates();
        SetStatus(offset < 0 ? "快捷项已上移。" : "快捷项已下移。");
    }

    private void AddDirectoryGroup()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "选择要扫描的目录" };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        if (DirectoryGroups.Any(group => PathsEqual(group.Path, dlg.SelectedPath)))
        {
            SetStatus("该目录已经存在于目录分组中。", isError: true);
            return;
        }

        _data.AddDirectoryGroup(dlg.SelectedPath);
        RefreshListCommandStates();
        SetStatus("目录分组已添加，正在扫描内容。");
    }

    private void RemoveDirectoryGroup(DirectoryGroup? group)
    {
        if (group is null) return;
        if (WpfMessageBox.Show(
                $"确定移除目录分组“{group.DisplayName}”吗？\n不会删除磁盘中的原始文件。",
                "移除目录分组",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _data.RemoveDirectoryGroup(group);
        RefreshListCommandStates();
        SetStatus($"已移除目录分组“{group.DisplayName}”。");
    }

    private void MoveDirectoryGroup(DirectoryGroup? group, int offset)
    {
        if (!CanMoveDirectoryGroup(group, offset)) return;
        _data.MoveDirectoryGroup(group!, offset);
        RefreshListCommandStates();
        SetStatus(offset < 0 ? "目录分组已上移。" : "目录分组已下移。");
    }

    private bool CanMoveShortcut(ShortcutItem? item, int offset)
    {
        if (item is null) return false;
        var index = Shortcuts.IndexOf(item);
        var target = index + offset;
        return index >= 0 && target >= 0 && target < Shortcuts.Count;
    }

    private bool CanMoveDirectoryGroup(DirectoryGroup? group, int offset)
    {
        if (group is null) return false;
        var index = DirectoryGroups.IndexOf(group);
        var target = index + offset;
        return index >= 0 && target >= 0 && target < DirectoryGroups.Count;
    }

    private void ResetAppearance()
    {
        _settings.ThemeMode = "System";
        _settings.PanelAppearance = "WhiteGlass";
        NotifyAppearanceChanged();
        _settings.UseSystemAccent = false;
        _settings.AccentPreferenceVersion = 1;
        _settings.ThemeColor = ThemePalette.Options[0].Hex;
        _selectedTheme = _settings.ThemeColor;
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(UseSystemAccent));
        OnPropertyChanged(nameof(UseCustomAccent));
        OnPropertyChanged(nameof(SelectedTheme));
        _applyTheme();
        PanelOpacity = 1.0;
        SaveWithStatus("已恢复玻璃配色、系统明暗与白色强调色。");
    }

    private void RefreshListCommandStates()
    {
        (RemoveShortcutCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MoveShortcutUpCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MoveShortcutDownCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RemoveDirectoryGroupCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MoveDirectoryGroupUpCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MoveDirectoryGroupDownCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void SetStatus(string message, bool isError = false)
    {
        StatusIsError = isError;
        StatusText = message;
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
