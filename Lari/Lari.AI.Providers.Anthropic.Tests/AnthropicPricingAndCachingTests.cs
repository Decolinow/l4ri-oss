using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Pricing;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicPricingAndCachingTests
{
    private static AnthropicPricingProvider Provider(Dictionary<string, string?> values)
        => new(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Fact]
    public async Task CacheRatesDefaultToDocumentedMultipliersAndExplicitValuesWin()
    {
        var provider = Provider(new()
        {
            ["Modules:anthropic:Pricing:model-a:Input"] = "3",
            ["Modules:anthropic:Pricing:model-a:Output"] = "15",
            ["Modules:anthropic:Pricing:model-b:Input"] = "1",
            ["Modules:anthropic:Pricing:model-b:Output"] = "5",
            ["Modules:anthropic:Pricing:model-b:CacheRead"] = "0.2",
            ["Modules:anthropic:Pricing:model-b:CacheWrite"] = "2"
        });

        var a = await provider.GetPricingAsync("MODEL-A", TestContext.Current.CancellationToken);
        Assert.Equal(0.3m, a!.PricePer1MCacheRead);
        Assert.Equal(3.75m, a.PricePer1MCacheWrite);
        var b = await provider.GetPricingAsync("model-b", TestContext.Current.CancellationToken);
        Assert.Equal((0.2m, 2m), (b!.PricePer1MCacheRead!.Value, b.PricePer1MCacheWrite!.Value));
        Assert.Equal("anthropic", provider.ProviderName);
    }

    [Fact]
    public async Task BuiltInOfficialPricesAreAvailableAndUnknownOrIncompleteModelsStayUnpriced()
    {
        var provider = Provider(new()
        {
            ["Modules:anthropic:Pricing:partial:Input"] = "3",
            ["Modules:anthropic:Pricing:bad:Input"] = "x",
            ["Modules:anthropic:Pricing:bad:Output"] = "1",
            ["Modules:anthropic:Pricing:claude-fable-5-1:Input"] = "8",
            ["Modules:anthropic:Pricing:claude-fable-5-1:Output"] = "40"
        });
        Assert.Null(await provider.GetPricingAsync("partial", TestContext.Current.CancellationToken));
        Assert.Null(await provider.GetPricingAsync("bad", TestContext.Current.CancellationToken));
        Assert.Null(await provider.GetPricingAsync("unknown", TestContext.Current.CancellationToken));
        var seeded = await provider.GetPricingAsync("claude-sonnet-5-5", TestContext.Current.CancellationToken);
        Assert.NotNull(seeded);
        Assert.Equal((2m, 10m, 0.1m, 2.5m), (seeded.PricePer1MInput, seeded.PricePer1MOutput, seeded.PricePer1MCacheRead, seeded.PricePer1MCacheWrite));
        var overridden = await provider.GetPricingAsync("claude-fable-5-1", TestContext.Current.CancellationToken);
        Assert.Equal((8m, 40m, 0.25m, 12.50m),
            (overridden!.PricePer1MInput, overridden.PricePer1MOutput,
                overridden.PricePer1MCacheRead, overridden.PricePer1MCacheWrite));
        Assert.NotEmpty(await provider.GetAllPricingAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CostCountsEachUsageComponentOnceAtItsOwnRate()
    {
        var provider = Provider(new()
        {
            ["Modules:anthropic:Pricing:m:Input"] = "10",
            ["Modules:anthropic:Pricing:m:Output"] = "20"
        });
        var pricing = (await provider.GetPricingAsync("m", TestContext.Current.CancellationToken))!;

        // 1M fresh input + 1M output + 1M cache read (1.0) + 1M cache write (12.5).
        var cost = new DefaultCostCalculator().Calculate(new TokenUsage(1_000_000, 1_000_000, 1_000_000, 1_000_000), pricing);

        Assert.Equal(10m + 20m + 1m + 12.5m, cost);
    }

    [Fact]
    public async Task AddAnthropicRegistersAConfiguredPricingProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:anthropic:Pricing:m:Input"] = "2",
            ["Modules:anthropic:Pricing:m:Output"] = "4"
        }).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        services.AddAnthropic();
        using var provider = services.BuildServiceProvider();

        var pricing = Assert.Single(provider.GetServices<Lari.AI.Core.Providers.Ports.IPricingProvider>());
        Assert.Equal(2m, (await pricing.GetPricingAsync("m", TestContext.Current.CancellationToken))!.PricePer1MInput);
    }

    [Fact]
    public async Task PromptCachingUsesAnthropicsAutomaticPrefixBreakpointOnlyWhenEnabled()
    {
        var tools = new AITool[]
        {
            AIFunctionFactory.Create(() => "a", "first"),
            AIFunctionFactory.Create(() => "b", "second")
        };
        var messages = new[] { new ChatMessage(ChatRole.System, "sys"), new ChatMessage(ChatRole.User, "hi") };

        var off = await SendAsync(new AnthropicOptions { ApiKey = "k", Model = "m" }, messages, tools);
        Assert.Equal(JsonValueKind.String, off.GetProperty("system").ValueKind);
        Assert.DoesNotContain("cache_control", off.GetRawText());

        var on = await SendAsync(new AnthropicOptions { ApiKey = "k", Model = "m", PromptCaching = true }, messages, tools);
        Assert.Equal("ephemeral", on.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("sys", on.GetProperty("system").GetString());
        Assert.False(on.GetProperty("tools")[0].TryGetProperty("cache_control", out _));
        Assert.False(on.GetProperty("tools")[1].TryGetProperty("cache_control", out _));
    }

    private static async Task<JsonElement> SendAsync(AnthropicOptions options, ChatMessage[] messages, AITool[] tools)
    {
        var handler = new CapturingHandler();
        using var client = new AnthropicChatClient(options, new HttpClient(handler));
        await client.GetResponseAsync(messages, new ChatOptions { Tools = tools }, TestContext.Current.CancellationToken);
        return JsonDocument.Parse(handler.Body!).RootElement.Clone();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"m","model":"m","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
