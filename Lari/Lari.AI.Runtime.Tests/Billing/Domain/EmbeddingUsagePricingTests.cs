using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>A01-1: an embedding row carries the price in force when it was written; no price means unpriced, never zero.</summary>
public sealed class EmbeddingUsagePricingTests
{
    private sealed class MutablePricing : IEmbeddingPricingService
    {
        public decimal? PricePer1M { get; set; }

        public string Currency { get; set; } = "USD";

        public Task<EmbeddingPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<EmbeddingPricing?>(
                PricePer1M is { } price ? new EmbeddingPricing(provider, modelId, price, Currency) : null);
    }

    [Fact]
    public async Task ARowWrittenBeforeAPriceChangeKeepsItsCostAndALaterRowCarriesTheNewPrice()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingUsageStore();
        var pricing = new MutablePricing { PricePer1M = 2m };
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store), pricing: pricing);

        await tracker.TrackAsync(EmbeddingUsagePurpose.RagIngest, "t", 1_000_000, "openai", "embed", collectionName: "before", cancellationToken: token);
        pricing.PricePer1M = 5m;
        pricing.Currency = "EUR";
        await tracker.TrackAsync(EmbeddingUsagePurpose.RagIngest, "t", 1_000_000, "openai", "embed", collectionName: "after", cancellationToken: token);

        var rows = await store.ListAsync("t", cancellationToken: token);
        var before = Assert.Single(rows, row => row.Collection == "before");
        var after = Assert.Single(rows, row => row.Collection == "after");
        Assert.Equal(2m, before.Cost);
        Assert.Equal("USD", before.Currency);
        Assert.Equal(5m, after.Cost);
        Assert.Equal("EUR", after.Currency);
    }

    [Fact]
    public async Task ANoPriceLeavesTheCostNullAndNeverZero()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store), pricing: new MutablePricing());

        await tracker.TrackAsync(EmbeddingUsagePurpose.MemoryWrite, "t", 500, "openai", "unknown-model", cancellationToken: token);

        Assert.Null(Assert.Single(await store.ListAsync("t", cancellationToken: token)).Cost);
    }

    [Fact]
    public async Task WithoutAPricingServiceTheRowIsUnpriced()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));

        await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, "t", 10, "openai", "embed", cancellationToken: token);

        Assert.Null(Assert.Single(await store.ListAsync("t", cancellationToken: token)).Cost);
    }
}
