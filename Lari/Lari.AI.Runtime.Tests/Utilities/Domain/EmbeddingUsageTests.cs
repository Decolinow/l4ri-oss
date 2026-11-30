using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class EmbeddingUsageTests
{
    [Fact]
    public async Task Tracker_StoresTheEstimatedFlag_AndDefaultsToNotEstimated()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingUsageStore();
        IEmbeddingUsageTracker tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));

        await tracker.TrackAsync(EmbeddingUsagePurpose.RagIngest, "tenant-est", 40, collectionName: "reported", cancellationToken: cancellationToken);
        await tracker.TrackAsync(EmbeddingUsagePurpose.RagIngest, "tenant-est", 12, collectionName: "estimated", cancellationToken: cancellationToken, isEstimated: true);

        var rows = await store.ListAsync("tenant-est", cancellationToken: cancellationToken);
        Assert.False(Assert.Single(rows, r => r.Collection == "reported").IsEstimated);
        Assert.True(Assert.Single(rows, r => r.Collection == "estimated").IsEstimated);
    }

    [Fact]
    public async Task Store_RecordsAndListsTenantScopedEntries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingUsageStore();
        var now = DateTimeOffset.UtcNow;

        await store.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.RagIngest,
                Tokens: 120,
                ModuleName: "openrouter",
                Model: "text-embedding-3-small",
                Timestamp: now.AddMinutes(-5)),
            cancellationToken);
        await store.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.RagSearch,
                Tokens: 8,
                UserId: "user-1",
                ModuleName: "openrouter",
                Model: "text-embedding-3-small",
                Timestamp: now),
            cancellationToken);
        await store.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-2",
                EmbeddingUsagePurpose.MemoryWrite,
                Tokens: 999,
                Timestamp: now),
            cancellationToken);

        var tenant1 = await store.ListAsync("tenant-1", cancellationToken: cancellationToken);
        var user1 = await store.ListAsync(
            "tenant-1",
            userId: "user-1",
            cancellationToken: cancellationToken);
        var since = await store.ListAsync(
            "tenant-1",
            since: now.AddMinutes(-1),
            cancellationToken: cancellationToken);

        Assert.Equal(2, tenant1.Count);
        Assert.Single(user1);
        Assert.Equal(EmbeddingUsagePurpose.RagSearch, user1[0].Purpose);
        Assert.Equal(8, user1[0].Tokens);
        Assert.Single(since);
        Assert.Equal(EmbeddingUsagePurpose.RagSearch, since[0].Purpose);
    }

    [Fact]
    public async Task Tracker_RecordsOnlyWhenStoreIsPresentAndTokensArePositive()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));

        await tracker.TrackAsync(
            EmbeddingUsagePurpose.RagIngest,
            "tenant-1",
            tokens: 42,
            moduleName: "zai",
            model: "z-embedding-2",
            cancellationToken: cancellationToken);
        await tracker.TrackAsync(
            EmbeddingUsagePurpose.RagSearch,
            "tenant-1",
            tokens: 0,
            cancellationToken: cancellationToken);

        var records = await store.ListAsync("tenant-1", cancellationToken: cancellationToken);
        Assert.Single(records);
        Assert.Equal(42, records[0].Tokens);
        Assert.Equal("z-embedding-2", records[0].Model);
    }

    [Fact]
    public async Task Tracker_NoOpsWithoutAStore()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var tracker = new DefaultEmbeddingUsageTracker(writer: null);

        await tracker.TrackAsync(
            EmbeddingUsagePurpose.MemoryWrite,
            "tenant-1",
            tokens: 10,
            cancellationToken: cancellationToken);
    }

    [Fact]
    public async Task Pricing_ResolvesBuiltInAndOverrideModels()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = new DefaultEmbeddingPricingService(
            overrides:
            [
                new EmbeddingPricing("zai", "z-embedding-2", 0.75m)
            ]);

        var builtIn = await service.GetPricingAsync(
            "openrouter",
            "text-embedding-3-small",
            cancellationToken);
        var overridden = await service.GetPricingAsync(
            "zai",
            "z-embedding-2",
            cancellationToken);
        var unknown = await service.GetPricingAsync(
            "openrouter",
            "does-not-exist",
            cancellationToken);
        var caseInsensitive = await service.GetPricingAsync(
            "OPENROUTER",
            "Text-Embedding-3-Small",
            cancellationToken);

        Assert.NotNull(builtIn);
        Assert.Equal(0.02m, builtIn.PricePer1M);
        Assert.NotNull(overridden);
        Assert.Equal(0.75m, overridden.PricePer1M);
        Assert.Null(unknown);
        Assert.NotNull(caseInsensitive);
        Assert.Equal(0.02m, caseInsensitive.PricePer1M);
    }

    [Fact]
    public async Task Pricing_ResolvesGeneratorProviderNamesForVertexAndBedrock()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = new DefaultEmbeddingPricingService(livePricing: new EmbeddingCatalogPricing());

        var vertex = await service.GetPricingAsync("vertex-ai", "text-embedding-004", cancellationToken);
        var amazon = await service.GetPricingAsync("amazon-bedrock", "amazon.titan-embed-text-v1", cancellationToken);

        Assert.NotNull(vertex);
        Assert.Equal(0.025m, vertex!.PricePer1M);
        Assert.NotNull(amazon);
        Assert.Equal(0.10m, amazon!.PricePer1M);
    }

    [Fact]
    public async Task PricingUsesTheLiveProviderCatalogBeforeTheSeedFallback()
    {
        var service = new DefaultEmbeddingPricingService(livePricing: new LivePricing());

        var pricing = await service.GetPricingAsync("openrouter", "text-embedding-3-small", TestContext.Current.CancellationToken);

        Assert.NotNull(pricing);
        Assert.Equal(0.37m, pricing.PricePer1M);
        Assert.Equal("text-embedding-3-small", pricing.ModelName);
    }

    [Fact]
    public async Task PricingDoesNotGuessAnUnpublishedZaiEmbeddingPrice()
    {
        var service = new DefaultEmbeddingPricingService();

        Assert.Null(await service.GetPricingAsync("zai", "z-embedding-2", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pricing_ResolvesVendorPrefixedOpenRouterModelIds()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = new DefaultEmbeddingPricingService();

        var pricing = await service.GetPricingAsync(
            "openrouter",
            "openai/text-embedding-3-small",
            cancellationToken);

        Assert.NotNull(pricing);
        Assert.Equal(0.02m, pricing!.PricePer1M);
    }

    private sealed class LivePricing : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(
                provider == "openrouter" && modelId == "text-embedding-3-small"
                    ? new ModelPricing(modelId, 0.37m, 0m)
                    : null);
    }

    private sealed class EmbeddingCatalogPricing : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(
                (provider, modelId) switch
                {
                    ("vertex-ai", "text-embedding-004") => new ModelPricing(modelId, 0.025m, 0m),
                    ("amazon-bedrock", "amazon.titan-embed-text-v1") => new ModelPricing(modelId, 0.10m, 0m),
                    _ => null
                });
    }
}
