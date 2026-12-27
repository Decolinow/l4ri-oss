using Lari.AI.Providers.Amazon.Pricing;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Pricing;

/// <summary>
/// Tests <see cref="BedrockPricingProvider.ParseBedrockEntries"/> against a
/// fixed fixture shaped like LiteLLM's
/// <c>model_prices_and_context_window.json</c>, so no network call is
/// needed to verify the filtering/conversion logic.
/// </summary>
public sealed class BedrockPricingProviderTests
{
    private const string OfficialPriceListFixture = """
        {
          "products": {
            "nova-input": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-input",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Input tokens", "usagetype": "USE1-NovaMicro-input-tokens" }
            },
            "nova-output": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-output",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Output tokens", "usagetype": "USE1-NovaMicro-output-tokens" }
            },
            "nova-cache-read": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-cache-read",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Prompt cache read input tokens", "usagetype": "USE1-NovaMicro-cache-read-input-token-count" }
            },
            "nova-cache-write": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-cache-write",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Prompt cache write input tokens", "usagetype": "USE1-NovaMicro-cache-write-input-token-count" }
            },
            "nova-batch": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-batch",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Input tokens", "usagetype": "USE1-NovaMicro-input-tokens-batch" }
            },
            "nova-flex": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-flex",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Input tokens flex", "usagetype": "USE1-NovaMicro-input-tokens-flex" }
            },
            "nova-priority": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-priority",
              "attributes": { "model": "Nova Micro", "regionCode": "us-east-1", "inferenceType": "Output tokens priority", "usagetype": "USE1-NovaMicro-output-tokens-priority" }
            },
            "nova-wrong-region": {
              "productFamily": "Amazon Bedrock",
              "sku": "nova-wrong-region",
              "attributes": { "model": "Nova Micro", "regionCode": "eu-west-1", "inferenceType": "Input tokens", "usagetype": "EUW1-NovaMicro-input-tokens" }
            },
            "titan-embed-input": {
              "productFamily": "Amazon Bedrock",
              "sku": "titan-embed-input",
              "attributes": { "model": "Titan Embed Text V2", "regionCode": "us-east-1", "inferenceType": "Input tokens", "usagetype": "USE1-TitanEmbedTextV2-input-tokens" }
            }
          },
          "terms": {
            "OnDemand": {
              "nova-input": { "rate": { "priceDimensions": { "input": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.000035" } } } } },
              "nova-output": { "rate": { "priceDimensions": { "output": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.00014" } } } } },
              "nova-cache-read": { "rate": { "priceDimensions": { "cache": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.00000875" } } } } },
              "nova-cache-write": { "rate": { "priceDimensions": { "cache": { "unit": "1K tokens", "pricePerUnit": { "USD": "0" } } } } },
              "nova-batch": { "rate": { "priceDimensions": { "input": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.0000175" } } } } },
              "nova-flex": { "rate": { "priceDimensions": { "input": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.00001" } } } } },
              "nova-priority": { "rate": { "priceDimensions": { "output": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.0003" } } } } },
              "nova-wrong-region": { "rate": { "priceDimensions": { "input": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.00001" } } } } },
              "titan-embed-input": { "rate": { "priceDimensions": { "input": { "unit": "1K tokens", "pricePerUnit": { "USD": "0.00002" } } } } }
            }
          }
        }
        """;

    private static Dictionary<string, LiteLlmModelEntry> Fixture() => new()
    {
        ["anthropic.claude-3-5-sonnet-20241022-v2:0"] = new LiteLlmModelEntry
        {
            LitellmProvider = "bedrock",
            Mode = "chat",
            InputCostPerToken = 0.000003m,
            OutputCostPerToken = 0.000015m,
            CacheReadInputTokenCost = 0.0000003m
        },
        ["amazon.nova-lite-v1:0"] = new LiteLlmModelEntry
        {
            LitellmProvider = "bedrock_converse",
            Mode = "chat",
            InputCostPerToken = 0.00000006m,
            OutputCostPerToken = 0.00000024m
        },
        ["amazon.titan-embed-text-v1"] = new LiteLlmModelEntry
        {
            LitellmProvider = "bedrock",
            Mode = "embedding",
            InputCostPerToken = 0.0000001m,
            OutputCostPerToken = 0m
        },
        ["gpt-4o"] = new LiteLlmModelEntry
        {
            LitellmProvider = "openai",
            Mode = "chat",
            InputCostPerToken = 0.0000025m,
            OutputCostPerToken = 0.00001m
        },
        ["anthropic.claude-instant-v1"] = new LiteLlmModelEntry
        {
            LitellmProvider = "bedrock",
            Mode = "chat",
            InputCostPerToken = null,
            OutputCostPerToken = null
        }
    };

