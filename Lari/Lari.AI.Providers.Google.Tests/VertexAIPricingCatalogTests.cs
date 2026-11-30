using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.Google.Pricing;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>Keeps the in-code global-endpoint seed and the bundled catalog file from drifting apart.</summary>
public sealed class VertexAIPricingCatalogTests
{
    // No official Vertex price row could be confirmed for these ids; the catalog lists them as unverified.
    private static readonly HashSet<string> UnverifiedInCatalog = new(StringComparer.OrdinalIgnoreCase)
    {
        "gemini-embedding-2-preview",
        "text-embedding-004",
        "text-embedding-005"
    };

    // The catalog describes the global endpoint on the date it was checked.
    private static readonly DateTimeOffset CatalogDate = new(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EverySeededModelIsInTheCatalogWithTheSamePricesOrIsExplicitlyUnverified()
    {
        var seeds = VertexAIPricingProvider.BuildOfficialSeedPricing(CatalogDate, "global").ToArray();
        Assert.NotEmpty(seeds);

        foreach (var seed in seeds)
        {
            var entry = PricingCatalog.Embedded.Find("vertex-ai", seed.ModelName);
            if (entry is null)
            {
                // The cyber-permissive variants start on 2026-12-01 and have no published API id yet.
                Assert.True(
                    seed.ModelName.EndsWith("-cyber-permissive", StringComparison.Ordinal)
                    || UnverifiedInCatalog.Contains(seed.ModelName),
                    $"{seed.ModelName} is seeded but missing from vertex-ai.json");
                continue;
            }

            if (UnverifiedInCatalog.Contains(seed.ModelName))
            {
                Assert.False(entry.IsVerified);
                continue;
            }

            var catalog = PricingCatalog.Embedded.GetModelPricing("vertex-ai", seed.ModelName);
            Assert.True(catalog is not null, $"{seed.ModelName} is not verified in the catalog");
            Assert.True(seed.PricePer1MInput == catalog.PricePer1MInput, $"{seed.ModelName} input");
            Assert.True(seed.PricePer1MOutput == catalog.PricePer1MOutput, $"{seed.ModelName} output");
            Assert.True(seed.PricePer1MCacheRead == catalog.PricePer1MCacheRead, $"{seed.ModelName} cache read");
            Assert.Equal(seed.Tiers?.Count ?? 0, catalog.Tiers?.Count ?? 0);
        }
    }

    [Theory]
    [InlineData("global", true)]
    [InlineData("GLOBAL", true)]
    [InlineData("us-central1", false)]
    [InlineData(null, false)]
    public void CatalogRatesApplyOnlyToTheGlobalEndpoint(string? location, bool applies)
    {
        Assert.Equal(applies, new VertexAIPricingProvider(location: location).CatalogPricesApply);
    }
}
