using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public class NameIndexTests
{
    [Theory]
    [InlineData("文件", "W")]
    [InlineData("中文", "Z")]
    [InlineData("安装", "A")]
    [InlineData("一号目录", "Y")]
    [InlineData("  文档", "W")]
    [InlineData("application", "A")]
    [InlineData("Zebra", "Z")]
    public void GetKey_UsesPinyinOrLatinInitial(string name, string expected)
    {
        Assert.Equal(expected, NameIndex.GetKey(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("123")]
    [InlineData("龘")]
    [InlineData("😀")]
    public void GetKey_UnknownCharactersUseFallback(string? name)
    {
        Assert.Equal("#", NameIndex.GetKey(name));
    }
}
