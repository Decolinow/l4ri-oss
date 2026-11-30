using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Pipeline;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

public sealed class ToolCallLimiterTests
{
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static ToolDescriptor Tool(string name = "partner_api", int? concurrency = null, int? perMinute = null)
        => new(name, "d", []) { MaxConcurrency = concurrency, MaxCallsPerMinute = perMinute };

    [Fact]
    public void NoLimits_AlwaysEnters()
    {
        var limiter = new ToolCallLimiter();

        Assert.True(limiter.TryEnter("t", Tool(), out var lease, out var reason));
        Assert.Null(lease);
        Assert.Null(reason);
    }

    [Fact]
    public void MaxConcurrency_RefusesWhileTheFirstCallRuns_AndAdmitsAfterItEnds()
    {
        var limiter = new ToolCallLimiter();
        var tool = Tool(concurrency: 1);
        Assert.True(limiter.TryEnter("t", tool, out var first, out _));

        Assert.False(limiter.TryEnter("t", tool, out _, out var reason));
        Assert.Equal("concurrency", reason);

        first!.Dispose();
        Assert.True(limiter.TryEnter("t", tool, out _, out _));
    }

    [Fact]
    public void RateLimit_ThirdCallInTheWindowIsRefused_AndTheWindowSlides()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var limiter = new ToolCallLimiter(clock);
        var tool = Tool(perMinute: 2);

        Assert.True(limiter.TryEnter("t", tool, out var a, out _));
        a!.Dispose();
        Assert.True(limiter.TryEnter("t", tool, out var b, out _));
        b!.Dispose();
        Assert.False(limiter.TryEnter("t", tool, out _, out var reason));
        Assert.Equal("rate", reason);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.TryEnter("t", tool, out _, out _));
    }

    [Fact]
    public void LimitsAreScopedByTenant()
    {
        var limiter = new ToolCallLimiter();
        var tool = Tool(concurrency: 1);
        Assert.True(limiter.TryEnter("tenant-a", tool, out _, out _));

        Assert.True(limiter.TryEnter("tenant-b", tool, out _, out _));
    }

    [Fact]
    public void LimitsAreScopedByTool()
    {
        var limiter = new ToolCallLimiter();
        Assert.True(limiter.TryEnter("t", Tool("one", concurrency: 1), out _, out _));

        Assert.True(limiter.TryEnter("t", Tool("two", concurrency: 1), out _, out _));
    }

    [Fact]
    public void ReleasingALeaseTwice_FreesOnlyOneSlot()
    {
        var limiter = new ToolCallLimiter();
        var tool = Tool(concurrency: 2);
        limiter.TryEnter("t", tool, out var first, out _);
        limiter.TryEnter("t", tool, out _, out _);

        first!.Dispose();
        first.Dispose();

        Assert.True(limiter.TryEnter("t", tool, out _, out _));
        Assert.False(limiter.TryEnter("t", tool, out _, out _));
    }
}