    [Fact]
    public void ParseBedrockEntries_IncludesChatAndEmbeddingModesForBedrockProviders()
    {
        var pricing = BedrockPricingProvider.ParseBedrockEntries(Fixture()).ToList();

        Assert.Equal(3, pricing.Count);
        Assert.Contains(pricing, p => p.ModelName == "anthropic.claude-3-5-sonnet-20241022-v2:0");
        Assert.Contains(pricing, p => p.ModelName == "amazon.nova-lite-v1:0");
        Assert.Contains(pricing, p => p.ModelName == "amazon.titan-embed-text-v1" && p.PricePer1MInput == 0.1m);
        Assert.DoesNotContain(pricing, p => p.ModelName == "gpt-4o");
        Assert.DoesNotContain(pricing, p => p.ModelName == "anthropic.claude-instant-v1");
    }

    [Fact]
    public void ParseBedrockEntries_ConvertsPerTokenCostToPer1MAndKeepsCacheRead()
    {
        var pricing = BedrockPricingProvider.ParseBedrockEntries(Fixture())
            .Single(p => p.ModelName == "anthropic.claude-3-5-sonnet-20241022-v2:0");

        Assert.Equal(3.000m, pricing.PricePer1MInput);
        Assert.Equal(15.000m, pricing.PricePer1MOutput);
        Assert.Equal(0.300m, pricing.PricePer1MCacheRead);
        Assert.Equal("USD", pricing.Currency);
    }

    [Fact]
    public void ParseBedrockEntries_WhenCacheReadIsAbsent_LeavesItNull()
    {
        var pricing = BedrockPricingProvider.ParseBedrockEntries(Fixture())
            .Single(p => p.ModelName == "amazon.nova-lite-v1:0");

        Assert.Null(pricing.PricePer1MCacheRead);
    }

    [Fact]
    public void ParseOfficialPriceList_UsesRegionalStandardTokenRatesAndEmbeddingPrices()
    {
        var models = new[]
        {
            new BedrockPricingModelInfo("amazon.nova-micro-v1:0", "Nova Micro", SupportsTextOutput: true, SupportsEmbeddings: false),
            new BedrockPricingModelInfo("amazon.titan-embed-text-v2:0", "Titan Embed Text V2", SupportsTextOutput: false, SupportsEmbeddings: true)
        };

        var pricing = BedrockPricingProvider.ParseOfficialPriceList(
                OfficialPriceListFixture,
                models,
                "us-east-1")
            .ToDictionary(item => item.ModelName);

        Assert.Equal(0.035m, pricing["amazon.nova-micro-v1:0"].PricePer1MInput);
        Assert.Equal(0.14m, pricing["amazon.nova-micro-v1:0"].PricePer1MOutput);
        Assert.Equal(0.00875m, pricing["amazon.nova-micro-v1:0"].PricePer1MCacheRead);
        Assert.Equal(0m, pricing["amazon.nova-micro-v1:0"].PricePer1MCacheWrite);
        Assert.Equal(0.02m, pricing["amazon.titan-embed-text-v2:0"].PricePer1MInput);
        Assert.Equal(0m, pricing["amazon.titan-embed-text-v2:0"].PricePer1MOutput);
        Assert.DoesNotContain("us.amazon.nova-micro-v1:0", pricing.Keys);
    }

    [Fact]
    public void ParseOfficialPriceList_DoesNotApplyAnotherRegionsPrices()
    {
        var models = new[]
        {
            new BedrockPricingModelInfo("amazon.nova-micro-v1:0", "Nova Micro", SupportsTextOutput: true, SupportsEmbeddings: false)
        };

        var pricing = BedrockPricingProvider.ParseOfficialPriceList(
            OfficialPriceListFixture,
            models,
            "eu-west-1");

        Assert.Empty(pricing);
    }

