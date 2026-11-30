using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Pricing;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests;

/// <summary>Keeps the in-code price seed and the bundled catalog file from drifting apart.</summary>
public sealed class ZAIPricingCatalogTests
{
    [Fact]
    public async Task EverySeededModelResolvesInTheCatalogWithTheSamePrices()
    {
        var provider = new ZAIPricingProvider(new ZAIOptions());
        var seeds = (await provider.GetAllPricingAsync(TestContext.Current.CancellationToken)).ToArray();
        Assert.NotEmpty(seeds);

        foreach (var seed in seeds)
        {
            var catalog = PricingCatalog.Embedded.GetModelPricing("zai", seed.ModelName);
            Assert.True(catalog is not null, $"{seed.ModelName} is seeded but missing from zai.json");
            Assert.True(seed.PricePer1MInput == catalog.PricePer1MInput, $"{seed.ModelName} input");
            Assert.True(seed.PricePer1MOutput == catalog.PricePer1MOutput, $"{seed.ModelName} output");
            Assert.True(seed.PricePer1MCacheRead == catalog.PricePer1MCacheRead, $"{seed.ModelName} cache read");
        }
    }
}
