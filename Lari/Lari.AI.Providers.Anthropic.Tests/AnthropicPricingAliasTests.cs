using Lari.AI.Providers.Anthropic.Pricing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicPricingAliasTests
{
    private static readonly AnthropicPricingProvider Provider = new(new ConfigurationBuilder().Build());

    [Theory]
    [InlineData("claude-haiku-4-5", "claude-haiku-4-5-20251001")]
    [InlineData("claude-sonnet-4-5", "claude-sonnet-4-5-20250929")]
    [InlineData("claude-opus-4-5", "claude-opus-4-5-20251101")]
    [InlineData("claude-opus-4-1", "claude-opus-4-1-20250805")]
    [InlineData("claude-opus-4", "claude-opus-4-20250514")]
    [InlineData("claude-sonnet-4", "claude-sonnet-4-20250514")]
    public async Task AnAliasResolvesToTheSamePricesAsItsDatedId(string alias, string dated)
    {
        var token = TestContext.Current.CancellationToken;

        var byAlias = await Provider.GetPricingAsync(alias, token);
        var byDated = await Provider.GetPricingAsync(dated, token);

        Assert.NotNull(byAlias);
        Assert.NotNull(byDated);
        Assert.Equal(byDated with { ModelName = alias }, byAlias);
    }

    [Theory]
    [InlineData("claude-mythos-preview")]
    [InlineData("claude-unknown-9")]
    [InlineData("")]
    public async Task UnknownModelsAndTheLimitedAccessPreviewHaveNoPrice(string model)
        => Assert.Null(await Provider.GetPricingAsync(model, TestContext.Current.CancellationToken));

    [Fact]
    public async Task AnOperatorCanPriceThePreviewAndAnOverrideBeatsTheAliasSeed()
    {
        var provider = new AnthropicPricingProvider(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:anthropic:Pricing:claude-mythos-preview:Input"] = "10",
            ["Modules:anthropic:Pricing:claude-mythos-preview:Output"] = "50",
            ["Modules:anthropic:Pricing:claude-sonnet-4-5:Input"] = "9",
            ["Modules:anthropic:Pricing:claude-sonnet-4-5:Output"] = "99"
        }).Build());

        var preview = await provider.GetPricingAsync("claude-mythos-preview", TestContext.Current.CancellationToken);
        var overridden = await provider.GetPricingAsync("claude-sonnet-4-5", TestContext.Current.CancellationToken);

        Assert.Equal(10m, preview!.PricePer1MInput);
        Assert.Equal(9m, overridden!.PricePer1MInput);
        Assert.Equal(99m, overridden.PricePer1MOutput);
    }
}
