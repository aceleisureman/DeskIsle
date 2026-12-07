using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace DesktopOrganizer.Views;

public partial class SettingsPage : System.Windows.Controls.UserControl
{
    private int _activeSection = -1;
    private PanelPalette? _palette;

    public SettingsPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => (DataContext as SettingsViewModel)?.EndPanelOpacityDrag();
        // 延迟设置选中项，避免 InitializeComponent 时触发 OnNavChanged 导致 null 引用
        NavList.SelectedIndex = 0;
        Loaded += (_, _) =>
        {
            var section = NavList.SelectedIndex switch
            {
                1 => SectionHotKey,
                2 => SectionContent,
                3 => SectionDisplay,
                4 => SectionAbout,
                _ => SectionGeneral,
            };
            SettingsMotion.Reveal(section, 8);
        };
    }

    /// <summary>同步独立窗口和 Dock 页面中的设置配色。</summary>
    public void ApplyPalette(PanelPalette palette, double backgroundOpacity = 1.0)
    {
        _palette = palette;
        ThemeApplier.Apply(this, palette, backgroundOpacity);
        // 选区使用中性色，白色强调色在浅色模式下仍有清晰轮廓。
        SetBrush("SettingsSelectedFill", System.Windows.Media.Color.FromArgb(
            palette.IsLight ? (byte)0x0D : (byte)0x14, palette.TextPrimary.R, palette.TextPrimary.G, palette.TextPrimary.B));
        SetBrush("SettingsSelectedStroke", System.Windows.Media.Color.FromArgb(
            palette.IsLight ? (byte)0x42 : (byte)0x55, palette.TextPrimary.R, palette.TextPrimary.G, palette.TextPrimary.B));
        ApplyReadingSurface(backgroundOpacity);
    }

    public void SetBackgroundOpacity(double opacity)
    {
        ThemeApplier.ApplyBackgroundOpacity(this, opacity);
        ApplyReadingSurface(opacity);
    }

    private void ApplyReadingSurface(double opacity)
    {
        if (_palette is not { } palette) return;
        // 连续底板阻隔桌面杂色，仍随透明度变化；正文与图标始终保持不透明。
        SetBrush("SettingsWorkspaceFill", palette.Surface, 0.55 + 0.45 * Math.Clamp(opacity, 0.3, 1.0));
    }

    private void SetBrush(string key, System.Windows.Media.Color color, double opacity = 1.0)
    {
        var brush = new SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        Resources[key] = brush;
    }

    private void OnOpacityDragStarted(object sender, DragStartedEventArgs e)
        => (DataContext as SettingsViewModel)?.BeginPanelOpacityDrag();

    private void OnOpacityDragCompleted(object sender, DragCompletedEventArgs e)
        => (DataContext as SettingsViewModel)?.EndPanelOpacityDrag();

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, NavList)) return;
        // 初始化期间控件可能尚未创建，需判空
        if (SectionGeneral is null || SectionHotKey is null || SectionContent is null || SectionDisplay is null || SectionAbout is null)
            return;

        var index = NavList.SelectedIndex;
        var sections = new[] { SectionGeneral, SectionHotKey, SectionContent, SectionDisplay, SectionAbout };
        if (index < 0 || index >= sections.Length || index == _activeSection) return;
        var headings = new[]
        {
            ("常规", "安排启动行为，快速调整常用偏好。"),
            ("快捷键", "无需离开当前工作，一键打开快捷启动。"),
            ("面板内容", "管理应用与目录，调整你习惯的顺序。"),
            ("外观", "选择明暗、配色与恰到好处的通透感。"),
            ("关于 / 版本", "版本信息与更新记录，一处查看。"),
        };
        PageTitle.Text = headings[index].Item1;
        PageDescription.Text = headings[index].Item2;
        var direction = index >= _activeSection ? 1 : -1;
        _activeSection = index;
        for (var i = 0; i < sections.Length; i++)
        {
            SettingsMotion.Stop(sections[i]);
            sections[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }
        SettingsMotion.Reveal(sections[index], direction * 10);
    }

    private void OnSettingsShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string value } && int.TryParse(value, out var index)
            && index >= 0 && index < NavList.Items.Count)
        {
            NavList.SelectedIndex = index;
            if (NavList.Items[index] is ListBoxItem item) item.Focus();
        }
    }

    private void OnHotKeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var text = CaptureHotKey(e);
        if (text is null) return;

        if (DataContext is SettingsViewModel vm)
        {
            vm.HotKeyText = text;
        }
    }

    /// <summary>把 WPF 按键事件转为 "Ctrl+Alt+S" 文本。仅修饰键组合按下时返回 null。</summary>
    private static string? CaptureHotKey(KeyEventArgs e)
    {
        var mods = new System.Collections.Generic.List<string>();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods.Add("Ctrl");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods.Add("Alt");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods.Add("Shift");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods.Add("Win");

        var key = MapKey(e.Key);
        if (key is null || mods.Count == 0) return null;

        return string.Join("+", mods) + "+" + key;
    }

    private static string? MapKey(Key key)
    {
        if (key >= Key.A && key <= Key.Z) return key.ToString();
        if (key >= Key.D0 && key <= Key.D9) return key.ToString().Substring(1);
        if (key >= Key.F1 && key <= Key.F24) return key.ToString();

        return key switch
        {
            Key.Space => "Space",
            Key.Enter => "Enter",
            Key.Tab => "Tab",
            Key.Escape => "Esc",
            Key.Delete => "Delete",
            Key.Back => "Back",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Insert => "Insert",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            _ => null,
        };
    }
}
