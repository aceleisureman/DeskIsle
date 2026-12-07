using System.Globalization;
using System.Windows.Data;

namespace DesktopOrganizer.Views;

/// <summary>菜单标题变动时同步图标，不占用已有动作分发使用的 Tag。</summary>
public sealed class MenuIconConverter : IValueConverter
{
    public static readonly MenuIconConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var title = (value?.ToString() ?? "").Replace("_", "");
        if (title.Contains("移除")) return IconLibrary.Remove;
        if (title.Contains("固定")) return IconLibrary.Pin;
        if (title.Contains("常用程序")) return IconLibrary.Star;
        if (title.Contains("复制")) return IconLibrary.Copy;
        if (title.Contains("剪切")) return IconLibrary.Cut;
        if (title.Contains("粘贴")) return IconLibrary.Paste;
        if (title.Contains("撤销")) return IconLibrary.Undo;
        if (title.Contains("全选")) return IconLibrary.SelectAll;
        if (title.Contains("删除")) return IconLibrary.Remove;
        if (title.Contains("管理员")) return IconLibrary.Shield;
        if (title.Contains("定位")) return IconLibrary.Reveal;
        if (title.Contains("刷新") || title.Contains("重载")) return IconLibrary.Refresh;
        if (title.Contains("设置")) return IconLibrary.MenuSettings;
        if (title.Contains("快捷启动")) return IconLibrary.Lightning;
        if (title.Contains("目录")) return IconLibrary.Folder;
        if (title.Contains("应用程序") || title.Contains("瓦片")) return IconLibrary.AppsGrid;
        if (title.Contains("抽屉")) return IconLibrary.Layers;
        if (title.Contains("品牌") || title.Contains("图标样式")) return IconLibrary.Palette;
        if (title.Contains("嵌入")) return IconLibrary.Embed;
        if (title.Contains("退出")) return IconLibrary.Power;
        if (title.Contains("面板")) return IconLibrary.Panel;
        return IconLibrary.Open;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
