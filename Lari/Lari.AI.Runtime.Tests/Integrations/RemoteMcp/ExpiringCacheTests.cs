using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

public sealed class ExpiringCacheTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AnEntryIsServedUntilItExpires()
    {
        var cache = new ExpiringCache<string>(10);
        cache.Set("a", "one", Start.AddMinutes(1), Start);

        Assert.True(cache.TryGet("a", Start.AddSeconds(30), out var value));
        Assert.Equal("one", value);
        Assert.False(cache.TryGet("a", Start.AddMinutes(2), out _));
    }

    [Fact]
    public void ExpiredEntriesAreRemovedWhenTheCacheIsFull()
    {
        var cache = new ExpiringCache<int>(3);
        for (var i = 0; i < 3; i++)
        {
            cache.Set($"old-{i}", i, Start.AddMinutes(1), Start);
        }

        cache.Set("new", 9, Start.AddMinutes(10), Start.AddMinutes(5));

        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet("new", Start.AddMinutes(5), out _));
    }

    [Fact]
    public void ExpiredEntriesAreRemovedByALaterWriteEvenWithRoomLeft()
    {
        var cache = new ExpiringCache<int>(100);
        cache.Set("old", 1, Start.AddMinutes(1), Start);

        cache.Set("new", 2, Start.AddMinutes(10), Start.AddMinutes(5));

        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void ADistinctKeyStreamNeverGrowsTheCachePastItsLimit()
    {
        var cache = new ExpiringCache<int>(100);
        for (var i = 0; i < 10_000; i++)
        {
            cache.Set($"key-{i}", i, Start.AddHours(1).AddSeconds(i), Start);
        }

        Assert.True(cache.Count <= 100);
        Assert.True(cache.TryGet("key-9999", Start, out _));
    }
}
