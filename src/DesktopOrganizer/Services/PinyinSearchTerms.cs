using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Services;

/// <summary>在后台建立名称的全拼和首字母索引；每次索引构建独占一个系统 ICU 转写器。</summary>
internal sealed class PinyinSearchTerms : IDisposable
{
    private const int CacheLimit = 4096;
    private const int MaxNameLength = 2048;
    private const int BufferOverflowError = 15;
    private static readonly char[] SyllableSeparators = { ' ', '\t', '\r', '\n', '\'', '’' };
    // 词组读音优先，避免按单字默认读音把“音乐”识别为 yinle 等。
    private static readonly (string Text, string Reading)[] PhraseReadings =
    {
        ("音乐", "yin yue"), ("乐器", "yue qi"), ("声乐", "sheng yue"),
        ("银行", "yin hang"), ("行业", "hang ye"), ("行情", "hang qing"),
        ("重庆", "chong qing"), ("重新", "chong xin"), ("重复", "chong fu"),
        ("重启", "chong qi"), ("重装", "chong zhuang"), ("会计", "kuai ji"),
    };
    private static int _unavailableLogged;
    private readonly Dictionary<string, string> _cache;
    private IntPtr _transliterator;
    private bool _initialized, _disposed;

    // 缓存由调用方保存，只在串行的后台索引构建或过滤中访问。
    internal PinyinSearchTerms(Dictionary<string, string> cache) => _cache = cache;

    internal string GetTerms(string name)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PinyinSearchTerms));
        if (name.Length == 0 || name.Length > MaxNameLength || !ContainsHan(name)) return name;
        if (_cache.TryGetValue(name, out var cached)) return cached;

        var full = new StringBuilder();
        var plain = new StringBuilder();
        var initials = new StringBuilder();
        var han = new StringBuilder();
        void FlushHan()
        {
            if (han.Length == 0) return;
            AppendHan(han.ToString(), full, plain, initials);
            han.Clear();
        }
        foreach (var rune in name.EnumerateRunes())
        {
            if (IsHan(rune)) han.Append(rune.ToString());
            else
            {
                FlushHan();
                // QQ音乐 → qqyinyue / qqyy；原有英文和数字仍完整保留。
                if (!Rune.IsLetterOrDigit(rune)) continue;
                var literal = Rune.ToLowerInvariant(rune).ToString();
                full.Append(literal);
                plain.Append(literal);
                initials.Append(literal);
            }
        }
        FlushHan();
        var terms = string.Join(" ", new[] { name, full.ToString(), plain.ToString(), initials.ToString() }
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        if (_cache.Count < CacheLimit) _cache[name] = terms;
        return terms;
    }

    private void AppendHan(string text, StringBuilder full, StringBuilder plain, StringBuilder initials)
    {
        var start = 0;
        for (var index = 0; index < text.Length;)
        {
            var length = 0;
            string? reading = null;
            foreach (var phrase in PhraseReadings)
            {
                if (!text.AsSpan(index).StartsWith(phrase.Text, StringComparison.Ordinal)) continue;
                length = phrase.Text.Length;
                reading = phrase.Reading;
                break;
            }
            if (reading is null) { index++; continue; }
            if (index > start) AppendConverted(text[start..index], full, plain, initials);
            AppendReading(reading, full, plain, initials);
            index += length;
            start = index;
        }
        if (start < text.Length) AppendConverted(text[start..], full, plain, initials);
    }

    private void AppendConverted(string text, StringBuilder full, StringBuilder plain, StringBuilder initials)
    {
        if (Transliterate(text) is { } reading) AppendReading(reading, full, plain, initials);
        else AppendFallback(text, full, plain, initials);
    }

    private static void AppendReading(string reading, StringBuilder full, StringBuilder plain, StringBuilder initials)
    {
        foreach (var syllable in reading.Split(SyllableSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            // 系统词典未收录的字保持边界，不把其两侧拼接成不存在的读音。
            if (ContainsHan(syllable))
            {
                AppendFallback(syllable, full, plain, initials);
                continue;
            }
            var normalized = new StringBuilder();
            foreach (var character in syllable.Normalize(NormalizationForm.FormD))
            {
                // 去声调；ü 同时生成 v/u 两种键盘输入形式，例如 lvse/luse。
                if (character == '\u0308' && normalized.Length > 0 && normalized[^1] == 'u')
                    normalized[^1] = 'v';
                else if (char.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark
                    && char.IsAsciiLetter(character)) normalized.Append(char.ToLowerInvariant(character));
            }
            if (normalized.Length == 0) continue;
            var value = normalized.ToString();
            full.Append(value);
            plain.Append(value.Replace('v', 'u'));
            initials.Append(value[0]);
        }
    }

    private static void AppendFallback(string text, StringBuilder full, StringBuilder plain, StringBuilder initials)
    {
        full.Append(text);
        plain.Append(text);
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.ToString();
            var initial = NameIndex.GetKey(value);
            initials.Append(initial == "#" ? value : initial);
        }
    }

    private string? Transliterate(string text)
    {
        if (!EnsureTransliterator()) return null;
        var capacity = text.Length * 8 + 32;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var buffer = new char[capacity];
            text.CopyTo(0, buffer, 0, text.Length);
            var length = text.Length;
            var limit = length;
            var status = 0;
            NativeMethods.Transliterate(_transliterator, buffer, ref length, capacity, 0, ref limit, ref status);
            // ICU 负值是警告，正值才是错误；截断结果不能进入搜索索引。
            if (status <= 0 && length >= 0 && length <= capacity) return new string(buffer, 0, length);
            if (status != BufferOverflowError || length > MaxNameLength * 32) break;
            capacity = Math.Max(capacity * 2, length + 1);
        }
        return null;
    }

    private bool EnsureTransliterator()
    {
        if (_initialized) return _transliterator != IntPtr.Zero;
        _initialized = true;
        try
        {
            const string id = "Han-Latin";
            var status = 0;
            _transliterator = NativeMethods.Open(id, id.Length, 0, IntPtr.Zero, 0, IntPtr.Zero, ref status);
            if (status <= 0 && _transliterator != IntPtr.Zero) return true;
            if (_transliterator != IntPtr.Zero) NativeMethods.Close(_transliterator);
            _transliterator = IntPtr.Zero;
            LogUnavailable($"ICU status={status}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            LogUnavailable(ex.GetType().Name);
        }
        return false;
    }

    private static void LogUnavailable(string reason)
    {
        if (Interlocked.Exchange(ref _unavailableLogged, 1) == 0)
            App.Log($"pinyin: system transliterator unavailable; retaining literal/initial search ({reason})");
    }

    private static bool ContainsHan(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (IsHan(rune)) return true;
        return false;
    }

    private static bool IsHan(Rune rune) => rune.Value is 0x3007
        or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF
        or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_transliterator != IntPtr.Zero) NativeMethods.Close(_transliterator);
        _transliterator = IntPtr.Zero;
    }

    private static class NativeMethods
    {
        // 签名对应 Windows SDK icu.h；只从系统目录加载，UTF-16 缓冲区按字符计数。
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("icu.dll", EntryPoint = "utrans_openU", ExactSpelling = true,
            CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Open(string id, int idLength, int direction, IntPtr rules,
            int rulesLength, IntPtr parseError, ref int status);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("icu.dll", EntryPoint = "utrans_transUChars", ExactSpelling = true,
            CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Transliterate(IntPtr transliterator,
            [In, Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 3)] char[] text,
            ref int length, int capacity, int start, ref int limit, ref int status);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("icu.dll", EntryPoint = "utrans_close", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Close(IntPtr transliterator);
    }
}
