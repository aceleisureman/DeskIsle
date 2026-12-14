using System.IO;
using System.Windows;
using DesktopOrganizer.Services;
using DesktopOrganizer.ViewModels;
using DesktopOrganizer.Views;

internal static partial class Program
{
    /// <summary>
    /// 失焦隐藏：主面板只要整个窗口失去焦点就该收起，设置页也不例外。
    /// 之前 IsSearchInteractionActive 把 IsSettingsPageOpen 也算作“交互中”，
    /// 导致设置页一打开，失焦隐藏就永久失效——这里锁住这个回归点。
    /// </summary>
    private static async Task VerifyPanelDeactivationHide(string output)
    {
        var settings = Settings();
        using var hotKey = new HotKeyService();
        using var mainPanelHotKey = new HotKeyService(firstHotKeyId: 3);
        var data = new PanelDataService(settings);
        var vm = new SettingsViewModel(settings, data, hotKey, mainPanelHotKey, () => { }, _ => { });
        var panelVm = new ShellPanelViewModel(data);
        var panel = new ShellPanelWindow
        {
            Width = 1280,
            Height = 720,
            Left = -20000,
            Top = -20000,
            ShowActivated = false,
            Topmost = false,
        };
        panel.SetViewModel(panelVm);
        try
        {
            panel.Show();
            await Drain();

            // 首页：没有任何理由阻止失焦隐藏。
            Check(!panel.IsSearchInteractionActive, "首页不阻止失焦隐藏");

            // 打开内嵌设置页——这是用户截图里的场景。
            panel.ShowSettingsPage(vm);
            await Drain();
            Check(panel.IsSettingsPageOpen, "设置页已在面板内打开");
            Check(!panel.IsSearchInteractionActive,
                "设置页打开时不阻止失焦隐藏（这是原先失效的那条）");

            // 设置页本身不该被误判成弹层。
            Check(!panel.IsChildDialogOpen, "设置页不算子对话框");
            Check(!panel.IsContextMenuOpen, "设置页不算上下文菜单");

            // 真正的弹层仍须豁免：子对话框打开时不能隐藏。
            typeof(ShellPanelWindow)
                .GetProperty("IsChildDialogOpen", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(panel, true);
            Check(panel.IsChildDialogOpen, "子对话框豁免仍然生效（可写回）");
            typeof(ShellPanelWindow)
                .GetProperty("IsChildDialogOpen", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(panel, false);

            Directory.CreateDirectory(output);
            WriteJson(Path.Combine(output, "panel-deactivation.json"), new
            {
                CapturedAt = DateTimeOffset.Now,
                SettingsPageOpen = panel.IsSettingsPageOpen,
                BlocksDeactivation = panel.IsSearchInteractionActive,
                ChildDialog = panel.IsChildDialogOpen,
                ContextMenu = panel.IsContextMenuOpen,
            });
        }
        finally
        {
            try { panel.Close(); } catch (InvalidOperationException) { }
        }
    }
}
