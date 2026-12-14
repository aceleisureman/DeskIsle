using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace DesktopOrganizer.Services;

/// <summary>
/// 把 <see cref="PanelPalette"/> 写进任意窗口的 Resources。
/// 面板和设置窗口用不同的一套键名，这里统一映射，两边都能热切换。
/// </summary>
internal static class ThemeApplier
{
    // 菜单 Popup 不属于窗口的可视树，主题资源放到应用级才能同步更新。
    public static void ApplyMenuPalette(ResourceDictionary resources, PanelPalette palette)
    {
        void Put(string key, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }
        Put("MenuGlassFill", palette.Raised);
        Put("MenuInk", palette.TextPrimary);
        Put("MenuBlue", palette.Accent);
        Put("MenuOnAccent", palette.OnAccent);
        Put("MenuStroke", palette.SurfaceStroke);
        Put("MenuDivider", palette.Divider);
        Put("MenuDanger", palette.IsLight ? Color.FromRgb(196, 43, 28) : Color.FromRgb(248, 113, 113));

        // 提示浮层和暂时脱离窗口的列表模板也能解析颜色；窗口自己的资源仍优先。
        Put("BrushTileBg", palette.Raised);
        Put("BrushTextPrimary", palette.TextPrimary);
        Put("BrushTextSecondary", palette.TextSecondary);
        Put("BrushTextTertiary", palette.TextTertiary);
        Put("BrushAccent", palette.Accent);
        Put("BrushAccentBright", palette.AccentBright);
        Put("BrushHover", palette.Hover);
        Put("BrushHoverOverlay", WithAlpha(palette.TextPrimary, palette.IsLight ? (byte)0x08 : (byte)0x10));
        Put("BrushOverlayFill", palette.OverlayFill);
        Put("BrushOverlayStroke", palette.OverlayStroke);
    }

    public static void Apply(FrameworkElement root, PanelPalette palette, double backgroundOpacity = 1.0)
    {
        // 面板
        Set(root, "BrushBg", palette.Surface);
        Set(root, "BrushSurfaceStroke", palette.SurfaceStroke);
        Set(root, "BrushRaised", palette.Raised);
        Set(root, "BrushHover", palette.Hover);
        Set(root, "BrushRailBg", palette.Rail);
        Set(root, "BrushRailStroke", palette.RailStroke);
        Set(root, "BrushDivider", palette.Divider);
        Set(root, "BrushTextPrimary", palette.TextPrimary);
        Set(root, "BrushTextSecondary", palette.TextSecondary);
        Set(root, "BrushTextTertiary", palette.TextTertiary);
        Set(root, "BrushAccent", palette.Accent);
        Set(root, "BrushAccentBright", palette.AccentBright);
        Set(root, "BrushAccentSoft", palette.AccentSoft);
        Set(root, "BrushAccentSofter", palette.AccentSofter);
        Set(root, "BrushOnAccent", palette.OnAccent);
        Set(root, "BrushOverlayFill", palette.OverlayFill);
        Set(root, "BrushOverlayStroke", palette.OverlayStroke);

        // 兼容旧键
        Set(root, "BrushCardBg", palette.Raised);
        Set(root, "BrushTileBg", palette.Raised);
        Set(root, "BrushTileBgHover", palette.Hover);

        // 设置窗口
        Set(root, "BrushSidebar", palette.Rail);
        Set(root, "BrushCard", palette.Raised);
        Set(root, "BrushCardHover", palette.Hover);
        Set(root, "BrushInput", palette.Input);
        Set(root, "BrushControlFill", WithAlpha(palette.TextPrimary, palette.IsLight ? (byte)0x06 : (byte)0x0A));
        Set(root, "BrushControlHover", WithAlpha(palette.TextPrimary, palette.IsLight ? (byte)0x0D : (byte)0x16));
        Set(root, "BrushHoverOverlay", WithAlpha(palette.TextPrimary, palette.IsLight ? (byte)0x08 : (byte)0x10));
        Set(root, "BrushSelectionFill", WithAlpha(palette.Accent, 0x1C));
        Set(root, "BrushSelectionStroke", WithAlpha(palette.Accent, 0x66));
        Set(root, "BrushStatusBg", palette.Rail);

        var danger = palette.IsLight
            ? Color.FromRgb(0xC4, 0x2B, 0x1C)
            : Color.FromRgb(0xF8, 0x71, 0x71);
        Set(root, "BrushDanger", danger);
        Set(root, "BrushDangerSoft", WithAlpha(danger, 0x18));
        Set(root, "BrushDangerBorder", WithAlpha(danger, 0x55));
        ApplyBackgroundOpacity(root, backgroundOpacity);
    }

