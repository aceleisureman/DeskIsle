using System.Buffers.Binary;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public class UserAssistRecordTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(uint.MaxValue)]
    public void ValidTimestampIsRetainedEvenWhenCountWasReset(uint count)
    {
        var lastUsed = Now.AddHours(-2);
        var data = MakeRecord(count, lastUsed.ToFileTimeUtc());
        Assert.True(UserAssistRecord.TryParse(5, data, Now, out var record));
        Assert.Equal((long)count, record!.Count);
        Assert.Equal(lastUsed, record.LastUsedUtc);
        Assert.Equal(DateTimeKind.Utc, record.LastUsedUtc.Kind);
    }

    [Theory]
    [InlineData(3, 72)]
    [InlineData(6, 72)]
    [InlineData(5, 16)]
    [InlineData(5, 71)]
    [InlineData(5, 73)]
    public void UnknownLayoutsAreSkipped(int version, int size)
    {
        Assert.False(UserAssistRecord.TryParse(version, new byte[size], Now, out _));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    public void MissingOrOutOfRangeTimestampsAreSkipped(long fileTime)
    {
        Assert.False(UserAssistRecord.TryParse(5, MakeRecord(10, fileTime), Now, out _));
    }

    [Fact]
    public void ImplausibleFutureTimestampIsSkipped()
    {
        Assert.False(UserAssistRecord.TryParse(5, MakeRecord(10, Now.AddDays(2).ToFileTimeUtc()), Now, out _));
    }

    [Fact]
    public void FocusCountersDoNotBecomeLaunchCounts()
    {
        var data = MakeRecord(3, Now.ToFileTimeUtc());
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 99999);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), uint.MaxValue);
        Assert.True(UserAssistRecord.TryParse(5, data, Now, out var record));
        Assert.Equal(3, record!.Count);
    }

    private static byte[] MakeRecord(uint count, long fileTime)
    {
        var data = new byte[72];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), count);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(60, 8), fileTime);
        return data;
    }
}
