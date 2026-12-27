using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Lari.AI.Providers.Anthropic.Pricing;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// Cache modes, TTLs, breakpoints, minimum lengths and the one-hour price. Usage shapes follow
/// https://platform.claude.com/docs/en/build-with-claude/prompt-caching.
/// </summary>
public sealed class AnthropicPromptCachingModesTests
{
    private const string Ok = """{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}""";

    private static AITool[] Tools() => [AIFunctionFactory.Create(() => "a", "first"), AIFunctionFactory.Create(() => "b", "second")];

    private static async Task<(JsonDocument Body, ChatResponse Response)> Send(AnthropicOptions options, ChatMessage[] messages, bool withTools = true, string response = Ok, ILogger? logger = null)
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") });
        options.ApiKey = "k";
        if (string.IsNullOrEmpty(options.Model)) options.Model = "claude-haiku-5-5";
        using var client = new AnthropicChatClient(options, new HttpClient(handler), ownsClient: true, catalog: null, logger);
        var result = await client.GetResponseAsync(messages, withTools ? new ChatOptions { Tools = Tools() } : null, TestContext.Current.CancellationToken);
        body = handler.Requests.Single().Body;
        return (JsonDocument.Parse(body), result);
    }

    private static ChatMessage[] Conversation() => [new ChatMessage(ChatRole.System, "sys"), new ChatMessage(ChatRole.User, "hi")];

    [Fact]
    public async Task DefaultsStillSendExactlyTheSameBodyAsBefore()
    {
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true }, Conversation());
        using var _b = body;

        Assert.Equal("""{"type":"ephemeral"}""", body.RootElement.GetProperty("cache_control").GetRawText());
        Assert.Equal("sys", body.RootElement.GetProperty("system").GetString());
        Assert.False(body.RootElement.GetProperty("tools")[1].TryGetProperty("cache_control", out _));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task TheModuleFactoryCachesByDefaultAndCanBeSwitchedOff(string? setting, bool cached)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Ok, Encoding.UTF8, "application/json") });
        var factory = new AnthropicChatClientFactory(new SingleClientFactory(handler));
        var config = new Dictionary<string, string> { ["ApiKey"] = "k", ["Model"] = "claude-haiku-5-5" };
        if (setting is not null) config["PromptCaching"] = setting;
        using var client = factory.CreateClient(factory.ModuleName, config);

        await client.GetResponseAsync(Conversation(), cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Requests.Single().Body);
        Assert.Equal(cached, body.RootElement.TryGetProperty("cache_control", out _));
    }

    [Theory]
    [InlineData(AnthropicCacheMode.Automatic)]
    [InlineData(AnthropicCacheMode.Explicit)]
    public async Task ARequestCanAskNotToWriteTheCache(AnthropicCacheMode mode)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Ok, Encoding.UTF8, "application/json") });
        using var client = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5", PromptCaching = true, CacheMode = mode },
            new HttpClient(handler), ownsClient: true, catalog: null, logger: null);

        await client.GetResponseAsync(Conversation(), new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatRequestOptions.PromptCaching] = false }
        }, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("cache_control", handler.Requests.Single().Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneHourTtlAddsTheTtlInAutomaticMode()
    {
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true, CacheTtl = AnthropicCacheTtl.OneHour }, Conversation());
        using var _b = body;

        Assert.Equal("""{"type":"ephemeral","ttl":"1h"}""", body.RootElement.GetProperty("cache_control").GetRawText());
    }

    [Fact]
    public async Task ExplicitModePutsTheBreakpointOnTheLastSystemBlockAndOptionallyTheLastTool()
    {
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true, CacheMode = AnthropicCacheMode.Explicit, CacheTtl = AnthropicCacheTtl.OneHour, CacheTools = true }, Conversation());
        using var _b = body;

        Assert.False(body.RootElement.TryGetProperty("cache_control", out _));
        var system = body.RootElement.GetProperty("system");
        Assert.Equal("sys", system[0].GetProperty("text").GetString());
        Assert.Equal("""{"type":"ephemeral","ttl":"1h"}""", system[0].GetProperty("cache_control").GetRawText());
        Assert.False(body.RootElement.GetProperty("tools")[0].TryGetProperty("cache_control", out _));
        Assert.Equal("1h", body.RootElement.GetProperty("tools")[1].GetProperty("cache_control").GetProperty("ttl").GetString());
    }

    [Fact]
    public async Task ExplicitModeWithFiveMinuteDefaultsOmitsTheTtl()
    {
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true, CacheMode = AnthropicCacheMode.Explicit }, Conversation());
        using var _b = body;

        Assert.Equal("""{"type":"ephemeral"}""", body.RootElement.GetProperty("system")[0].GetProperty("cache_control").GetRawText());
        Assert.False(body.RootElement.GetProperty("tools")[1].TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task AMessageBreakpointLandsOnTheLastBlockOfThatMessage()
    {
        var flagged = new ChatMessage(ChatRole.User, [new TextContent("one"), new TextContent("two")])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.anthropic.cache_breakpoint"] = "5m" }
        };
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true, CacheMode = AnthropicCacheMode.Explicit, CacheTtl = AnthropicCacheTtl.FiveMinutes },
            [new ChatMessage(ChatRole.System, "sys"), flagged, new ChatMessage(ChatRole.Assistant, "a"), new ChatMessage(ChatRole.User, "again")]);
        using var _b = body;

        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.False(content[0].TryGetProperty("cache_control", out _));
        Assert.Equal("ephemeral", content[1].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("two", content[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task MessageBreakpointsAreIgnoredOutsideExplicitMode()
    {
        var flagged = new ChatMessage(ChatRole.User, "one")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.anthropic.cache_breakpoint"] = "5m" }
        };
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true }, [flagged]);
        using var _b = body;

        Assert.False(body.RootElement.GetProperty("messages")[0].GetProperty("content")[0].TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task MoreThanFourBreakpointsFailLocallyWithNoRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "k", Model = "m", PromptCaching = true, CacheMode = AnthropicCacheMode.Explicit, CacheTools = true }, new HttpClient(handler));
        ChatMessage Flagged(string text) => new(ChatRole.User, text)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.anthropic.cache_breakpoint"] = "5m" }
        };

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "sys"), Flagged("a"), Flagged("b"), Flagged("c")],
            new ChatOptions { Tools = Tools() }, TestContext.Current.CancellationToken));

        Assert.Equal("too_many_cache_breakpoints", error.Data["anthropic.error_code"]);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AOneHourBreakpointAfterAFiveMinuteOneFailsLocally()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "k", Model = "m", PromptCaching = true, CacheMode = AnthropicCacheMode.Explicit }, new HttpClient(handler));
        var oneHour = new ChatMessage(ChatRole.User, "a")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.anthropic.cache_breakpoint"] = "1h" }
        };

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "sys"), oneHour], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("cache_ttl_order", error.Data["anthropic.error_code"]);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UnsupportedGatewaysGetNoCacheControlAndOneLogLine()
    {
        var logger = new ListLogger();
        var (body, _) = await Send(new AnthropicOptions { PromptCaching = true, CacheControlSupported = false, CacheMode = AnthropicCacheMode.Explicit, CacheTools = true }, Conversation(), logger: logger);
        using var _b = body;

        Assert.DoesNotContain("cache_control", body.RootElement.GetRawText());
        Assert.Equal("sys", body.RootElement.GetProperty("system").GetString());
        Assert.NotEmpty(logger.Messages);
    }

    [Fact]
    public async Task ZeroCacheTokensWithCachingOnMarkTheResponseAsInactive()
    {
        var (body, response) = await Send(new AnthropicOptions { PromptCaching = true }, Conversation());
        using var _b = body;
        var (body2, off) = await Send(new AnthropicOptions(), Conversation());
        using var _b2 = body2;
        const string active = """{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":900}}""";
        var (body3, read) = await Send(new AnthropicOptions { PromptCaching = true }, Conversation(), response: active);
        using var _b3 = body3;

        Assert.Equal("below_minimum_or_changed_prefix", response.AdditionalProperties!["lari.anthropic.cache_inactive"]);
        Assert.Null(off.AdditionalProperties);
        Assert.Null(read.AdditionalProperties);
    }

    [Fact]
    public async Task AStreamWithZeroCacheTokensIsFlaggedOnTheFinishAndUsageUpdates()
    {
        var stream = """
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":5,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"output_tokens":1}}}

            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

            data: {"type":"message_stop"}


            """;
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") });
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5", PromptCaching = true }, new HttpClient(handler));
        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.Equal("below_minimum_or_changed_prefix", updates.Single(u => u.FinishReason is not null).AdditionalProperties!["lari.anthropic.cache_inactive"]);
        Assert.Equal("below_minimum_or_changed_prefix", updates.Last().AdditionalProperties!["lari.anthropic.cache_inactive"]);
    }

    [Fact]
    public async Task AShortPromptOnARuleTableModelLogsTheMinimumHintOnceAnUnknownModelNever()
    {
        var logger = new ListLogger();
        var model = "claude-haiku-5-5-" + Guid.NewGuid().ToString("N");
        var (b1, _) = await Send(new AnthropicOptions { PromptCaching = true, Model = model }, Conversation(), logger: logger);
        var (b2, _) = await Send(new AnthropicOptions { PromptCaching = true, Model = model }, Conversation(), logger: logger);
        var unknownLogger = new ListLogger();
        var (b3, _) = await Send(new AnthropicOptions { PromptCaching = true, Model = "claude-unknown-9" }, Conversation(), logger: unknownLogger);
        b1.Dispose(); b2.Dispose(); b3.Dispose();

        Assert.Single(logger.Messages, m => m.Contains("512-token minimum"));
        Assert.DoesNotContain(unknownLogger.Messages, m => m.Contains("minimum"));
    }

    [Theory]
    [InlineData("claude-fable-5-2", 512)]
    [InlineData("claude-opus-5-5", 512)]
    [InlineData("claude-opus-5", 512)]
    [InlineData("claude-sonnet-5-5", 512)]
    [InlineData("claude-haiku-5-5", 512)]
    [InlineData("claude-sonnet-5", 1024)]
    [InlineData("claude-sonnet-4-5-20250929", 1024)]
    [InlineData("claude-opus-4-8", 1024)]
    [InlineData("claude-opus-4-1-20250805", 1024)]
    [InlineData("claude-opus-4-20250514", 1024)]
    [InlineData("claude-opus-4-7", 2048)]
    [InlineData("claude-opus-4-6", 4096)]
    [InlineData("claude-opus-4-5-20251101", 4096)]
    [InlineData("claude-haiku-4-5-20251001", 4096)]
    public void TheCacheRulesTableHoldsTheDocumentedMinimums(string model, int minimum)
        => Assert.Equal(minimum, AnthropicCacheRules.MinimumCacheableTokens(model));

    [Fact]
    public void UnknownModelsHaveNoKnownMinimum()
        => Assert.Null(AnthropicCacheRules.MinimumCacheableTokens("claude-brand-new"));

    [Fact]
    public async Task TheSeedPricesOneHourWritesAtTwiceTheInputPriceAndAnOverrideWins()
    {
        var provider = new AnthropicPricingProvider(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:anthropic:Pricing:custom-model:Input"] = "3",
            ["Modules:anthropic:Pricing:custom-model:Output"] = "15",
            ["Modules:anthropic:Pricing:custom-two:Input"] = "3",
            ["Modules:anthropic:Pricing:custom-two:Output"] = "15",
            ["Modules:anthropic:Pricing:custom-two:CacheWrite1h"] = "5.5"
        }).Build());

        var haiku = (await provider.GetPricingAsync("claude-haiku-5-5", TestContext.Current.CancellationToken))!;
        var opus = (await provider.GetPricingAsync("claude-opus-5-5", TestContext.Current.CancellationToken))!;

        Assert.Equal(0.20m, haiku.PricePer1MCacheWrite1h);
        Assert.Equal(1.00m, haiku.Tiers!.Single().PricePer1MCacheWrite1h);
        Assert.Equal(8m, opus.PricePer1MCacheWrite1h);
        Assert.Equal(6m, (await provider.GetPricingAsync("custom-model", TestContext.Current.CancellationToken))!.PricePer1MCacheWrite1h);
        Assert.Equal(5.5m, (await provider.GetPricingAsync("custom-two", TestContext.Current.CancellationToken))!.PricePer1MCacheWrite1h);
        Assert.All(await provider.GetAllPricingAsync(TestContext.Current.CancellationToken), price => Assert.NotNull(price.PricePer1MCacheWrite1h));
    }

    [Fact]
    public async Task OneHourWritesArePricedWithTheOneHourRateAndTheRestAtTheFiveMinuteRate()
    {
        var pricing = (await new AnthropicPricingProvider(new ConfigurationBuilder().Build()).GetPricingAsync("claude-opus-5-5", TestContext.Current.CancellationToken))!;

        // 1,000,000 tokens written: 400,000 with the one-hour TTL (8.00 per 1M), 600,000 with the five-minute TTL (5.00 per 1M).
        var cost = new DefaultCostCalculator().Calculate(new TokenUsage(0, 0, CacheWriteTokens: 1_000_000, CacheWrite1hTokens: 400_000), pricing);

        Assert.Equal(0.4m * 8m + 0.6m * 5m, cost);
    }

    [Fact]
    public void OneHourWritesWithoutAOneHourPriceFallBackToTheFiveMinuteRateAndWarnOnce()
    {
        var logger = new ListLogger();
        var model = "no-1h-" + Guid.NewGuid().ToString("N");
        var pricing = new ModelPricing(model, 4m, 20m, 0.4m, 5m);
        var calculator = new DefaultCostCalculator(new TypedLogger(logger));

        var first = calculator.Calculate(new TokenUsage(0, 0, CacheWriteTokens: 1_000_000, CacheWrite1hTokens: 1_000_000), pricing);
        calculator.Calculate(new TokenUsage(0, 0, CacheWriteTokens: 1_000_000, CacheWrite1hTokens: 1_000_000), pricing);

        Assert.Equal(5m, first);
        Assert.Single(logger.Messages, m => m.Contains(model));
    }

    [Fact]
    public async Task TheHaikuTierUsesItsOwnOneHourPrice()
    {
        var pricing = (await new AnthropicPricingProvider(new ConfigurationBuilder().Build()).GetPricingAsync("claude-haiku-5-5", TestContext.Current.CancellationToken))!;

        var cost = new DefaultCostCalculator().Calculate(new TokenUsage(100_000, 0, CacheWriteTokens: 1_000_000, CacheWrite1hTokens: 1_000_000), pricing);

        // Above 100,000 prompt tokens the whole call is priced at the higher tier: input 0.50, one-hour write 1.00.
        Assert.Equal(0.1m * 0.50m + 1m * 1.00m, cost);
    }

    [Fact]
    public void TokenUsageSumsKeepTheOneHourPart()
    {
        var sum = new TokenUsage(1, 1, 0, 10, 0, 4) + new TokenUsage(1, 1, 0, 5, 0, 1);

        Assert.Equal(15, sum.CacheWriteTokens);
        Assert.Equal(5, sum.CacheWrite1hTokens);
    }

    private sealed class TypedLogger(ListLogger inner) : ILogger<DefaultCostCalculator>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
