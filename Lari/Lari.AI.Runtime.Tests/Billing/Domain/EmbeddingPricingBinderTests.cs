using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>
/// hosts must be able to register embedding
/// pricing overrides for models not in the built-in table via configuration.
/// </summary>
public sealed class EmbeddingPricingBinderTests
{
    [Fact]
    public void Bind_ReadsOverridesFromEmbeddingPricingSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmbeddingPricing:Overrides:0:Provider"] = "openrouter",
                ["EmbeddingPricing:Overrides:0:ModelName"] = "my-vendor/embed-v1",
                ["EmbeddingPricing:Overrides:0:PricePer1M"] = "0.05",
                ["EmbeddingPricing:Overrides:1:Provider"] = "zai",
                ["EmbeddingPricing:Overrides:1:ModelName"] = "embed-x",
                ["EmbeddingPricing:Overrides:1:PricePer1M"] = "1.25",
                ["EmbeddingPricing:Overrides:1:Currency"] = "EUR",
            })
            .Build();

        var overrides = EmbeddingPricingBinder.Bind(configuration);

        Assert.Equal(2, overrides.Count);
        Assert.Equal(new EmbeddingPricing("openrouter", "my-vendor/embed-v1", 0.05m), overrides[0]);
        Assert.Equal(new EmbeddingPricing("zai", "embed-x", 1.25m, "EUR"), overrides[1]);
    }

    [Fact]
    public void Bind_IgnoresMalformedRows()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmbeddingPricing:Overrides:0:ModelName"] = "missing-provider",
                ["EmbeddingPricing:Overrides:1:Provider"] = "openrouter",
                ["EmbeddingPricing:Overrides:1:ModelName"] = "embed-y",
                ["EmbeddingPricing:Overrides:1:PricePer1M"] = "not-a-number",
            })
            .Build();

        var overrides = EmbeddingPricingBinder.Bind(configuration);

        var row = Assert.Single(overrides);
        Assert.Equal(new EmbeddingPricing("openrouter", "embed-y", 0m), row);
    }

    [Fact]
    public void Bind_NoSection_ReturnsEmpty()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.Empty(EmbeddingPricingBinder.Bind(configuration));
    }
}
