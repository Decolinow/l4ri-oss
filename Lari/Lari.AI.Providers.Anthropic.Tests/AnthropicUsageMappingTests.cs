using System.Net;
using System.Text;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// Usage mapping with real-shape payloads (https://platform.claude.com/docs/en/build-with-claude/prompt-caching
/// and https://platform.claude.com/docs/en/api/messages/create: usage with cache_creation, service_tier, inference_geo).
/// </summary>
public sealed class AnthropicUsageMappingTests
{
    private static AnthropicChatClient Client(string body, string contentType, ILogger? logger = null)
        => new(new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5", MaxRetries = 0 },
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType)
            })), ownsClient: true, catalog: null, logger);

    private static async Task<List<ChatResponseUpdate>> Collect(AnthropicChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);
        return updates;
    }

    private static string Stream(string deltaUsage) => """
        data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":25,"cache_creation_input_tokens":100,"cache_read_input_tokens":0,"cache_creation":{"ephemeral_5m_input_tokens":80,"ephemeral_1h_input_tokens":20},"output_tokens":1,"service_tier":"standard","inference_geo":"us"}}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":__DELTA__}

        data: {"type":"message_stop"}


        """.Replace("__DELTA__", deltaUsage);

    [Fact]
    public async Task TheCacheSplitOfMessageStartSurvivesADeltaThatCarriesOnlyTheTotal()
    {
        using var client = Client(Stream("""{"output_tokens":12,"cache_creation_input_tokens":100}"""), "text/event-stream");

        var usage = (await Collect(client)).SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;

        Assert.Equal(100, usage.AdditionalCounts!["cache_write_input_tokens"]);
        Assert.Equal(80, usage.AdditionalCounts["cache_write_5m_input_tokens"]);
        Assert.Equal(20, usage.AdditionalCounts["cache_write_1h_input_tokens"]);
        Assert.Equal(12, usage.OutputTokenCount);
    }

    [Fact]
    public async Task ADeltaTotalThatNoLongerFitsTheCarriedSplitDropsIt()
    {
        using var client = Client(Stream("""{"output_tokens":12,"cache_creation_input_tokens":50}"""), "text/event-stream");

        var usage = (await Collect(client)).SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;

        Assert.Equal(50, usage.AdditionalCounts!["cache_write_input_tokens"]);
        Assert.False(usage.AdditionalCounts.ContainsKey("cache_write_5m_input_tokens"));
        Assert.False(usage.AdditionalCounts.ContainsKey("cache_write_1h_input_tokens"));
    }

    [Fact]
    public async Task ADeltaWithItsOwnSplitReplacesTheCarriedOne()
    {
        using var client = Client(Stream("""{"output_tokens":12,"cache_creation_input_tokens":100,"cache_creation":{"ephemeral_5m_input_tokens":100,"ephemeral_1h_input_tokens":0}}"""), "text/event-stream");

        var usage = (await Collect(client)).SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;

        Assert.Equal(100, usage.AdditionalCounts!["cache_write_5m_input_tokens"]);
        Assert.Equal(0, usage.AdditionalCounts["cache_write_1h_input_tokens"]);
    }

    [Fact]
    public async Task RoutingFactsAreExposedOnTheStreamUsageAndFinishUpdatesAndLogged()
    {
        var logger = new ListLogger();
        using var client = Client(Stream("""{"output_tokens":12,"service_tier":"priority"}"""), "text/event-stream", logger);

        var updates = await Collect(client);

        var usageUpdate = updates.Last();
        var content = usageUpdate.Contents.OfType<UsageContent>().Single();
        Assert.Equal("priority", content.AdditionalProperties!["lari.anthropic.service_tier"]);
        Assert.Equal("us", content.AdditionalProperties["lari.anthropic.inference_geo"]);
        Assert.False(content.AdditionalProperties.ContainsKey("lari.anthropic.speed"));
        Assert.Equal("us", usageUpdate.AdditionalProperties!["lari.anthropic.inference_geo"]);
        Assert.Contains(logger.Messages, m => m.Contains("inference_geo us"));
    }

    [Fact]
    public async Task NonStreamingResponsesExposeTheRoutingFactsOnlyWhenReported()
    {
        const string reported = """
            {"id":"m","type":"message","role":"assistant","model":"claude-haiku-5-5","stop_reason":"end_turn","stop_sequence":null,"content":[{"type":"text","text":"ok"}],
             "usage":{"input_tokens":1,"output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"service_tier":"standard","inference_geo":"global","speed":"fast"}}
            """;
        const string silent = """
            {"id":"m","type":"message","role":"assistant","model":"claude-haiku-5-5","stop_reason":"end_turn","stop_sequence":null,"content":[{"type":"text","text":"ok"}],
             "usage":{"input_tokens":1,"output_tokens":1}}
            """;
        var logger = new ListLogger();
        using var withFacts = Client(reported, "application/json", logger);
        using var without = Client(silent, "application/json");

        var first = await withFacts.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);
        var second = await without.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("standard", first.AdditionalProperties!["lari.anthropic.service_tier"]);
        Assert.Equal("global", first.AdditionalProperties["lari.anthropic.inference_geo"]);
        Assert.Equal("fast", first.AdditionalProperties["lari.anthropic.speed"]);
        Assert.Null(second.AdditionalProperties);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("inference_geo"));
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
