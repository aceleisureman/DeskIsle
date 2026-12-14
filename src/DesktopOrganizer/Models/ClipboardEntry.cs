using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Models;

internal enum ClipboardEntryKind
{
    Text,
    Image,
    Emoji,
    Files,
}

/// <summary>一条剪贴板历史记录：支持文本、图片（含表情包/透明 PNG/GIF）、纯 Emoji 与文件列表。</summary>
internal sealed class ClipboardEntry : INotifyPropertyChanged
{
    private bool _pinned;
    private DateTimeOffset _createdAt = DateTimeOffset.Now;
    private ImageSource? _thumbnail;
    private bool _thumbnailLoaded;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ClipboardEntryKind Kind { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? ImageFileName { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public List<string> FilePaths { get; set; } = new();
    public string ContentHash { get; set; } = string.Empty;
    public string SourceApp { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt
    {
        get => _createdAt;
        set
        {
            if (_createdAt == value) return;
            _createdAt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RelativeTimeText));
        }
    }

    public bool Pinned
    {
        get => _pinned;
        set
        {
            if (_pinned == value) return;
            _pinned = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    internal string? ImageFullPath { get; set; }

    [JsonIgnore]
    public bool IsText => Kind == ClipboardEntryKind.Text;

    [JsonIgnore]
    public bool IsImage => Kind == ClipboardEntryKind.Image;

    [JsonIgnore]
    public bool IsEmoji => Kind == ClipboardEntryKind.Emoji;

    [JsonIgnore]
    public bool IsFiles => Kind == ClipboardEntryKind.Files;

    [JsonIgnore]
    public bool HasSourceApp => !string.IsNullOrWhiteSpace(SourceApp);

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        ClipboardEntryKind.Image => IsAnimatedFormat ? "动图" : "图片",
        ClipboardEntryKind.Emoji => "表情",
        ClipboardEntryKind.Files => "文件",
        _ => "文本",
    };

    [JsonIgnore]
    public bool IsAnimatedFormat =>
        !string.IsNullOrEmpty(ImageFileName)
        && ImageFileName.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string PreviewText
    {
        get
        {
            if (Kind == ClipboardEntryKind.Files)
            {
                if (FilePaths.Count == 0) return string.Empty;
                var names = FilePaths.Take(3).Select(p =>
                {
                    var name = Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    return string.IsNullOrEmpty(name) ? p : name;
                });
                var joined = string.Join("、", names);
                return FilePaths.Count > 3 ? $"{joined} 等 {FilePaths.Count} 项" : joined;
            }

            if (string.IsNullOrEmpty(Text)) return string.Empty;
            if (Kind == ClipboardEntryKind.Emoji) return Text.Trim();

            var normalized = Text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            if (normalized.Length > 260) normalized = normalized[..260] + "…";
            return normalized;
        }
    }

    [JsonIgnore]
    public string SecondaryText
    {
        get
        {
            if (Kind == ClipboardEntryKind.Files && FilePaths.Count == 1)
                return FilePaths[0];
            if (Kind == ClipboardEntryKind.Image && FilePaths.Count == 1)
                return Path.GetFileName(FilePaths[0]);
            return string.Empty;
        }
    }

    [JsonIgnore]
    public string MetaSummary => Kind switch
    {
        ClipboardEntryKind.Image when ImageWidth > 0 && ImageHeight > 0 => $"{ImageWidth} × {ImageHeight}",
        ClipboardEntryKind.Image => "图片",
        ClipboardEntryKind.Emoji => $"{new StringInfo(Text.Trim()).LengthInTextElements} 个表情",
        ClipboardEntryKind.Files => $"{FilePaths.Count} 个项目",
        _ => $"{Text.Length} 字",
    };

    [JsonIgnore]
    public string RelativeTimeText
    {
        get
        {
            var diff = DateTimeOffset.Now - CreatedAt;
            if (diff.TotalSeconds < 45) return "刚刚";
            if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
            if (diff.TotalHours < 24 && CreatedAt.LocalDateTime.Date == DateTime.Today)
                return CreatedAt.LocalDateTime.ToString("HH:mm");
            if (CreatedAt.LocalDateTime.Date == DateTime.Today.AddDays(-1))
                return "昨天 " + CreatedAt.LocalDateTime.ToString("HH:mm");
            return CreatedAt.LocalDateTime.ToString("MM-dd HH:mm");
        }
    }

    [JsonIgnore]
    public ImageSource? Thumbnail
    {
        get
        {
            if (!_thumbnailLoaded && Kind == ClipboardEntryKind.Image && !string.IsNullOrEmpty(ImageFullPath))
            {
                _thumbnailLoaded = true;
                _thumbnail = LoadThumbnail(ImageFullPath);
            }
            return _thumbnail;
        }
        internal set
        {
            _thumbnail = value;
            _thumbnailLoaded = true;
            OnPropertyChanged();
        }
    }

    internal void RefreshRelativeTime() => OnPropertyChanged(nameof(RelativeTimeText));

    internal bool MatchesQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        if (!string.IsNullOrEmpty(Text) && Text.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(SourceApp) && SourceApp.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (KindLabel.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (FilePaths.Any(p => p.Contains(query, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    /// <summary>判定一段短文本是否仅由 Emoji / 表情符号及空白组成（最多 12 个字形）。</summary>
    internal static bool IsPureEmojiText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length > 48) return false;

        var elements = 0;
        var hasEmojiRune = false;
        var enumerator = StringInfo.GetTextElementEnumerator(trimmed);
        while (enumerator.MoveNext())
        {
            var cluster = enumerator.GetTextElement();
            if (string.IsNullOrWhiteSpace(cluster)) continue;
            elements++;
            if (elements > 12) return false;

            if (!IsEmojiCluster(cluster)) return false;
            hasEmojiRune = true;
        }
        return hasEmojiRune && elements > 0;
    }

    private static bool IsEmojiCluster(string cluster)
    {
        var hasVisualEmoji = false;
        foreach (var rune in cluster.EnumerateRunes())
        {
            var cp = rune.Value;
            // 连接符、变体选择符、肤色修饰符、组合键帽
            if (cp is 0x200D or 0xFE0E or 0xFE0F or 0x20E3 or (>= 0x1F3FB and <= 0x1F3FF) or (>= 0xE0020 and <= 0xE007F))
                continue;
            // 区域指示符（国旗）
            if (cp is >= 0x1F1E6 and <= 0x1F1FF)
            {
                hasVisualEmoji = true;
                continue;
            }
            // 主流 Emoji / 符号区块
            if (cp is (>= 0x1F300 and <= 0x1FAFF)
                or (>= 0x2600 and <= 0x27BF)
                or (>= 0x2300 and <= 0x23FF)
                or (>= 0x2B00 and <= 0x2BFF)
                or 0x00A9 or 0x00AE or 0x203C or 0x2049 or 0x2122 or 0x2139
                or (>= 0x2194 and <= 0x2199) or 0x21A9 or 0x21AA
                or 0x25AA or 0x25AB or 0x25B6 or 0x25C0 or (>= 0x25FB and <= 0x25FE)
                or 0x3030 or 0x303D or 0x3297 or 0x3299)
            {
                hasVisualEmoji = true;
                continue;
            }
            // 键帽数字（0-9, #, *）必须和 U+20E3 同簇
            if ((cp is (>= '0' and <= '9') or '#' or '*') && cluster.Contains('\u20E3'))
            {
                hasVisualEmoji = true;
                continue;
            }
            return false;
        }
        return hasVisualEmoji;
    }

    internal static BitmapSource? LoadThumbnail(string path, int decodePixelWidth = 360)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodePixelWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
