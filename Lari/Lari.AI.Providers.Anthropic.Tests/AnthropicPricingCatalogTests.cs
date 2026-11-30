using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Providers.Anthropic.Pricing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Keeps the in-code price seed and the bundled catalog file from drifting apart.</summary>
public sealed class AnthropicPricingCatalogTests
{
    [Fact]
    public async Task EverySeededModelResolvesInTheCatalogWithTheSamePrices()
    {
        var provider = new AnthropicPricingProvider(new ConfigurationBuilder().Build());
        var seeds = (await provider.GetAllPricingAsync(TestContext.Current.CancellationToken)).ToArray();
        Assert.NotEmpty(seeds);

        foreach (var seed in seeds)
        {
            var catalog = PricingCatalog.Embedded.GetModelPricing("anthropic", seed.ModelName);
            Assert.True(catalog is not null, $"{seed.ModelName} is seeded but missing from anthropic.json");
            AssertSame(seed, catalog);
        }
    }

    [Fact]
    public async Task EveryVerifiedCatalogModelIsAlsoSeededByTheProvider()
    {
        var seeded = (await new AnthropicPricingProvider(new ConfigurationBuilder().Build())
                .GetAllPricingAsync(TestContext.Current.CancellationToken))
            .Select(item => item.ModelName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var extra = PricingCatalog.Embedded.GetEntries("anthropic")
            .Where(entry => entry.IsVerified && !seeded.Contains(entry.Id))
            .Select(entry => entry.Id)
            .ToArray();

        Assert.Empty(extra);
    }

    private static void AssertSame(ModelPricing seed, ModelPricing catalog)
    {
        Assert.Equal(seed.PricePer1MInput, catalog.PricePer1MInput);
        Assert.Equal(seed.PricePer1MOutput, catalog.PricePer1MOutput);
        Assert.Equal(seed.PricePer1MCacheRead, catalog.PricePer1MCacheRead);
        Assert.Equal(seed.PricePer1MCacheWrite, catalog.PricePer1MCacheWrite);
        Assert.Equal(seed.PricePer1MCacheWrite1h, catalog.PricePer1MCacheWrite1h);
        Assert.Equal(seed.Tiers?.Count ?? 0, catalog.Tiers?.Count ?? 0);
        foreach (var (a, b) in (seed.Tiers ?? []).Zip(catalog.Tiers ?? []))
        {
            Assert.Equal(a.MinimumPromptTokens, b.MinimumPromptTokens);
            Assert.Equal(a.PricePer1MInput, b.PricePer1MInput);
            Assert.Equal(a.PricePer1MOutput, b.PricePer1MOutput);
            Assert.Equal(a.PricePer1MCacheRead, b.PricePer1MCacheRead);
            Assert.Equal(a.PricePer1MCacheWrite, b.PricePer1MCacheWrite);
            Assert.Equal(a.PricePer1MCacheWrite1h, b.PricePer1MCacheWrite1h);
        }
    }
}
