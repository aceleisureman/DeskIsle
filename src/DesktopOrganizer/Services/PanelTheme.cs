using System.Windows.Media;
using Microsoft.Win32;
using Color = System.Windows.Media.Color;

namespace DesktopOrganizer.Services;

/// <summary>面板主题模式。</summary>
public enum ThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>
/// 面板调色板。所有面板颜色都从这里出，禁止在 XAML 里写死色值。
/// 明暗两套配方都按 Win11 Fluent 的中性灰阶设计：深色不用纯黑，浅色不用纯白。
/// </summary>
public sealed record PanelPalette
{
    public required Color Surface { get; init; }
    public required Color SurfaceStroke { get; init; }
    public required Color Raised { get; init; }
    public required Color Hover { get; init; }
    public required Color Rail { get; init; }
    public required Color RailStroke { get; init; }
    public required Color Divider { get; init; }
    public required Color TextPrimary { get; init; }
    public required Color TextSecondary { get; init; }
    public required Color TextTertiary { get; init; }
    public required Color Accent { get; init; }
    public required Color AccentBright { get; init; }
    public required Color AccentSoft { get; init; }
    public required Color AccentSofter { get; init; }
    public required Color OverlayFill { get; init; }
    public required Color OverlayStroke { get; init; }
    public required Color OnAccent { get; init; }

    public bool IsLight { get; init; }
    public bool IsGlass { get; init; }
    public string Appearance { get; init; } = "Adaptive";
    private Color? InputOverride { get; init; }
    public Color Input => InputOverride ?? (IsLight
        ? Color.FromRgb(0xF4, 0xF7, 0xFC)
        : Color.FromRgb(0x1A, 0x23, 0x31));

    public static string NormalizeAppearance(string? appearance)
        => string.Equals(appearance, "Monochrome", StringComparison.OrdinalIgnoreCase) ? "Monochrome"
            : string.Equals(appearance, "Adaptive", StringComparison.OrdinalIgnoreCase) ? "Adaptive"
            : string.Equals(appearance, "WarmSand", StringComparison.OrdinalIgnoreCase) ? "WarmSand"
            : "WhiteGlass";

    /// <summary>统一入口：材质与明暗模式独立，所有窗口使用同一套配方。</summary>
    public static PanelPalette Create(bool light, Color accent, string? appearance)
        => NormalizeAppearance(appearance) switch
        {
            "Monochrome" => CreateMonochrome(light, accent),
            "WarmSand" => CreateWarmSand(light, accent),
            "WhiteGlass" => light ? CreateGlass(accent) : CreateDarkGlass(accent),
            _ => Create(light, accent),
        };

    /// <summary>暖砂 · 琥珀：温润纸感浅色与暖炭深色，长时间阅读更柔和。</summary>
    private static PanelPalette CreateWarmSand(bool light, Color accent) => Create(light, accent) with
    {
        Appearance = "WarmSand",
        Surface = light ? Color.FromRgb(0xF5, 0xF0, 0xE7) : Color.FromRgb(0x1F, 0x1C, 0x18),
        SurfaceStroke = light ? Color.FromArgb(0x38, 0x84, 0x74, 0x60) : Color.FromArgb(0x2E, 0xF5, 0xE6, 0xD3),
        Raised = light ? Color.FromRgb(0xFD, 0xFB, 0xF7) : Color.FromRgb(0x2B, 0x27, 0x22),
        Hover = light ? Color.FromRgb(0xEB, 0xE3, 0xD6) : Color.FromRgb(0x38, 0x33, 0x2C),
        Rail = light ? Color.FromRgb(0xEB, 0xE4, 0xD8) : Color.FromRgb(0x23, 0x1F, 0x1B),
        RailStroke = light ? Color.FromArgb(0x2A, 0x7D, 0x6E, 0x5A) : Color.FromArgb(0x24, 0xF5, 0xE6, 0xD3),
        Divider = light ? Color.FromArgb(0x22, 0x76, 0x66, 0x52) : Color.FromArgb(0x1E, 0xF5, 0xE6, 0xD3),
        TextPrimary = light ? Color.FromRgb(0x2B, 0x25, 0x1F) : Color.FromRgb(0xF4, 0xEF, 0xE7),
        TextSecondary = light ? Color.FromRgb(0x5E, 0x53, 0x47) : Color.FromRgb(0xCE, 0xC4, 0xB6),
        TextTertiary = light ? Color.FromRgb(0x7B, 0x6E, 0x60) : Color.FromRgb(0xA8, 0x9D, 0x8F),
        InputOverride = light ? Color.FromRgb(0xFA, 0xF7, 0xF1) : Color.FromRgb(0x26, 0x22, 0x1D),
        OverlayFill = light ? Color.FromArgb(0x0D, 0x5A, 0x4A, 0x36) : Color.FromArgb(0x0E, 0xF5, 0xE6, 0xD3),
        OverlayStroke = light ? Color.FromArgb(0x2A, 0x7D, 0x6E, 0x5A) : Color.FromArgb(0x28, 0xF5, 0xE6, 0xD3),
    };

