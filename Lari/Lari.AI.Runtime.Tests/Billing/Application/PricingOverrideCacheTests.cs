using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class PricingOverrideCacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CountingStore : IEmbeddingPricingOverrideStore
    {
        private readonly InMemoryEmbeddingPricingOverrideStore _inner = new();

        public int Lists { get; private set; }

        public Task<EmbeddingPricingOverride?> GetAsync(Guid id, CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);

        public Task<IReadOnlyList<EmbeddingPricingOverride>> ListAsync(CancellationToken cancellationToken = default)
        {
            Lists++;
            return _inner.ListAsync(cancellationToken);
        }

        public Task UpsertAsync(EmbeddingPricingOverride pricingOverride, CancellationToken cancellationToken = default) => _inner.UpsertAsync(pricingOverride, cancellationToken);

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static EmbeddingPricingOverride Override(decimal input)
        => new(Guid.NewGuid(), "acme", "m1", input, "USD", DateTimeOffset.UtcNow, "test");

    [Fact]
    public async Task ManyResolutionsReadTheStoreOnce_AndAnInvalidationReadsItAgain()
    {
        var store = new CountingStore();
        await store.UpsertAsync(Override(1m), Ct);
        var clock = new Clock();
        var service = new PricingService([], overrides: store, timeProvider: clock, overridesCacheDuration: TimeSpan.FromSeconds(30));

        for (var index = 0; index < 5; index++)
        {
            Assert.NotNull(await service.GetPricingAsync("acme", "m1", Ct));
        }

        Assert.Equal(1, store.Lists);

        var changed = Override(1m) with { ModelName = "m2" };
        await store.UpsertAsync(changed, Ct);
        Assert.Null(await service.GetPricingAsync("acme", "m2", Ct));
        Assert.Equal(1, store.Lists);

        service.Invalidate();
        Assert.NotNull(await service.GetPricingAsync("acme", "m2", Ct));
        Assert.Equal(2, store.Lists);
    }

    [Fact]
    public async Task TheCopyExpiresAfterTheCacheDuration()
    {
        var store = new CountingStore();
        var clock = new Clock();
        var service = new PricingService([], overrides: store, timeProvider: clock, overridesCacheDuration: TimeSpan.FromSeconds(10));
        await service.GetPricingAsync("acme", "m1", Ct);
        clock.Now = clock.Now.AddSeconds(11);
        await service.GetPricingAsync("acme", "m1", Ct);

        Assert.Equal(2, store.Lists);
    }

    [Fact]
    public async Task ACacheDurationOfZeroReadsTheStoreEveryTime()
    {
        var store = new CountingStore();
        var service = new PricingService([], overrides: store, overridesCacheDuration: TimeSpan.Zero);
        await service.GetPricingAsync("acme", "m1", Ct);
        await service.GetPricingAsync("acme", "m1", Ct);

        Assert.Equal(2, store.Lists);
    }
}
