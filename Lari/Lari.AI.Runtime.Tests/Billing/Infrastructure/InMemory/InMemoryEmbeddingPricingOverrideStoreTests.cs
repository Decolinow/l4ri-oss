using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Infrastructure.InMemory;

/// <summary>
/// host-global CRUD store for
/// embedding pricing overrides.
/// </summary>
public sealed class InMemoryEmbeddingPricingOverrideStoreTests
{
    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTrips()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var pricingOverride = CreateOverride("openrouter", "embed-a");

        await store.UpsertAsync(pricingOverride, cancellationToken);
        var fetched = await store.GetAsync(pricingOverride.Id, cancellationToken);

        Assert.Equal(pricingOverride, fetched);
    }

    [Fact]
    public async Task ListAsync_OrdersByProviderThenModel()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        await store.UpsertAsync(CreateOverride("zai", "embed-b"), cancellationToken);
        await store.UpsertAsync(CreateOverride("openrouter", "embed-c"), cancellationToken);
        await store.UpsertAsync(CreateOverride("openrouter", "embed-a"), cancellationToken);

        var list = await store.ListAsync(cancellationToken);

        Assert.Equal(
            [("openrouter", "embed-a"), ("openrouter", "embed-c"), ("zai", "embed-b")],
            list.Select(item => (item.Provider, item.ModelName)));
    }

    [Fact]
    public async Task DeleteAsync_RemovesEntry_AndReturnsFalseWhenMissing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var pricingOverride = CreateOverride("openrouter", "embed-d");
        await store.UpsertAsync(pricingOverride, cancellationToken);

        Assert.True(await store.DeleteAsync(pricingOverride.Id, cancellationToken));
        Assert.Null(await store.GetAsync(pricingOverride.Id, cancellationToken));
        Assert.False(await store.DeleteAsync(pricingOverride.Id, cancellationToken));
    }

    [Fact]
    public async Task Constructor_Seed_PopulatesStore()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var seed = CreateOverride("openrouter", "embed-e");

        var store = new InMemoryEmbeddingPricingOverrideStore([seed]);

        var fetched = await store.GetAsync(seed.Id, cancellationToken);
        Assert.Equal(seed, fetched);
    }

    private static EmbeddingPricingOverride CreateOverride(string provider, string modelName)
        => new(
            Guid.CreateVersion7(),
            provider,
            modelName,
            1.5m,
            "USD",
            DateTimeOffset.UtcNow,
            "tester");
}
