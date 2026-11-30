using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.Runway.Configuration;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

public sealed class RunwayPricingCatalogTests
{
    [Fact]
    public void DefaultModelHasAPerSecondPrice()
    {
        var price = PricingCatalog.Embedded.GetUnitPrice("runway-media", RunwayOptions.DefaultModel, PricingUnits.PerSecond);

        Assert.NotNull(price);
        Assert.True(price > 0);
    }
}
