using Lari.AI.Channels.Application;
using Xunit;

namespace Lari.AI.Channels.Tests;

public sealed class ChannelRateLimiterSentAtTests
{
    [Fact]
    public void ABurstProcessedSlowly_IsToldToWaitOnce()
    {
        var limiter = new ChannelRateLimiter();
        var sent = DateTimeOffset.UtcNow.AddMinutes(-10);

        var decisions = Enumerable.Range(0, 50)
            .Select(index => limiter.Register("t|l", $"m{index}", 20, 300, sent.AddMilliseconds(index)))
            .ToList();

        Assert.Equal(20, decisions.Count(decision => decision == ChannelRateDecision.Allowed));
        Assert.Equal(1, decisions.Count(decision => decision == ChannelRateDecision.FirstRefused));
        Assert.Equal(29, decisions.Count(decision => decision == ChannelRateDecision.Refused));
    }
}
