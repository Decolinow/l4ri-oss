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

    // Seed and catalog carry dated prices: both are read at the same instant, on each side of every announced change.
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData("2026-11-24")]
    [InlineData("2026-12-22")]
    [InlineData("2027-01-01")]
    [InlineData("2027-01-12")]
    public void EverySeededModelIsInTheCatalogWithTheSamePricesOrIsExplicitlyUnverified(string day)
    {
        var date = new DateTimeOffset(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var catalogAtDate = new PricingCatalog(PricingCatalog.ReadEmbeddedDocuments().Select(item => item.Document), new FixedTime(date));
        var seeds = VertexAIPricingProvider.BuildOfficialSeedPricing(date, "global").ToArray();
        Assert.NotEmpty(seeds);

        foreach (var seed in seeds)
        {
            var entry = catalogAtDate.Find("vertex-ai", seed.ModelName);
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

            var catalog = catalogAtDate.GetModelPricing("vertex-ai", seed.ModelName);
            Assert.True(catalog is not null, $"{seed.ModelName} is not verified in the catalog");
            Assert.True(seed.PricePer1MInput == catalog.PricePer1MInput, $"{seed.ModelName} input");
            Assert.True(seed.PricePer1MOutput == catalog.PricePer1MOutput, $"{seed.ModelName} output");
            Assert.True(seed.PricePer1MCacheRead == catalog.PricePer1MCacheRead, $"{seed.ModelName} cache read");
            Assert.True(seed.PricePer1MCacheWrite == catalog.PricePer1MCacheWrite, $"{seed.ModelName} cache write");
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