    private static readonly string[] BackgroundBrushKeys =
    {
        "BrushBg", "BrushRaised", "BrushHover", "BrushRailBg",
        "BrushCardBg", "BrushTileBg", "BrushTileBgHover",
        "BrushSidebar", "BrushCard", "BrushCardHover", "BrushInput", "BrushStatusBg",
        "BrushOverlayFill", "BrushControlFill", "BrushControlHover", "BrushHoverOverlay",
        "BrushSelectionFill", "BrushAccentSoft", "BrushAccentSofter", "BrushDangerSoft",
    };

    public static void ApplyBackgroundOpacity(FrameworkElement root, double opacity)
    {
        opacity = Math.Clamp(opacity, 0.3, 1.0);
        foreach (var key in BackgroundBrushKeys)
        {
            if (root.Resources[key] is not Brush brush) continue;
            // 背景分层联动：保留少量层次差，低透明度时 Dock、侧栏和卡片也明显通透。
            // 只调整画刷，不修改控件 Opacity，文字、图标和轮廓保持原有清晰度。
            var targetOpacity = key switch
            {
                "BrushBg" => opacity,
                "BrushRailBg" or "BrushSidebar" or "BrushStatusBg" => 0.12 + 0.88 * opacity,
                "BrushInput" => 0.16 + 0.84 * opacity,
                "BrushRaised" or "BrushHover" or "BrushCardBg" or "BrushTileBg"
                    or "BrushTileBgHover" or "BrushCard" or "BrushCardHover" => 0.08 + 0.92 * opacity,
                _ => opacity,
            };
            if (Math.Abs(brush.Opacity - targetOpacity) < 0.000001) continue;

            // 资源被模板使用时可能冻结：先在私有副本上完成修改，再发布。
            var updatedBrush = brush.CloneCurrentValue();
            updatedBrush.Opacity = targetOpacity;
            if (updatedBrush.CanFreeze) updatedBrush.Freeze();
            root.Resources[key] = updatedBrush;
        }
    }

    public static LinearGradientBrush CreatePanelSurface(PanelPalette palette, double opacity)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(0.8, 1),
            Opacity = Math.Clamp(opacity, 0.3, 1.0),
        };
        brush.GradientStops.Add(new GradientStop(Mix(palette.Surface, palette.Hover, 0.16), 0));
        brush.GradientStops.Add(new GradientStop(palette.Surface, 0.52));
        brush.GradientStops.Add(new GradientStop(Mix(palette.Surface, palette.Rail, 0.45), 1));
        return brush;
    }

    private static Color Mix(Color basis, Color tint, double amount)
        => Color.FromRgb(
            (byte)Math.Round(basis.R + (tint.R - basis.R) * amount),
            (byte)Math.Round(basis.G + (tint.G - basis.G) * amount),
            (byte)Math.Round(basis.B + (tint.B - basis.B) * amount));

    private static void Set(FrameworkElement root, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        root.Resources[key] = brush;
    }

    private static Color WithAlpha(Color color, byte alpha)
        => Color.FromArgb(alpha, color.R, color.G, color.B);
}
