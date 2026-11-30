using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.Amazon.Pricing;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

/// <summary>Keeps the in-code us-east-1 seed and the bundled catalog file from drifting apart.</summary>
public sealed class BedrockPricingCatalogTests
{
    // Published prices that could not be confirmed would be listed here as unverified (unknown, never zero). The AWS
    // price list now confirms every seeded model, so the set is empty.
    private static readonly HashSet<string> UnverifiedInCatalog = new(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void EverySeededModelIsInTheCatalogWithTheSamePricesOrIsExplicitlyUnverified()
    {
        var seeds = BedrockPricingProvider.BuildOfficialSeedPricing("us-east-1").ToArray();
        Assert.NotEmpty(seeds);

        foreach (var seed in seeds)
        {
            var entry = PricingCatalog.Embedded.Find("amazon-bedrock", seed.ModelName);
            Assert.True(entry is not null, $"{seed.ModelName} is seeded but missing from amazon-bedrock.json");
            if (UnverifiedInCatalog.Contains(seed.ModelName))
            {
                Assert.False(entry.IsVerified);
                Assert.Null(PricingCatalog.Embedded.GetModelPricing("amazon-bedrock", seed.ModelName));
                continue;
            }

            var catalog = PricingCatalog.Embedded.GetModelPricing("amazon-bedrock", seed.ModelName);
            Assert.True(catalog is not null, $"{seed.ModelName} is not verified in the catalog");
            Assert.Equal(seed.PricePer1MInput, catalog.PricePer1MInput);
            Assert.Equal(seed.PricePer1MOutput, catalog.PricePer1MOutput);
            // The catalog may know a cache rate the seed omits (Nova cache reads); it must never contradict one.
            if (seed.PricePer1MCacheRead is not null) Assert.Equal(seed.PricePer1MCacheRead, catalog.PricePer1MCacheRead);
            if (seed.PricePer1MCacheWrite is not null) Assert.Equal(seed.PricePer1MCacheWrite, catalog.PricePer1MCacheWrite);
            Assert.Equal(seed.Tiers?.Count ?? 0, catalog.Tiers?.Count ?? 0);
        }
    }

    [Theory]
    [InlineData("us-east-1", true)]
    [InlineData("US-EAST-1", true)]
    [InlineData("eu-west-1", false)]
    [InlineData("us-gov-west-1", false)]
    public void CatalogRatesApplyOnlyToTheBaselineRegion(string region, bool applies)
    {
        var provider = new BedrockPricingProvider(region: region);

        Assert.Equal(applies, provider.CatalogPricesApply);
    }
}
