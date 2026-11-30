using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// overrides created via the
/// admin API must take effect immediately, without restarting the host.
/// </summary>
public sealed class PersistedEmbeddingPricingServiceTests
{
    [Fact]
    public async Task GetPricingAsync_ReturnsBuiltInPrice_WhenNoOverrideStored()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var service = new PersistedEmbeddingPricingService(new DefaultEmbeddingPricingService(), store);

        var pricing = await service.GetPricingAsync(
            "openrouter",
            "text-embedding-3-small",
            cancellationToken);

        Assert.NotNull(pricing);
        Assert.Equal(0.02m, pricing!.PricePer1M);
    }

    [Fact]
    public async Task GetPricingAsync_StoredOverrideWins_OverBuiltInPrice()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        await store.UpsertAsync(
            new EmbeddingPricingOverride(
                Guid.CreateVersion7(),
                "openrouter",
                "text-embedding-3-small",
                99m,
                "EUR",
                DateTimeOffset.UtcNow,
                "tester"),
            cancellationToken);
        var service = new PersistedEmbeddingPricingService(new DefaultEmbeddingPricingService(), store);

        var pricing = await service.GetPricingAsync(
            "openrouter",
            "text-embedding-3-small",
            cancellationToken);

        Assert.NotNull(pricing);
        Assert.Equal(99m, pricing!.PricePer1M);
        Assert.Equal("EUR", pricing.Currency);
    }

    [Fact]
    public async Task GetPricingAsync_UnknownProviderAndModel_ReturnsNull()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var service = new PersistedEmbeddingPricingService(new DefaultEmbeddingPricingService(), store);

        var pricing = await service.GetPricingAsync(
            "unknown-provider",
            "unknown-model",
            cancellationToken);

        Assert.Null(pricing);
    }

    [Fact]
    public async Task GetPricingAsync_StoredOverride_ForModelUnknownToBuiltInTable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        await store.UpsertAsync(
            new EmbeddingPricingOverride(
                Guid.CreateVersion7(),
                "custom-provider",
                "custom-model",
                5m,
                "USD",
                DateTimeOffset.UtcNow,
                "tester"),
            cancellationToken);
        var service = new PersistedEmbeddingPricingService(new DefaultEmbeddingPricingService(), store);

        var pricing = await service.GetPricingAsync(
            "custom-provider",
            "custom-model",
            cancellationToken);

        Assert.NotNull(pricing);
        Assert.Equal(5m, pricing!.PricePer1M);
    }
}
