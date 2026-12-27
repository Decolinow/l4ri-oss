using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Limits;
using Lari.AI.Core.Tools.Ports;
using Xunit;

namespace Lari.AI.Core.Tests.Tools;

public sealed class InMemoryToolCallLimiterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static ToolDescriptor Tool(string name = "partner_api", int? concurrency = null, int? perMinute = null)
        => new(name, "d", []) { MaxConcurrency = concurrency, MaxCallsPerMinute = perMinute };

    [Fact]
    public async Task NoLimits_AlwaysEnters()
    {
        var limiter = new InMemoryToolCallLimiter();

        var permit = await limiter.TryEnterAsync("t", Tool(), Ct);

        Assert.True(permit.IsGranted);
        Assert.Null(permit.Reason);
    }

    [Fact]
    public async Task MaxConcurrency_RefusesWhileTheFirstCallRuns_AndAdmitsAfterItEnds()
    {
        var limiter = new InMemoryToolCallLimiter();
        var tool = Tool(concurrency: 1);
        var first = await limiter.TryEnterAsync("t", tool, Ct);
        Assert.True(first.IsGranted);

        var second = await limiter.TryEnterAsync("t", tool, Ct);
        Assert.False(second.IsGranted);
        Assert.Equal(ToolCallPermit.ConcurrencyReason, second.Reason);

        await first.DisposeAsync();
        Assert.True((await limiter.TryEnterAsync("t", tool, Ct)).IsGranted);
    }

    [Fact]
    public async Task RateLimit_ThirdCallInTheWindowIsRefused_AndTheWindowSlides()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var limiter = new InMemoryToolCallLimiter(clock);
        var tool = Tool(perMinute: 2);

        await (await limiter.TryEnterAsync("t", tool, Ct)).DisposeAsync();
        await (await limiter.TryEnterAsync("t", tool, Ct)).DisposeAsync();
        var refused = await limiter.TryEnterAsync("t", tool, Ct);
        Assert.False(refused.IsGranted);
        Assert.Equal(ToolCallPermit.RateReason, refused.Reason);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True((await limiter.TryEnterAsync("t", tool, Ct)).IsGranted);
    }

    [Fact]
    public async Task LimitsAreScopedByTenant()
    {
        var limiter = new InMemoryToolCallLimiter();
        var tool = Tool(concurrency: 1);
        Assert.True((await limiter.TryEnterAsync("tenant-a", tool, Ct)).IsGranted);

        Assert.True((await limiter.TryEnterAsync("tenant-b", tool, Ct)).IsGranted);
    }

    [Fact]
    public async Task LimitsAreScopedByTool()
    {
        var limiter = new InMemoryToolCallLimiter();
        Assert.True((await limiter.TryEnterAsync("t", Tool("one", concurrency: 1), Ct)).IsGranted);

        Assert.True((await limiter.TryEnterAsync("t", Tool("two", concurrency: 1), Ct)).IsGranted);
    }

    [Fact]
    public async Task ReleasingAPermitTwice_FreesOnlyOneSlot()
    {
        var limiter = new InMemoryToolCallLimiter();
        var tool = Tool(concurrency: 2);
        var first = await limiter.TryEnterAsync("t", tool, Ct);
        await limiter.TryEnterAsync("t", tool, Ct);

        await first.DisposeAsync();
        await first.DisposeAsync();

        Assert.True((await limiter.TryEnterAsync("t", tool, Ct)).IsGranted);
        Assert.False((await limiter.TryEnterAsync("t", tool, Ct)).IsGranted);
    }
}
