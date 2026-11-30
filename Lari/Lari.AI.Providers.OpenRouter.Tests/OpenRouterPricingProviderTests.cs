using Lari.AI.Core.Billing.Domain;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Pricing;
using System.Net;
using System.Text;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

public sealed class OpenRouterPricingProviderTests
{
    [Fact]
    public async Task ReadsChatEmbeddingCacheAndContextTierPricesFromLiveCatalog()
    {
        var handler = new CatalogHandler();
        var provider = new OpenRouterPricingProvider(
            new OpenRouterOptions { BaseUrl = "https://openrouter.example/api/v1" },
            new HttpClient(handler));

        var prices = (await provider.GetAllPricingAsync(TestContext.Current.CancellationToken))
            .ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("/api/v1/models?output_modalities=all", handler.PathAndQuery);
        var chat = prices["vendor/chat-model"];
        Assert.Equal((1m, 4m, 0.1m, 0.5m),
            (chat.PricePer1MInput, chat.PricePer1MOutput, chat.PricePer1MCacheRead, chat.PricePer1MCacheWrite));
        var tier = Assert.Single(chat.Tiers!);
        Assert.Equal((200_000L, 2m, 8m, 0.2m, 1m),
            (tier.MinimumPromptTokens, tier.PricePer1MInput, tier.PricePer1MOutput, tier.PricePer1MCacheRead, tier.PricePer1MCacheWrite));
        Assert.Equal((0.02m, 0m),
            (prices["vendor/embedding-model"].PricePer1MInput, prices["vendor/embedding-model"].PricePer1MOutput));
    }

    [Fact]
    public async Task MissingOrMalformedPricesAreNotReportedAsFreeAndFreeRouterAliasIsExplicit()
    {
        var provider = new OpenRouterPricingProvider(
            new OpenRouterOptions { BaseUrl = "https://openrouter.example/api/v1" },
            new HttpClient(new CatalogHandler()));

        var prices = (await provider.GetAllPricingAsync(TestContext.Current.CancellationToken))
            .ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain("missing-price", prices.Keys);
        Assert.DoesNotContain("malformed-price", prices.Keys);
        Assert.Equal((0m, 0m),
            (prices["openrouter/free"].PricePer1MInput, prices["openrouter/free"].PricePer1MOutput));
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        public string? PathAndQuery { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            PathAndQuery = request.RequestUri!.PathAndQuery;
            const string body = """
            {
              "data": [
                {
                  "id": "vendor/chat-model", "name": "Chat Model", "pricing": {
                    "prompt": "0.000001", "completion": "0.000004",
                    "input_cache_read": "0.0000001", "input_cache_write": "0.0000005",
                    "overrides": [{
                      "min_prompt_tokens": 200000, "prompt": "0.000002", "completion": "0.000008",
                      "input_cache_read": "0.0000002", "input_cache_write": "0.000001"
                    }]
                  }
                },
                { "id": "vendor/embedding-model", "name": "Embedding Model", "pricing": { "prompt": "0.00000002", "completion": "0" } },
                { "id": "missing-price", "name": "Missing", "pricing": { "completion": "0.000001" } },
                { "id": "malformed-price", "name": "Malformed", "pricing": { "prompt": "free-ish", "completion": "0" } }
              ]
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
