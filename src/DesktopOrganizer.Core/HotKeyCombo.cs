namespace DesktopOrganizer.Core;

/// <summary>全局热键修饰键。枚举值对齐 Win32 MOD_* 常量。</summary>
[Flags]
public enum HotKeyModifiers
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Windows = 0x0008,
}

/// <summary>
/// 全局热键组合。与 Win32/WPF 解耦，便于单元测试；
/// VirtualKey 为 Win32 虚拟键码，注册时直接使用。
/// </summary>
public sealed class HotKeyCombo
{
    public HotKeyModifiers Modifiers { get; }
    public int VirtualKey { get; }

    public HotKeyCombo(HotKeyModifiers modifiers, int virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    private static readonly Dictionary<string, int> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20,
        ["Enter"] = 0x0D,
        ["Tab"] = 0x09,
        ["Esc"] = 0x1B,
        ["Back"] = 0x08,
        ["Delete"] = 0x2E,
        ["Home"] = 0x24,
        ["End"] = 0x23,
        ["PageUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["Insert"] = 0x2D,
        ["Up"] = 0x26,
        ["Down"] = 0x28,
        ["Left"] = 0x25,
        ["Right"] = 0x27,
    };

    /// <summary>解析 "Ctrl+Alt+S" 形式文本。至少需要一个修饰键 + 一个主键。</summary>
    public static bool TryParse(string? text, out HotKeyCombo? combo)
    {
        combo = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;

        var mods = HotKeyModifiers.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= HotKeyModifiers.Control;
                    break;
                case "alt":
                    mods |= HotKeyModifiers.Alt;
                    break;
                case "shift":
                    mods |= HotKeyModifiers.Shift;
                    break;
                case "win":
                case "windows":
                    mods |= HotKeyModifiers.Windows;
                    break;
                default:
                    return false;
            }
        }

        var vk = ParseKey(parts[^1]);
        if (vk < 0 || mods == HotKeyModifiers.None) return false;

        combo = new HotKeyCombo(mods, vk);
        return true;
    }

    private static int ParseKey(string text)
    {
        if (NamedKeys.TryGetValue(text, out var named)) return named;
        if (text.Length == 1)
        {
            var c = char.ToUpperInvariant(text[0]);
            if (c is >= 'A' and <= 'Z') return c; // VK_A..Z 与 ASCII 一致
            if (c is >= '0' and <= '9') return c; // VK_0..9 与 ASCII 一致
        }

        if (text.StartsWith("F", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text.AsSpan(1), out var f)
            && f is >= 1 and <= 24)
        {
            return 0x70 + f - 1; // VK_F1 = 0x70
        }

        return -1;
    }

    public string Format()
    {
        var sb = new System.Text.StringBuilder();
        if (Modifiers.HasFlag(HotKeyModifiers.Control)) sb.Append("Ctrl+");
        if (Modifiers.HasFlag(HotKeyModifiers.Alt)) sb.Append("Alt+");
        if (Modifiers.HasFlag(HotKeyModifiers.Shift)) sb.Append("Shift+");
        if (Modifiers.HasFlag(HotKeyModifiers.Windows)) sb.Append("Win+");
        sb.Append(FormatKey(VirtualKey));
        return sb.ToString();
    }

    private static string FormatKey(int vk)
    {
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x70 + 1);
        foreach (var kv in NamedKeys)
            if (kv.Value == vk) return kv.Key;
        return "Key" + vk;
    }

    public override string ToString() => Format();
}
