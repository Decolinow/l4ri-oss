using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

public sealed class PricingCatalogBatchAndHistoryTests
{
    private const string Sample = """
        {
          "schemaVersion": 1,
          "provider": "acme",
          "asOf": "2026-11-01",
          "currency": "USD",
          "sources": ["https://example.com/pricing"],
          "entries": [
            {
              "id": "chat-1", "displayName": "Chat 1", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 3, "per_1m_output_tokens": 15 },
              "variants": [ { "name": "batch", "prices": { "per_1m_input_tokens": 1.5, "per_1m_output_tokens": 7.5 } } ],
              "effectiveFrom": "2026-10-10",
              "priceHistory": [
                { "effectiveFrom": "2026-06-01", "prices": { "per_1m_input_tokens": 5, "per_1m_output_tokens": 25 } },
                { "effectiveFrom": "2026-01-01", "prices": { "per_1m_input_tokens": 8, "per_1m_output_tokens": 40 } }
              ],
              "sourceUrl": "https://example.com/pricing"
            }
          ]
        }
        """;

    private static ModelPricing Pricing() => new PricingCatalog([PricingCatalog.Parse(Sample)]).GetModelPricing("acme", "chat-1")!;

    [Theory]
    [InlineData(2026, 10, 10, 3)]
    [InlineData(2026, 12, 1, 3)]
    [InlineData(2026, 10, 9, 5)]
    [InlineData(2026, 6, 1, 5)]
    [InlineData(2026, 5, 31, 8)]
    [InlineData(2025, 1, 1, 8)]
    public void AtDate_PicksThePriceInForceOnTheDay(int year, int month, int day, int expectedInputPer1M)
        => Assert.Equal(expectedInputPer1M, Pricing().AtDate(new DateOnly(year, month, day)).PricePer1MInput);

    [Fact]
    public void APriceWithoutHistoryIsTheSameOnEveryDay()
    {
        var plain = new ModelPricing("m", 1m, 2m);

        Assert.Same(plain, plain.AtDate(new DateOnly(2020, 1, 1)));
    }

    [Fact]
    public void TheBatchVariantIsThePriceOfABatchCall()
    {
        var pricing = Pricing();

        var batch = pricing.ForServiceTier(PricingServiceTiers.Batch);

        Assert.NotNull(batch);
        Assert.Equal(1.5m, batch!.PricePer1MInput);
        Assert.Equal(7.5m, batch.PricePer1MOutput);
        Assert.Equal(3m, pricing.ForServiceTier(null)!.PricePer1MInput);
    }
}
