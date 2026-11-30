using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IEmbeddingPricingOverrideStore"/> adapter must satisfy:
/// round-tripping, one override per provider/model pair (case-insensitive), ordering, and
/// deletion releasing the pair. The store is host-global, so each test uses a unique provider
/// name carrying the fixed <see cref="ProviderPrefix"/> marker; adapters that share
/// infrastructure across tests stay isolated and can clean up by that marker.
/// </summary>
public abstract class EmbeddingPricingOverrideStoreContractTests : IAsyncLifetime
{
    /// <summary>Marker every provider name created by this suite starts with.</summary>
    public const string ProviderPrefix = "contract-pricing-";

    private IEmbeddingPricingOverrideStore? _store;

    protected abstract Task<IEmbeddingPricingOverrideStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheOverride()
    {
        var store = RequireStore();
        var pricingOverride = NewOverride(NewProvider(), "model-a", 0.13m);

        await store.UpsertAsync(pricingOverride, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(pricingOverride.Id, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(pricingOverride.Provider, loaded.Provider);
        Assert.Equal("model-a", loaded.ModelName);
        Assert.Equal(0.13m, loaded.PricePer1M);
        Assert.Equal("USD", loaded.Currency);
        Assert.Equal("admin-1", loaded.UpdatedBy);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsKindNoteUnitPricesAndTiers()
    {
        var store = RequireStore();
        var pricingOverride = NewOverride(NewProvider(), "model-media", 0m) with
        {
            Kind = "ImageGeneration",
            Note = "negotiated rate",
            UnitPrices = new Dictionary<string, decimal> { ["image"] = 0.04m, ["input-1m"] = 1.25m },
            Tiers =
            [
                new PricingOverrideTier(200_000, new Dictionary<string, decimal> { ["input-1m"] = 2.5m, ["output-1m"] = 15m }),
                new PricingOverrideTier(1_000_000, new Dictionary<string, decimal> { ["input-1m"] = 5m })
            ]
        };

        await store.UpsertAsync(pricingOverride, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(pricingOverride.Id, TestContext.Current.CancellationToken);
        var listed = (await store.ListAsync(TestContext.Current.CancellationToken)).Single(item => item.Id == pricingOverride.Id);

        foreach (var item in new[] { loaded!, listed })
        {
            Assert.Equal("ImageGeneration", item.Kind);
            Assert.Equal("negotiated rate", item.Note);
            Assert.Equal(pricingOverride.UnitPrices!.OrderBy(p => p.Key), item.UnitPrices!.OrderBy(p => p.Key));
            Assert.Equal(2, item.Tiers!.Count);
            Assert.Equal(200_000, item.Tiers[0].MinimumPromptTokens);
            Assert.Equal(15m, item.Tiers[0].Prices["output-1m"]);
            Assert.Equal(1_000_000, item.Tiers[1].MinimumPromptTokens);
            Assert.Equal(5m, item.Tiers[1].Prices["input-1m"]);
        }

        // Clearing the extended fields is an edit too: the old shape (input price only) reads back with none of them.
        await store.UpsertAsync(
            pricingOverride with { Kind = null, Note = null, UnitPrices = null, Tiers = null },
            TestContext.Current.CancellationToken);
        var cleared = await store.GetAsync(pricingOverride.Id, TestContext.Current.CancellationToken);
        Assert.Null(cleared!.Kind);
        Assert.Null(cleared.Note);
        Assert.True(cleared.UnitPrices is null || cleared.UnitPrices.Count == 0);
        Assert.True(cleared.Tiers is null || cleared.Tiers.Count == 0);
    }

    [Fact]
    public async Task UpsertAsync_SecondIdWithSameProviderAndModel_AnyCasing_Throws()
    {
        var store = RequireStore();
        var provider = NewProvider();
        await store.UpsertAsync(NewOverride(provider, "Model-X", 1m), TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<Exception>(() => store.UpsertAsync(
            NewOverride(provider.ToUpperInvariant(), "model-x", 2m),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_SameIdWithChangedPrice_Succeeds()
    {
        var store = RequireStore();
        var original = NewOverride(NewProvider(), "model-a", 1m);
        await store.UpsertAsync(original, TestContext.Current.CancellationToken);

        await store.UpsertAsync(original with { PricePer1M = 2.5m }, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(original.Id, TestContext.Current.CancellationToken);
        Assert.Equal(2.5m, loaded?.PricePer1M);
    }

    [Fact]
    public async Task UpsertAsync_ChangingProviderOrModel_ReleasesTheOldPair()
    {
        var store = RequireStore();
        var provider = NewProvider();
        var original = NewOverride(provider, "model-old", 1m);
        await store.UpsertAsync(original, TestContext.Current.CancellationToken);

        await store.UpsertAsync(original with { ModelName = "model-new" }, TestContext.Current.CancellationToken);
        var reused = NewOverride(provider, "model-old", 3m);
        await store.UpsertAsync(reused, TestContext.Current.CancellationToken);

        Assert.Equal(3m, (await store.GetAsync(reused.Id, TestContext.Current.CancellationToken))?.PricePer1M);
        Assert.Equal("model-new", (await store.GetAsync(original.Id, TestContext.Current.CancellationToken))?.ModelName);
    }

    [Fact]
    public async Task DeleteAsync_ReturnsTrueOnce_ThenFalse_AndThePairCanBeReused()
    {
        var store = RequireStore();
        var provider = NewProvider();
        var pricingOverride = NewOverride(provider, "model-a", 1m);
        await store.UpsertAsync(pricingOverride, TestContext.Current.CancellationToken);

        Assert.True(await store.DeleteAsync(pricingOverride.Id, TestContext.Current.CancellationToken));
        Assert.False(await store.DeleteAsync(pricingOverride.Id, TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync(pricingOverride.Id, TestContext.Current.CancellationToken));

        var reused = NewOverride(provider, "model-a", 4m);
        await store.UpsertAsync(reused, TestContext.Current.CancellationToken);
        Assert.Equal(4m, (await store.GetAsync(reused.Id, TestContext.Current.CancellationToken))?.PricePer1M);
    }

    [Fact]
    public async Task ListAsync_OrdersByProviderThenModel_CaseInsensitively()
    {
        var store = RequireStore();
        var suffix = Guid.NewGuid().ToString("N");
        var providerB = $"{ProviderPrefix}b-{suffix}";
        var providerA = $"{ProviderPrefix}A-{suffix}";
        await store.UpsertAsync(NewOverride(providerB, "alpha", 1m), TestContext.Current.CancellationToken);
        await store.UpsertAsync(NewOverride(providerA, "Zulu", 1m), TestContext.Current.CancellationToken);
        await store.UpsertAsync(NewOverride(providerA, "bravo", 1m), TestContext.Current.CancellationToken);

        var listed = (await store.ListAsync(TestContext.Current.CancellationToken))
            .Where(item => item.Provider.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .Select(item => (item.Provider, item.ModelName))
            .ToArray();

        var expected = new[]
        {
            (providerA, "bravo"),
            (providerA, "Zulu"),
            (providerB, "alpha")
        };
        Assert.Equal(expected, listed);
    }

    [Fact]
    public async Task GetAsync_WhenMissing_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    private IEmbeddingPricingOverrideStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }

    private static string NewProvider() => $"{ProviderPrefix}{Guid.NewGuid():N}";

    private static EmbeddingPricingOverride NewOverride(string provider, string model, decimal price)
        => new(
            Guid.NewGuid(),
            provider,
            model,
            price,
            "USD",
            DateTimeOffset.UtcNow,
            "admin-1");
}
