using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfBrushes = System.Windows.Media.Brushes;

namespace DesktopOrganizer.Views;

/// <summary>多条件 AND：所有 bool 都为 true 才返回 true。</summary>
public sealed class AllTrueConverter : IMultiValueConverter
{
    public static readonly AllTrueConverter Instance = new();

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        foreach (var v in values)
        {
            if (v is not bool b || !b)
                return false;
        }
        return true;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>取字符串首字符（用于无图标时显示占位字母）。</summary>
public sealed class FirstCharConverter : IValueConverter
{
    public static readonly FirstCharConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string s && s.Length > 0)
            return s[..1].ToUpperInvariant();
        return "?";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>null → Visible, 非 null → Collapsed（用于图标缺失时显示占位文字）。</summary>
public sealed class NullToVisConverter : IValueConverter
{
    public static readonly NullToVisConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value == null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool → Visibility。</summary>
public sealed class BoolToVisConverter : IValueConverter
{
    public static readonly BoolToVisConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility v && v == Visibility.Visible;
}

/// <summary>布尔取反：面包屑最后一段是当前位置，需要禁用点击。</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public static readonly InverseBoolConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;
}

/// <summary>空字符串 → Visible，非空 → Collapsed（搜索框水印）。</summary>
public sealed class EmptyToVisConverter : IValueConverter
{
    public static readonly EmptyToVisConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isEmpty = string.IsNullOrEmpty(value as string);
        // parameter="inv" 时反转：非空 → Visible（用于错误提示等）
        if (string.Equals(parameter as string, "inv", StringComparison.OrdinalIgnoreCase))
            return isEmpty ? Visibility.Collapsed : Visibility.Visible;
        return isEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>"#RRGGBB" → SolidColorBrush（主题色色块）。</summary>
public sealed class HexToBrushConverter : IValueConverter
{
    public static readonly HexToBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && WpfColorConverter.ConvertFromString(hex) is WpfColor color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        return WpfBrushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>null → Collapsed, 非 null → Visible（图标存在时显示 Image）。</summary>
public sealed class NullToVisFalseConverter : IValueConverter
{
    public static readonly NullToVisFalseConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value != null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>IsDirectory bool → 目录/文件不同背景色。</summary>
public sealed class IsDirToBgConverter : IValueConverter
{
    public static readonly IsDirToBgConverter Instance = new();

    private static readonly SolidColorBrush DirBg;
    private static readonly SolidColorBrush FileBg;

