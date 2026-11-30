using System.Text.RegularExpressions;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Distribution.Redis.Monitoring;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Identity;

/// <summary>The parts of the Redis access cache backend that need no Redis: keys, announcements, the failure behaviour and the scripts' shape.</summary>
public sealed class RedisAccessCacheBackendTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Pressure(bool above) : IRedisMemoryPressure
    {
        public bool IsAboveHighWatermark => above;
    }

    [Fact]
    public void AllKeysOfATenantShareOneHashTagAndNeverCarryAnEmailOrAName()
    {
        var epoch = RedisAccessCacheBackend.EpochKey("Tenant-1");
        var value = RedisAccessCacheBackend.ValueKey("Tenant-1", "0b9f3c62-1a6e-4a41-8e0c-6f6e2c3a9a10");

        Assert.Equal("lari:acp:{tenant-1}:epoch", epoch);
        Assert.Equal("lari:acp:{tenant-1}:acc:0b9f3c62-1a6e-4a41-8e0c-6f6e2c3a9a10", value);
        Assert.Equal("tenant-1", Regex.Match(epoch, @"\{(.*?)\}").Groups[1].Value);
        Assert.Equal(Regex.Match(epoch, @"\{(.*?)\}").Value, Regex.Match(value, @"\{(.*?)\}").Value);
    }

    [Theory]
    [InlineData("a{b}:c", "a%7Bb%7D%3Ac")]
    [InlineData("Ação", "a%C3%A7%C3%A3o")]
    [InlineData("t 1", "t%201")]
    public void ATenantCharacterOutsideTheSafeSetIsPercentEncodedSoTheBracesAlwaysDelimitIt(string tenant, string encoded)
    {
        Assert.Equal(encoded, RedisAccessCacheBackend.EncodeSegment(tenant, lower: true));
        Assert.Equal(tenant.ToLowerInvariant(), RedisAccessCacheBackend.DecodeSegment(encoded));
        Assert.Contains("{" + encoded + "}", RedisAccessCacheBackend.EpochKey(tenant));
    }

    [Fact]
    public void AUserIdKeepsItsCase()
        => Assert.EndsWith(":acc:AbC-1", RedisAccessCacheBackend.ValueKey("t", "AbC-1"));

    [Fact]
    public void AnAnnouncementCarriesTheTenantAndTheEpochAndAnythingUnreadableMeansEverything()
    {
        Assert.Equal(new AccessInvalidationNotice("tenant-1", 42), RedisAccessInvalidationSubscriber.ParseMessage("tenant-1:42"));
        Assert.Equal(new AccessInvalidationNotice("a:b", 7), RedisAccessInvalidationSubscriber.ParseMessage("a%3Ab:7"));
        Assert.Null(RedisAccessInvalidationSubscriber.ParseMessage("garbage").TenantId);
        Assert.Null(RedisAccessInvalidationSubscriber.ParseMessage(":5").TenantId);
        Assert.Null(RedisAccessInvalidationSubscriber.ParseMessage("t:-1").TenantId);
        Assert.Null(RedisAccessInvalidationSubscriber.ParseMessage(null).TenantId);
    }

    [Fact]
    public async Task UnderMemoryPressureAWriteIsSkippedWithoutTouchingRedis()
    {
        var backend = new RedisAccessCacheBackend(
            () => throw new InvalidOperationException("must not connect"), new AccessCacheOptions(), new Pressure(true));

        var outcome = await backend.WriteAsync("t", "u", 1, "value", Ct);

        Assert.Equal(AccessCacheWriteOutcome.Skipped, outcome);
    }

    [Fact]
    public async Task ARedisThatCannotBeReachedFailsTheCallInsteadOfAnsweringSomething()
    {
        var backend = new RedisAccessCacheBackend(() => throw new RedisException("down"), new AccessCacheOptions());

        await Assert.ThrowsAsync<RedisException>(async () => await backend.ReadAsync("t", "u", Ct));
        await Assert.ThrowsAsync<RedisException>(async () => await backend.WriteAsync("t", "u", 1, "v", Ct));
        await Assert.ThrowsAsync<RedisException>(async () => await backend.BumpAsync("t", Ct));
        Assert.False(backend.IsInvalidationFeedHealthy);
    }

    [Fact]
    public async Task TheSubscriberSurvivesARedisThatIsDownAndKeepsTheFeedUnhealthy()
    {
        var calls = 0;
        var backend = new RedisAccessCacheBackend(
            () =>
            {
                Interlocked.Increment(ref calls);
                throw new RedisException("down");
            },
            new AccessCacheOptions());
        using var subscriber = new RedisAccessInvalidationSubscriber(backend);

        await subscriber.StartAsync(Ct);
        await Task.Delay(300, Ct);
        await subscriber.StopAsync(Ct);

        Assert.True(Volatile.Read(ref calls) >= 1);
        Assert.False(backend.IsInvalidationFeedHealthy);
    }

    [Fact]
    public void TheScriptsAreWellFormedAndTheWriteIsGuardedByTheEpoch()
    {
        foreach (var script in new[] { RedisAccessCacheBackend.ReadScript, RedisAccessCacheBackend.WriteScript, RedisAccessCacheBackend.BumpScript })
        {
            Assert.DoesNotMatch(new Regex(@"\bend[A-Za-z_]"), script);
            Assert.Equal(Count(script, @"\b(if|for|while|function)\b"), Count(script, @"\bend\b"));
        }

        Assert.Contains("redis.call('GET', KEYS[1]) == ARGV[1]", RedisAccessCacheBackend.WriteScript);
        Assert.Contains("redis.call('TIME')", RedisAccessCacheBackend.BumpScript);
        Assert.Contains("redis.call('TIME')", RedisAccessCacheBackend.ReadScript);
        Assert.Contains("PUBLISH", RedisAccessCacheBackend.BumpScript);

        static int Count(string text, string pattern) => Regex.Matches(text, pattern).Count;
    }
}
