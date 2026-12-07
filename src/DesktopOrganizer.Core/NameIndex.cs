using System.Globalization;
using System.Text;

namespace DesktopOrganizer.Core;

/// <summary>共享的名称分组规则。GB2312 一级汉字按拼音排列，其余汉字归入 #。</summary>
public static class NameIndex
{
    private static readonly Encoding ChineseEncoding = CreateEncoding();
    private static readonly int[] InitialBoundaries =
    {
        -20319, -20284, -19776, -19219, -18711, -18527, -18240, -17923,
        -17418, -16475, -16213, -15641, -15165, -14922, -14914, -14630,
        -14149, -14090, -13318, -12838, -12556, -11847, -11055
    };
    private const string Initials = "ABCDEFGHJKLMNOPQRSTWXYZ";

    public static StringComparer NameComparer { get; } =
        StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);

    private static Encoding CreateEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    public static string GetKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "#";
        var first = name.TrimStart()[0];
        if (first is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
            return char.ToUpperInvariant(first).ToString();
        if (first < '一' || first > '鿿') return "#";

        try
        {
            var bytes = ChineseEncoding.GetBytes(first.ToString());
            if (bytes.Length != 2) return "#";
            if (bytes[1] < 0xA1 || bytes[1] > 0xFE) return "#";
            var code = bytes[0] * 256 + bytes[1] - 65536;
            // 二级汉字及 GBK 扩展区不按拼音排列，不对它们猜测首字母。
            if (code < -20319 || code > -10247) return "#";
            for (var i = InitialBoundaries.Length - 1; i >= 0; i--)
                if (code >= InitialBoundaries[i]) return Initials[i].ToString();
        }
        catch (EncoderFallbackException) { }

        return "#";
    }
}
