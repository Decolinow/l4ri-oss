using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.Fal.Configuration;
using Xunit;

namespace Lari.AI.Providers.Fal.Tests;

public sealed class FalPricingCatalogTests
{
    [Fact]
    public void DefaultEndpointHasAPerSecondPrice()
    {
        var price = PricingCatalog.Embedded.GetUnitPrice("fal-media", FalOptions.DefaultModelId, PricingUnits.PerSecond);

        Assert.NotNull(price);
        Assert.True(price > 0);
    }
}