    /// <summary>珍珠白 / 石墨黑：去除蓝调，以中性灰阶区分输入、卡片与导航层。</summary>
    private static PanelPalette CreateMonochrome(bool light, Color accent) => Create(light, accent) with
    {
        Appearance = "Monochrome",
        Surface = light ? Color.FromRgb(0xF5, 0xF5, 0xF4) : Color.FromRgb(0x1B, 0x1B, 0x1D),
        SurfaceStroke = light ? Color.FromArgb(0x36, 0x70, 0x70, 0x74) : Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF),
        Raised = light ? Color.FromRgb(0xFF, 0xFF, 0xFE) : Color.FromRgb(0x27, 0x27, 0x2A),
        Hover = light ? Color.FromRgb(0xE8, 0xE8, 0xE6) : Color.FromRgb(0x35, 0x35, 0x39),
        Rail = light ? Color.FromRgb(0xEC, 0xEC, 0xEA) : Color.FromRgb(0x20, 0x20, 0x23),
        RailStroke = light ? Color.FromArgb(0x28, 0x60, 0x60, 0x64) : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF),
        Divider = light ? Color.FromArgb(0x20, 0x50, 0x50, 0x54) : Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF),
        TextPrimary = light ? Color.FromRgb(0x25, 0x25, 0x28) : Color.FromRgb(0xF5, 0xF5, 0xF4),
        TextSecondary = light ? Color.FromRgb(0x56, 0x56, 0x5C) : Color.FromRgb(0xC7, 0xC7, 0xCB),
        TextTertiary = light ? Color.FromRgb(0x6D, 0x6D, 0x73) : Color.FromRgb(0xA4, 0xA4, 0xAD),
        InputOverride = light ? Color.FromRgb(0xFA, 0xFA, 0xF9) : Color.FromRgb(0x22, 0x22, 0x25),
        OverlayFill = light ? Color.FromArgb(0x0C, 0x20, 0x20, 0x24) : Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF),
        OverlayStroke = light ? Color.FromArgb(0x28, 0x60, 0x60, 0x64) : Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
    };

    /// <summary>冷白玻璃（浅色）：清透霜白、高明度卡片与清晰冰感轮廓。</summary>
    public static PanelPalette CreateGlass(Color accent) => Create(true, accent) with
    {
        IsGlass = true,
        Appearance = "WhiteGlass",
        Surface = Color.FromRgb(0xF5, 0xF8, 0xFD),
        SurfaceStroke = Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF),
        Raised = Color.FromRgb(0xFF, 0xFF, 0xFF),
        Hover = Color.FromRgb(0xEC, 0xF2, 0xFA),
        Rail = Color.FromRgb(0xEC, 0xF2, 0xFA),
        RailStroke = Color.FromArgb(0x2B, 0x7C, 0x91, 0xAF),
        Divider = Color.FromArgb(0x22, 0x7C, 0x91, 0xAF),
        TextPrimary = Color.FromRgb(0x18, 0x24, 0x36),
        TextSecondary = Color.FromRgb(0x47, 0x58, 0x70),
        TextTertiary = Color.FromRgb(0x5F, 0x71, 0x8A),
        InputOverride = Color.FromRgb(0xFA, 0xFC, 0xFF),
        Accent = accent,
        AccentBright = accent,
        AccentSoft = WithAlpha(accent, 0x20),
        AccentSofter = WithAlpha(accent, 0x12),
        OnAccent = ContrastText(accent),
        OverlayFill = Color.FromArgb(0x12, 0x6E, 0x86, 0xAA),
        OverlayStroke = Color.FromArgb(0x28, 0x7C, 0x91, 0xAF),
    };

    /// <summary>冷白玻璃（深色）：深邃冷夜底色配微霜高光描边，与雾蓝深色明显区分。</summary>
    private static PanelPalette CreateDarkGlass(Color accent) => Create(false, accent) with
    {
        IsGlass = true,
        Appearance = "WhiteGlass",
        Surface = Color.FromRgb(0x10, 0x16, 0x21),
        SurfaceStroke = Color.FromArgb(0x3C, 0xDC, 0xEA, 0xFF),
        Raised = Color.FromRgb(0x19, 0x22, 0x31),
        Hover = Color.FromRgb(0x25, 0x31, 0x45),
        Rail = Color.FromRgb(0x13, 0x1A, 0x26),
        RailStroke = Color.FromArgb(0x2E, 0xC0, 0xD4, 0xF0),
        Divider = Color.FromArgb(0x24, 0xC0, 0xD4, 0xF0),
        TextPrimary = Color.FromRgb(0xF5, 0xF8, 0xFD),
        TextSecondary = Color.FromRgb(0xC6, 0xD3, 0xE6),
        TextTertiary = Color.FromRgb(0x9C, 0xAD, 0xC7),
        InputOverride = Color.FromRgb(0x14, 0x1C, 0x29),
        OverlayFill = Color.FromArgb(0x10, 0xDC, 0xEA, 0xFF),
        OverlayStroke = Color.FromArgb(0x2E, 0xC0, 0xD4, 0xF0),
    };

    /// <summary>按明暗 + 强调色生成整套调色板（柔和雾蓝）。</summary>
    public static PanelPalette Create(bool light, Color accent)
    {
        if (light)
        {
            var accentDark = Darken(accent, 0.12);
            return new PanelPalette
            {
                IsLight = true,
                Surface = Color.FromRgb(0xE5, 0xEE, 0xF8),
                SurfaceStroke = Color.FromArgb(0x65, 0xFF, 0xFF, 0xFF),
                Raised = Color.FromRgb(0xF3, 0xF7, 0xFD),
                Hover = Color.FromRgb(0xDB, 0xE7, 0xF5),
                Rail = Color.FromRgb(0xDA, 0xE6, 0xF4),
                RailStroke = Color.FromArgb(0x28, 0x6F, 0x87, 0xA8),
                Divider = Color.FromArgb(0x26, 0x6F, 0x87, 0xA8),
                TextPrimary = Color.FromRgb(0x1B, 0x28, 0x3C),
                TextSecondary = Color.FromRgb(0x46, 0x59, 0x74),
                TextTertiary = Color.FromRgb(0x5C, 0x70, 0x8B),
                InputOverride = Color.FromRgb(0xEC, 0xF2, 0xFA),
                Accent = accentDark,
                AccentBright = accent,
                AccentSoft = WithAlpha(accent, 0x20),
                AccentSofter = WithAlpha(accent, 0x12),
                OverlayFill = Color.FromArgb(0x0D, 0x5C, 0x77, 0x9C),
                OverlayStroke = Color.FromArgb(0x28, 0x6F, 0x87, 0xA8),
                OnAccent = ContrastText(accentDark),
            };
        }

        return new PanelPalette
        {
            IsLight = false,
            Surface = Color.FromRgb(0x1B, 0x25, 0x36),
            SurfaceStroke = Color.FromArgb(0x2C, 0xC8, 0xD8, 0xEE),
            Raised = Color.FromRgb(0x26, 0x33, 0x48),
            Hover = Color.FromRgb(0x33, 0x43, 0x5C),
            Rail = Color.FromRgb(0x1E, 0x2A, 0x3D),
            RailStroke = Color.FromArgb(0x28, 0xA8, 0xBC, 0xD8),
            Divider = Color.FromArgb(0x24, 0xA8, 0xBC, 0xD8),
            TextPrimary = Color.FromRgb(0xF2, 0xF6, 0xFC),
            TextSecondary = Color.FromRgb(0xC8, 0xD3, 0xE3),
            TextTertiary = Color.FromRgb(0xA2, 0xB1, 0xC7),
            InputOverride = Color.FromRgb(0x20, 0x2C, 0x3F),
            Accent = accent,
            AccentBright = Lighten(accent, 0.18),
            AccentSoft = WithAlpha(accent, 0x24),
            AccentSofter = WithAlpha(accent, 0x14),
            OverlayFill = Color.FromArgb(0x0C, 0xD5, 0xE4, 0xFA),
            OverlayStroke = Color.FromArgb(0x26, 0xA8, 0xBC, 0xD8),
            OnAccent = ContrastText(accent),
        };
    }

    private static Color ContrastText(Color background)
    {
        static double Linear(byte value)
        {
            var channel = value / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
        var luminance = 0.2126 * Linear(background.R) + 0.7152 * Linear(background.G) + 0.0722 * Linear(background.B);
        return luminance > 0.179 ? Colors.Black : Colors.White;
    }

    private static Color WithAlpha(Color color, byte alpha)
        => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Lighten(Color color, double amount)
        => Color.FromRgb(
            (byte)Math.Min(255, color.R + (255 - color.R) * amount),
            (byte)Math.Min(255, color.G + (255 - color.G) * amount),
            (byte)Math.Min(255, color.B + (255 - color.B) * amount));

    private static Color Darken(Color color, double amount)
        => Color.FromRgb(
            (byte)(color.R * (1 - amount)),
            (byte)(color.G * (1 - amount)),
            (byte)(color.B * (1 - amount)));
}

