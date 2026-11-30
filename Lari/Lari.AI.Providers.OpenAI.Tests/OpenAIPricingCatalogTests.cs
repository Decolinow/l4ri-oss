using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.OpenAI.Configuration;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

/// <summary>The default models of the OpenAI adapters have a verified public price in the bundled catalog.</summary>
public sealed class OpenAIPricingCatalogTests
{
    [Fact]
    public void DefaultImageModelHasATokenPrice()
    {
        var entry = PricingCatalog.Embedded.Find("openai-media", OpenAIOptions.DefaultImageModel);

        Assert.NotNull(entry);
        Assert.True(entry.IsVerified);
        Assert.Equal("image", entry.Kind);
        Assert.NotNull(PricingCatalog.Embedded.GetUnitPrice("openai", OpenAIOptions.DefaultImageModel, PricingUnits.Per1MImageOutputTokens));
    }

    [Fact]
    public void DefaultSpeechModelHasAPrice()
    {
        var entry = PricingCatalog.Embedded.Find("openai-speech", OpenAISpeechOptions.DefaultModel);

        Assert.NotNull(entry);
        Assert.True(entry.IsVerified);
        Assert.NotEmpty(entry.Prices);
    }
}
