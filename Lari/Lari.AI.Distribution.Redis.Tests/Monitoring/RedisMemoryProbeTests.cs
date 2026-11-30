using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.Runs;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Monitoring;

public sealed class RedisMemoryProbeTests
{
    private const string Info = "# Memory\r\nused_memory:268435456\r\nused_memory_human:256.00M\r\nmaxmemory:536870912\r\nmaxmemory_human:512.00M\r\n";

    [Fact]
    public void TheInfoText_GivesUsedMaxAndTheRatio()
    {
        var snapshot = RedisMemorySnapshot.FromInfo(Info, feedLag: 7, feedPending: 2);

        Assert.True(snapshot.Up);
        Assert.Equal(268_435_456, snapshot.UsedBytes);
        Assert.Equal(536_870_912, snapshot.MaxBytes);
        Assert.Equal(0.5, snapshot.UsedRatio, 3);
        Assert.Equal(7, snapshot.FeedLag);
        Assert.Equal(2, snapshot.FeedPending);
    }

    [Fact]
    public void MaxMemoryZero_GivesARatioOfZero()
    {
        var snapshot = RedisMemorySnapshot.FromInfo("used_memory:1000\r\nmaxmemory:0\r\n");

        Assert.Equal(1000, snapshot.UsedBytes);
        Assert.Equal(0, snapshot.MaxBytes);
        Assert.Equal(0, snapshot.UsedRatio);
    }

    [Fact]
    public async Task APoll_PublishesTheReadingAndAFailingCallMarksRedisDown()
    {
        var fail = false;
        var probe = new RedisMemoryProbe(
            _ => fail ? throw new RedisConnectionExceptionStandIn() : Task.FromResult(RedisMemorySnapshot.FromInfo(Info)),
            new RedisEventBusOptions());

        await probe.PollAsync(TestContext.Current.CancellationToken);
        Assert.True(probe.Snapshot.Up);

        fail = true;
        await probe.PollAsync(TestContext.Current.CancellationToken);

        Assert.False(probe.Snapshot.Up);
        Assert.Equal(0, probe.Snapshot.UsedBytes);
    }

    [Fact]
    public async Task HasPolled_IsFalseBeforeTheFirstReading_AndTrueAfterAFailedOneToo()
    {
        var probe = new RedisMemoryProbe(_ => throw new RedisConnectionExceptionStandIn(), new RedisEventBusOptions());

        Assert.False(probe.HasPolled);

        await probe.PollAsync(TestContext.Current.CancellationToken);

        Assert.True(probe.HasPolled);
        Assert.False(probe.Snapshot.Up);
    }

    [Theory]
    [InlineData(0.84, false)]
    [InlineData(0.85, true)]
    [InlineData(0.99, true)]
    public async Task TheWatermarkIsReachedAtTheConfiguredPercent(double ratio, bool above)
    {
        var probe = new RedisMemoryProbe(
            _ => Task.FromResult(new RedisMemorySnapshot(true, (long)(ratio * 1000), 1000, ratio, 0, 0)),
            new RedisEventBusOptions { HighWatermarkPercent = 85 });

        await probe.PollAsync(TestContext.Current.CancellationToken);

        Assert.Equal(above, probe.IsAboveHighWatermark);
    }

    [Fact]
    public async Task WithoutALimitTheBusNeverSheds()
    {
        var probe = new RedisMemoryProbe(
            _ => Task.FromResult(RedisMemorySnapshot.FromInfo("used_memory:999999999\r\nmaxmemory:0\r\n")),
            new RedisEventBusOptions());

        await probe.PollAsync(TestContext.Current.CancellationToken);

        Assert.False(probe.IsAboveHighWatermark);
    }

    private sealed class RedisConnectionExceptionStandIn() : RedisException("down");
}

public sealed class RedisMemoryHealthCheckTests
{
    private static RedisMemorySnapshot At(double ratio) => new(true, (long)(ratio * 1000), 1000, ratio, 0, 0);

    [Theory]
    [InlineData(0.79, RedisMemoryLevel.Healthy)]
    [InlineData(0.80, RedisMemoryLevel.Degraded)]
    [InlineData(0.94, RedisMemoryLevel.Degraded)]
    [InlineData(0.95, RedisMemoryLevel.Unhealthy)]
    [InlineData(1.00, RedisMemoryLevel.Unhealthy)]
    public void TheDefaultsAre80AndAbove95(double ratio, RedisMemoryLevel expected)
    {
        var (level, description) = RedisMemoryAssessment.Evaluate(At(ratio), new RedisMemoryHealthOptions());

        Assert.Equal(expected, level);
        Assert.Contains("percent", description, StringComparison.Ordinal);
    }

    [Fact]
    public void RedisThatDoesNotAnswerIsUnhealthy()
    {
        Assert.Equal(RedisMemoryLevel.Unhealthy, RedisMemoryAssessment.Evaluate(RedisMemorySnapshot.Unknown, new RedisMemoryHealthOptions()).Level);
    }

    [Fact]
    public void WithoutAMaxMemoryThereIsNoRatioToJudge()
    {
        var snapshot = new RedisMemorySnapshot(true, 5_000_000_000, 0, 0, 0, 0);

        Assert.Equal(RedisMemoryLevel.Healthy, RedisMemoryAssessment.Evaluate(snapshot, new RedisMemoryHealthOptions()).Level);
    }

    [Fact]
    public void TheThresholdsAreConfigurable()
    {
        var options = new RedisMemoryHealthOptions { WarnPercent = 50, CriticalPercent = 60 };

        Assert.Equal(RedisMemoryLevel.Degraded, RedisMemoryAssessment.Evaluate(At(0.55), options).Level);
        Assert.Equal(RedisMemoryLevel.Unhealthy, RedisMemoryAssessment.Evaluate(At(0.60), options).Level);
    }
}
