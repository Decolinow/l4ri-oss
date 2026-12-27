using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Pricing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using System.Net;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests;

public sealed class ZAIPricingProviderTests
{
    [Fact]
    public async Task ExposesTheOfficialModelPricingSeedWithoutCallingAnUnpricedModelsEndpoint()
    {
        var handler = new CountingHandler();
        var provider = new ZAIPricingProvider(new ZAIOptions(), new HttpClient(handler));

        var all = (await provider.GetAllPricingAsync(TestContext.Current.CancellationToken))
            .ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(23, all.Count);
        Assert.Equal((1.4m, 4.4m, 0.26m, 0m),
            (all["glm-5.4"].PricePer1MInput, all["glm-5.4"].PricePer1MOutput,
                all["glm-5.4"].PricePer1MCacheRead, all["glm-5.4"].PricePer1MCacheWrite));
        Assert.Equal((1.4m, 4.4m, 0.26m, 0m),
            (all["glm-5.3"].PricePer1MInput, all["glm-5.3"].PricePer1MOutput,
                all["glm-5.3"].PricePer1MCacheRead, all["glm-5.3"].PricePer1MCacheWrite));
        Assert.Equal((0m, 0m),
            (all["glm-4.7-flash"].PricePer1MInput, all["glm-4.7-flash"].PricePer1MOutput));
        Assert.Equal(0, handler.RequestCount);
        Assert.Null(await provider.GetPricingAsync("unlisted-future-model", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OperatorConfiguredPricingOverridesThePublishedSeed()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:zai:Pricing:glm-5.3:Input"] = "2",
            ["Modules:zai:Pricing:glm-5.3:Output"] = "8",
            ["Modules:zai:Pricing:glm-5.3:CacheRead"] = "0.2"
        }).Build();
        var provider = new ZAIPricingProvider(new ZAIOptions(), configuration: configuration);

        var pricing = await provider.GetPricingAsync("glm-5.3", TestContext.Current.CancellationToken);

        Assert.NotNull(pricing);
        Assert.Equal((2m, 8m, 0.2m, 0m),
            (pricing.PricePer1MInput, pricing.PricePer1MOutput,
                pricing.PricePer1MCacheRead, pricing.PricePer1MCacheWrite));
    }

    [Fact]
    public void ChatClientExposesMetadataSoUsageCanBePriced()
    {
        using var client = new ZAIChatClient(new ZAIOptions { Model = "glm-5.3", ApiKey = "test" });

        var metadata = Assert.IsType<ChatClientMetadata>(client.GetService(typeof(ChatClientMetadata)));

        Assert.Equal("zai", metadata.ProviderName);
        Assert.Equal("glm-5.3", metadata.DefaultModelId);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
