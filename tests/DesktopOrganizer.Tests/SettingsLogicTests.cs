using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public class SettingsLogicTests
{
    [Theory]
    [InlineData("Ctrl+Alt+S")]
    [InlineData("Ctrl+S")]
    [InlineData("Alt+F4")]
    [InlineData("Shift+F5")]
    [InlineData("Win+Space")]
    [InlineData("Ctrl+Alt+Shift+Delete")]
    public void Parse_ValidCombo_Succeeds(string text)
    {
        Assert.True(HotKeyCombo.TryParse(text, out var combo));
        Assert.NotNull(combo);
    }

    [Fact]
    public void Parse_CtrlAltS_HasExpectedModifiersAndKey()
    {
        Assert.True(HotKeyCombo.TryParse("Ctrl+Alt+S", out var combo));
        Assert.NotNull(combo);
        Assert.Equal(HotKeyModifiers.Control | HotKeyModifiers.Alt, combo!.Modifiers);
        Assert.Equal((int)'S', combo.VirtualKey);
    }

    [Fact]
    public void Format_NormalizesCaseAndOrder()
    {
        Assert.True(HotKeyCombo.TryParse("ctrl+alt+s", out var combo));
        Assert.NotNull(combo);
        Assert.Equal("Ctrl+Alt+S", combo!.Format());
    }

    [Fact]
    public void Parse_ShiftF5_MapsToVirtualKey()
    {
        Assert.True(HotKeyCombo.TryParse("Shift+F5", out var combo));
        Assert.Equal(0x70 + 4, combo!.VirtualKey); // VK_F5
    }

    [Theory]
    [InlineData("S")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+?")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+Alt")]
    [InlineData("")]
    [InlineData(null)]
    public void Parse_Invalid_ReturnsFalse(string? text)
    {
        Assert.False(HotKeyCombo.TryParse(text, out var combo));
        Assert.Null(combo);
    }

    [Theory]
    [InlineData("#0D9488", "#0D9488")]
    [InlineData("0d9488", "#0D9488")]
    [InlineData("#abcdef", "#ABCDEF")]
    public void TryNormalize_ValidHex_Normalizes(string input, string expected)
    {
        Assert.True(ThemePalette.TryNormalize(input, out var norm));
        Assert.Equal(expected, norm);
    }

    [Theory]
    [InlineData("#GGHHII")]
    [InlineData("#12345")]
    [InlineData("1234567")]
    [InlineData("")]
    [InlineData(null)]
    public void TryNormalize_Invalid_ReturnsFalse(string? input)
    {
        Assert.False(ThemePalette.TryNormalize(input, out _));
    }

    [Fact]
    public void IsKnown_MatchesPresetOnly()
    {
        Assert.True(ThemePalette.IsKnown("#0D9488"));
        Assert.True(ThemePalette.IsKnown("0d9488"));
        Assert.False(ThemePalette.IsKnown("#123456"));
    }

    [Fact]
    public void Darken_WhiteByHalf_IsMidGray()
    {
        Assert.Equal("#7F7F7F", ThemePalette.Darken("#FFFFFF", 0.5));
    }
}
