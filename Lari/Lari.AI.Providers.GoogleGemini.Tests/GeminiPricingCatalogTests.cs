using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiPricingCatalogTests
{
    [Theory]
    [InlineData(GeminiOptions.DefaultImageModel)]
    [InlineData(GeminiOptions.DefaultVideoModel)]
    public void DefaultMediaModelsAreInTheCatalogWithAVerifiedPrice(string model)
    {
        var entry = PricingCatalog.Embedded.Find("google-gemini-media", model);

        Assert.NotNull(entry);
        Assert.True(entry.IsVerified);
        Assert.NotEmpty(entry.Prices);
    }
}