    static IsDirToBgConverter()
    {
        DirBg = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#334CC2FF"));
        DirBg.Freeze();
        FileBg = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#24FFFFFF"));
        FileBg.Freeze();
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? DirBg : FileBg;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>目录 ID → SVG Path Geometry（用于 Path.Data 绑定）。</summary>
public sealed class DirIconConverter : IValueConverter
{
    public static readonly DirIconConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string id) return IconLibrary.Folder;
        if (id.StartsWith("builtin_desktop")) return IconLibrary.Monitor;
        if (id.StartsWith("builtin_downloads")) return IconLibrary.Download;
        if (id.StartsWith("builtin_apps")) return IconLibrary.AppsGrid;
        if (id.StartsWith("builtin_frequent")) return IconLibrary.FrequentStar;
        if (id.StartsWith("builtin_quick")) return IconLibrary.Lightning;
        return IconLibrary.Folder;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>集中存放所有 SVG Path Geometry（24×24 视图盒，2px 描边风格）。</summary>
public static class IconLibrary
{
    private static Geometry Build(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    /// <summary>放大镜（搜索）。</summary>
    public static readonly Geometry Search = Build(
        "M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zm0 2a5 5 0 1 1 0 10 5 5 0 0 1 0-10z M16 16 L20 20");

    /// <summary>齿轮（设置）。</summary>
    public static readonly Geometry Settings = Build(
        "M12 8.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 0 0 0-7zm0 2a1.5 1.5 0 1 1 0 3 1.5 1.5 0 0 1 0-3z " +
        "M19.4 13a7.5 7.5 0 0 0 0-2l2-1.5-2-3.5-2.4 1a7.4 7.4 0 0 0-1.7-1l-.4-2.6h-4l-.4 2.6a7.4 7.4 0 0 0-1.7 1l-2.4-1-2 3.5 2 1.5a7.5 7.5 0 0 0 0 2l-2 1.5 2 3.5 2.4-1a7.4 7.4 0 0 0 1.7 1l.4 2.6h4l.4-2.6a7.4 7.4 0 0 0 1.7-1l2.4 1 2-3.5-2-1.5z");

    /// <summary>显示器（桌面）。</summary>
    public static readonly Geometry Monitor = Build(
        "M4 5h16a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1zm0 2v7h16V7H4z M9 19h6v1.5H9z");

    /// <summary>下载（向下箭头到托盘）。</summary>
    public static readonly Geometry Download = Build(
        "M12 3v10m0 0l-4-4m4 4l4-4 M5 17v2a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-2");

    /// <summary>四宫格（应用）。</summary>
    public static readonly Geometry AppsGrid = Build(
        "M4 4h6v6H4z M14 4h6v6h-6z M4 14h6v6H4z M14 14h6v6h-6z");

    /// <summary>星形（常用程序）。</summary>
    public static readonly Geometry FrequentStar = Build(
        "M12 3 L14.8 8.7 L21 9.6 L16.5 14 L17.6 20.2 L12 17.3 L6.4 20.2 L7.5 14 L3 9.6 L9.2 8.7 Z");

    /// <summary>闪电（快捷启动）。</summary>
    public static readonly Geometry Lightning = Build(
        "M13 2 L4 14h6l-1 8 9-12h-6z");

    /// <summary>剪贴板。</summary>
    public static readonly Geometry Clipboard = Build(
        "M9 3h6a1 1 0 0 1 1 1v2H8V4a1 1 0 0 1 1-1z M8 5H6a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2h-2");

    /// <summary>文件夹。</summary>
    public static readonly Geometry Folder = Build(
        "M3 6a1 1 0 0 1 1-1h5l2 2h9a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V6z");

    /// <summary>打开的文件夹（空状态）。</summary>
    public static readonly Geometry FolderOpen = Build(
        "M3 7a1 1 0 0 1 1-1h5l2 2h9a1 1 0 0 1 1 1v1H8l-3 7H3a1 1 0 0 1-1-1V7z M8 11h13l-3 7H5z");

    /// <summary>加号。</summary>
    public static readonly Geometry Plus = Build(
        "M12 5v14 M5 12h14");

    /// <summary>上移箭头。</summary>
    public static readonly Geometry ArrowUp = Build("M12 19V5 M6 11l6-6 6 6");

    /// <summary>下移箭头。</summary>
    public static readonly Geometry ArrowDown = Build("M12 5v14 M6 13l6 6 6-6");

    /// <summary>左尖括号。</summary>
    public static readonly Geometry ChevronLeft = Build("M15 6l-6 6 6 6");

    /// <summary>右尖括号。</summary>
    public static readonly Geometry ChevronRight = Build("M9 6l6 6-6 6");

    /// <summary>关闭（叉号）。</summary>
    public static readonly Geometry Close = Build("M6 6l12 12 M18 6L6 18");

    /// <summary>最小化（横线）。</summary>
    public static readonly Geometry Minimize = Build("M5 12h14");

    /// <summary>最大化（方框）。</summary>
    public static readonly Geometry Maximize = Build("M5 5h14v14H5z");

    /// <summary>右上打开箭头。</summary>
    public static readonly Geometry ArrowUpRight = Build("M7 17L17 7 M9 7h8v8");

    // 菜单细线图标：统一 24×24 坐标，模板负责描边与状态颜色。
    public static readonly Geometry Open = Build("M14 4h6v6 M20 4L10 14 M10 4H5v15h15v-5");
    public static readonly Geometry Copy = Build("M9 9h11v11H9z M15 9V4H4v11h5");
    public static readonly Geometry Pin = Build("M8 3h8l-1 7 4 4v2H5v-2l4-4z M12 16v6");
    public static readonly Geometry Remove = Build("M5 7h14 M9 7V4h6v3 M7 7l1 14h8l1-14 M10 10v7 M14 10v7");
    public static readonly Geometry Shield = Build("M12 3l8 3v6c0 4-4 7-8 9-4-2-8-5-8-9V6z M12 8v5 M12 16v1");
    public static readonly Geometry Reveal = Build("M4 4h16v16H4z M8 8h8v8H8z M12 2v4 M12 18v4 M2 12h4 M18 12h4");
    public static readonly Geometry Refresh = Build("M20 10a8 8 0 0 0-14-5L3 8 M3 3v5h5 M4 14a8 8 0 0 0 14 5l3-3 M16 16h5v5");
    public static readonly Geometry MenuSettings = Build("M4 7h16 M4 17h16 M9 4v6 M15 14v6");
    public static readonly Geometry Layers = Build("M3 7l9-4 9 4-9 4z M3 12l9 4 9-4 M3 17l9 4 9-4");
    public static readonly Geometry Palette = Build("M12 3a9 9 0 1 0 0 18h2a2 2 0 0 0 0-4h-1a2 2 0 0 1 0-4h5a3 3 0 0 0 3-3c0-4-4-7-9-7z M7 8h.1 M12 6h.1 M17 8h.1 M6 13h.1");
    public static readonly Geometry Embed = Build("M3 4h18v16H3z M3 15h18 M9 8l3 3 3-3 M12 6v5");
    public static readonly Geometry Info = Build("M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18 M12 7v1 M12 11v6");
    public static readonly Geometry Power = Build("M12 3v9 M7 5a8 8 0 1 0 10 0");
    public static readonly Geometry Panel = Build("M3 4h18v16H3z M3 14h18 M8 17h8");
    public static readonly Geometry Star = Build("M12 3l2.8 5.7 6.2.9-4.5 4.4 1.1 6.2-5.6-3-5.6 3 1.1-6.2L3 9.6l6.2-.9z");
    public static readonly Geometry Cut = Build("M9 8a3 3 0 1 0-6 0 3 3 0 0 0 6 0z M9 17a3 3 0 1 0-6 0 3 3 0 0 0 6 0z M8 10L20 21 M8 15L20 3");
    public static readonly Geometry Paste = Build("M8 5H5v16h14V5h-3 M8 3h8v5H8z");
    public static readonly Geometry Undo = Build("M8 5L3 10l5 5 M3 10h10a7 7 0 0 1 7 7v3");
    public static readonly Geometry SelectAll = Build("M8 3H3v5 M16 3h5v5 M3 16v5h5 M21 16v5h-5 M8 8h8v8H8z");

    /// <summary>文档（默认文件）。</summary>
    public static readonly Geometry File = Build(
        "M6 3h8l5 5v12a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M13 3v6h6");

    /// <summary>图片。</summary>
    public static readonly Geometry Image = Build(
        "M5 4h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1z M5 16l4-4 4 4 3-3 4 4 M8.5 9.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3z");

    /// <summary>音乐。</summary>
    public static readonly Geometry Music = Build(
        "M9 18V5l11-2v13 M9 18a3 3 0 1 1-6 0 3 3 0 0 1 6 0z M20 16a3 3 0 1 1-6 0 3 3 0 0 1 6 0z");

    // ── 任务栏入口标记（24×24 视图盒）─────────────────────────────
    // 设计要点：与 Windows 徽标区分——圆角瓦片 + 留白更大的十字间隙 +
    // 左上角品牌橙强调块；16px 下仍能读出「四块拼贴」的轮廓。

    /// <summary>标记·瓦片底板（右上/左下/右下三块圆角瓦片）。</summary>
    public static readonly Geometry MarkTilesBase = Build(
        "M15.2 2h4.6a2.2 2.2 0 0 1 2.2 2.2v4.6a2.2 2.2 0 0 1-2.2 2.2h-4.6a2.2 2.2 0 0 1-2.2-2.2V4.2A2.2 2.2 0 0 1 15.2 2z " +
        "M4.2 13h4.6a2.2 2.2 0 0 1 2.2 2.2v4.6a2.2 2.2 0 0 1-2.2 2.2H4.2A2.2 2.2 0 0 1 2 19.8v-4.6A2.2 2.2 0 0 1 4.2 13z " +
        "M15.2 13h4.6a2.2 2.2 0 0 1 2.2 2.2v4.6a2.2 2.2 0 0 1-2.2 2.2h-4.6a2.2 2.2 0 0 1-2.2-2.2v-4.6A2.2 2.2 0 0 1 15.2 13z");

    /// <summary>标记·瓦片强调块（左上/单调，用品牌色）。</summary>
    public static readonly Geometry MarkTilesAccent = Build(
        "M4.2 2h4.6a2.2 2.2 0 0 1 2.2 2.2v4.6a2.2 2.2 0 0 1-2.2 2.2H4.2A2.2 2.2 0 0 1 2 8.8V4.2A2.2 2.2 0 0 1 4.2 2z");

    /// <summary>标记·抽屉层（三条递减的胶囊，隐喻「整理归位」）。</summary>
    public static readonly Geometry MarkStackBase = Build(
        "M5.5 3.5h13a2.5 2.5 0 0 1 0 5h-13a2.5 2.5 0 0 1 0-5z " +
        "M5.5 9.5h9a2.5 2.5 0 0 1 0 5h-9a2.5 2.5 0 0 1 0-5z");

    /// <summary>标记·抽屉层强调条（最短一条）。</summary>
    public static readonly Geometry MarkStackAccent = Build(
        "M5.5 15.5h5a2.5 2.5 0 0 1 0 5h-5a2.5 2.5 0 0 1 0-5z");

    /// <summary>标记·品牌底盘（圆角方块，承载内部图形）。</summary>
    public static readonly Geometry MarkPlate = Build(
        "M4 2h16a2 2 0 0 1 2 2v16a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2z");

    /// <summary>标记·品牌内部瓦片（四块白瓦，缩进重排）。</summary>
    public static readonly Geometry MarkBrandInner = Build(
        "M8 7h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1H8a1 1 0 0 1-1-1V8a1 1 0 0 1 1-1z " +
        "M14 7h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1h-3a1 1 0 0 1-1-1V8a1 1 0 0 1 1-1z " +
        "M8 13h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1H8a1 1 0 0 1-1-1v-3a1 1 0 0 1 1-1z " +
        "M14 13h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1h-3a1 1 0 0 1-1-1v-3a1 1 0 0 1 1-1z");
}

/// <summary>详细信息图形宿主：None 类型不显示画布。</summary>
public sealed class DetailVisualVisibilityConverter : IValueConverter
{
    public static readonly DetailVisualVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        value is DetailVisual.None or null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>已安装程序 → 快捷启动。将 InstalledApp 转为 ShortcutItem。</summary>
public sealed class AppToShortcutConverter : IValueConverter
{
    public static readonly AppToShortcutConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is Models.InstalledApp app)
        {
            return new Models.ShortcutItem
            {
                Name = app.Name,
                TargetPath = app.ExePath ?? string.Empty,
                Icon = app.Icon
            };
        }
        return value!;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
