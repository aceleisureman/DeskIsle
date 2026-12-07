namespace DesktopOrganizer.Core;

/// <summary>预设主题色选项。</summary>
public sealed class ThemeColorOption
{
    public string Name { get; }
    public string Hex { get; }

    public ThemeColorOption(string name, string hex)
    {
        Name = name;
        Hex = hex;
    }
}

/// <summary>预设主题色板与 hex 工具（纯逻辑，便于测试）。</summary>
public static class ThemePalette
{
    public static IReadOnlyList<ThemeColorOption> Options { get; } = new List<ThemeColorOption>
    {
        new("白色", "#FFFFFF"),
        new("深青", "#0D9488"),
        new("橙", "#EA580C"),
        new("蓝", "#2563EB"),
        new("紫", "#7C3AED"),
        new("绿", "#16A34A"),
        new("红", "#DC2626"),
    };

    /// <summary>校验并规范化 hex（支持 "#RRGGBB"，容忍小写），返回大写形式。</summary>
    public static bool TryNormalize(string? hex, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        var trimmed = hex.Trim().TrimStart('#');
        if (trimmed.Length != 6) return false;
        foreach (var c in trimmed)
            if (!Uri.IsHexDigit(c)) return false;

        normalized = "#" + trimmed.ToUpperInvariant();
        return true;
    }

    public static bool IsKnown(string? hex)
        => TryNormalize(hex, out var norm) && Options.Any(o => string.Equals(o.Hex, norm, StringComparison.OrdinalIgnoreCase));

    /// <summary>把 "#RRGGBB" 变暗 factor（0..1），返回新 hex。用于从强调色衍生深色背景。</summary>
    public static string Darken(string hex, double factor)
    {
        if (!TryNormalize(hex, out var norm)) return hex;
        var r = Convert.ToInt32(norm.Substring(1, 2), 16);
        var g = Convert.ToInt32(norm.Substring(3, 2), 16);
        var b = Convert.ToInt32(norm.Substring(5, 2), 16);
        var k = Math.Clamp(1.0 - factor, 0, 1);
        return $"#{((int)(r * k)):X2}{((int)(g * k)):X2}{((int)(b * k)):X2}";
    }
}
