using System.Buffers.Binary;

namespace DesktopOrganizer.Core;

/// <summary>Windows 7 及以后常见的 UserAssist v5 记录；次数和最后运行时间分别解释。</summary>
public sealed record UserAssistRecord(long Count, DateTime LastUsedUtc)
{
    public static bool TryParse(int version, ReadOnlySpan<byte> data, DateTime utcNow,
        out UserAssistRecord? record)
    {
        record = null;
        if (version != 5 || data.Length != 72) return false;
        var fileTime = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(60, 8));
        if (fileTime <= 0) return false;
        DateTime lastUsed;
        try { lastUsed = DateTime.FromFileTimeUtc(fileTime); }
        catch (ArgumentOutOfRangeException) { return false; }
        if (lastUsed > utcNow.AddDays(1)) return false;

        // Windows 可能清零次数而保留有效的最后运行时间，不能因此丢掉最近使用记录。
        record = new UserAssistRecord(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4)), lastUsed);
        return true;
    }
}