/// <summary>
/// 跟随系统主题：明暗（AppsUseLightTheme）+ 系统强调色（DWM AccentColor）。
/// </summary>
internal static class SystemTheme
{
    /// <summary>Windows 默认强调色（读不到时兜底）。</summary>
    private static readonly Color FallbackAccent = Color.FromRgb(0x0D, 0x94, 0x88);

    public static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsLightApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 系统强调色。DWM\AccentColor 的字节序是 0xAABBGGRR；启用取色异常时退回 ColorizationColor。
    /// </summary>
    public static Color AccentColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int raw)
            {
                var value = unchecked((uint)raw);
                var r = (byte)(value & 0xFF);
                var g = (byte)((value >> 8) & 0xFF);
                var b = (byte)((value >> 16) & 0xFF);
                if (r + g + b > 24)
                {
                    return Color.FromRgb(r, g, b);
                }
            }

            if (key?.GetValue("ColorizationColor") is int rawColor)
            {
                var value = unchecked((uint)rawColor);
                var r = (byte)((value >> 16) & 0xFF);
                var g = (byte)((value >> 8) & 0xFF);
                var b = (byte)(value & 0xFF);
                if (r + g + b > 24)
                {
                    return Color.FromRgb(r, g, b);
                }
            }
        }
        catch
        {
            // 读取失败用兜底色
        }

        return FallbackAccent;
    }
}