    [Fact]
    public void OfficialSeedIncludesRegionalAnthropicProfilesAndScopesAmazonRates()
    {
        var defaultRegion = BedrockPricingProvider.BuildOfficialSeedPricing("us-east-1").ToDictionary(item => item.ModelName);
        var otherRegion = BedrockPricingProvider.BuildOfficialSeedPricing("eu-west-1").ToDictionary(item => item.ModelName);

        Assert.Equal(0.02m, defaultRegion["amazon.titan-embed-text-v2:0"].PricePer1MInput);
        Assert.Equal(0.06m, defaultRegion["amazon.nova-lite-v1:0"].PricePer1MInput);
        Assert.False(otherRegion.ContainsKey("amazon.nova-lite-v1:0"));
        Assert.Equal(4.40m, otherRegion["us.anthropic.claude-opus-5-5"].PricePer1MInput);
        Assert.Equal(4m, otherRegion["global.anthropic.claude-opus-5-5"].PricePer1MInput);
    }

    [Fact]
    public void AnthropicBedrockSeedsIncludeCacheAndHaikuLongContextRates()
    {
        var pricing = BedrockPricingProvider.BuildOfficialSeedPricing("us-east-1")
            .ToDictionary(item => item.ModelName);
        var globalHaiku = pricing["global.anthropic.claude-haiku-5-5"];
        var regionalHaiku = pricing["us.anthropic.claude-haiku-5-5"];
        var regionalLongContext = Assert.Single(regionalHaiku.Tiers!);

        Assert.Equal(0.01m, globalHaiku.PricePer1MCacheRead);
        Assert.Equal(0.125m, globalHaiku.PricePer1MCacheWrite);
        Assert.Equal(0.11m, regionalHaiku.PricePer1MInput);
        Assert.Equal(0.55m, regionalLongContext.PricePer1MInput);
        Assert.Equal(2.75m, regionalLongContext.PricePer1MOutput);
        Assert.Equal(0.055m, regionalLongContext.PricePer1MCacheRead);
    }

    [Fact]
    public void AnthropicBedrockSeedsUseGovCloudRatesAndOnlyExposeOpus41UsProfile()
    {
        var gov = BedrockPricingProvider.BuildOfficialSeedPricing("us-gov-east-1")
            .ToDictionary(item => item.ModelName);
        var commercial = BedrockPricingProvider.BuildOfficialSeedPricing("us-east-1")
            .ToDictionary(item => item.ModelName);

        Assert.Equal(9.60m, gov["us.anthropic.claude-fable-5-2"].PricePer1MInput);
        Assert.Equal(9.60m, gov["global.anthropic.claude-fable-5-2"].PricePer1MInput);
        Assert.Equal(15m, commercial["us.anthropic.claude-opus-4-1-20250805-v1:0"].PricePer1MInput);
        Assert.DoesNotContain("anthropic.claude-opus-4-1-20250805-v1:0", commercial.Keys);
        Assert.DoesNotContain("global.anthropic.claude-opus-4-1-20250805-v1:0", commercial.Keys);
    }

    [Fact]
    public async Task AnOfficialPriceListOverTheDownloadLimitIsNotParsed()
    {
        // A price the bundled seeds do not have, so it can only come from the download.
        var list = OfficialPriceListFixture.Replace("0.000035", "0.000099", StringComparison.Ordinal);

        async Task<decimal> InputPriceAsync(long limit)
        {
            using var http = new HttpClient(new FixedBodyHandler(list));
            var provider = new BedrockPricingProvider(
                http,
                "eu-central-1",
                _ => Task.FromResult<IReadOnlyList<BedrockPricingModelInfo>>(
                    [new BedrockPricingModelInfo("amazon.nova-micro-v1:0", "Nova Micro", true, false)]))
            { MaxDownloadBytes = limit };
            var prices = await provider.GetAllPricingAsync(TestContext.Current.CancellationToken);
            return prices.FirstOrDefault(price => price.ModelName == "amazon.nova-micro-v1:0")?.PricePer1MInput ?? 0m;
        }

        list = list.Replace("\"regionCode\": \"us-east-1\"", "\"regionCode\": \"eu-central-1\"", StringComparison.Ordinal);

        Assert.Equal(0.099m, await InputPriceAsync(1_000_000));
        Assert.NotEqual(0.099m, await InputPriceAsync(200));
    }

    private sealed class FixedBodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
