using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicThinkingShapingTests
{
    private const string Ok = """{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private static readonly AnthropicModelCapabilities Claude5 = new()
    {
        ThinkingAdaptive = true,
        ThinkingEnabled = false,
        ThinkingDisabled = true,
        EffortLevels = new HashSet<string> { "low", "medium", "high" }
    };

    private static AnthropicChatClient Client(string model, AnthropicModelCapabilities? capabilities, Handler handler,
        Action<AnthropicOptions>? configure = null, ILogger? logger = null)
    {
        var options = new AnthropicOptions { ApiKey = "key", Model = model };
        configure?.Invoke(options);
        var cache = new AnthropicModelCatalogCache();
        if (capabilities is not null)
            cache.Store(AnthropicModelCatalogCache.KeyFor(options.BaseUrl, options.WorkspaceId, options.ApiKey),
                [new AnthropicCatalogModel(new LariModelInfo(model, model), capabilities)]);
        return new AnthropicChatClient(options, new HttpClient(handler), ownsClient: true, cache, logger);
    }

    private static JsonDocument Body(Handler handler) => JsonDocument.Parse(handler.Body!);

    private static Task<ChatResponse> Ask(AnthropicChatClient client, ChatOptions? options = null)
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ManualBudgetIsRejectedLocallyWhenTheModelDoesNotAcceptIt()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", Claude5, handler, o => o.ThinkingBudgetTokens = 2048);

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Equal("thinking_budget_unsupported", error.Data["anthropic.error_code"]);
        Assert.Contains("claude-haiku-5-5", error.Message);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task ManualBudgetIsSentWhenTheCapabilityIsTrueOrUnknown(bool? enabled)
    {
        var handler = new Handler(Ok);
        var caps = enabled is null ? null : new AnthropicModelCapabilities { ThinkingEnabled = enabled };
        using var client = Client("claude-sonnet-4-5", caps, handler, o => o.ThinkingBudgetTokens = 2048);

        await Ask(client, new ChatOptions { MaxOutputTokens = 8192 });

        using var body = Body(handler);
        Assert.Equal("enabled", body.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal(2048, body.RootElement.GetProperty("thinking").GetProperty("budget_tokens").GetInt32());
    }

    [Fact]
    public async Task UnknownModelsAreNeverRejectedLocally()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-brand-new", null, handler, o => o.ThinkingBudgetTokens = 2048);

        await Ask(client, new ChatOptions { MaxOutputTokens = 8192 });

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task LowEffortSendsAdaptiveThinkingAndTheEffort()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", Claude5, handler);

        var response = await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low } });

        using var body = Body(handler);
        Assert.Equal("""{"type":"adaptive"}""", body.RootElement.GetProperty("thinking").GetRawText());
        Assert.Equal("""{"effort":"low"}""", body.RootElement.GetProperty("output_config").GetRawText());
        Assert.Null(response.AdditionalProperties);
    }

    [Fact]
    public async Task AnEffortTheModelDoesNotAcceptIsClampedToTheNearestLowerLevel()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-sonnet-5-5", Claude5, handler);

        var response = await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh } });

        using var body = Body(handler);
        Assert.Equal("high", body.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("xhigh->high", response.AdditionalProperties!["lari.anthropic.effort_adjusted"]);
    }

    [Fact]
    public async Task EffortNoneSendsDisabledThinkingWhereSupportedOrUnknown()
    {
        foreach (var caps in new AnthropicModelCapabilities?[] { Claude5, null })
        {
            var handler = new Handler(Ok);
            using var client = Client("claude-haiku-5-5", caps, handler);

            await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

            using var body = Body(handler);
            Assert.Equal("""{"type":"disabled"}""", body.RootElement.GetProperty("thinking").GetRawText());
            Assert.False(body.RootElement.TryGetProperty("output_config", out _));
        }
    }

    [Fact]
    public async Task EffortNoneSendsNothingAndFlagsItWhereThinkingCannotBeDisabled()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-opus-5-5", new AnthropicModelCapabilities { ThinkingDisabled = false }, handler);

        var response = await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

        using var body = Body(handler);
        Assert.False(body.RootElement.TryGetProperty("thinking", out _));
        Assert.False(body.RootElement.TryGetProperty("output_config", out _));
        Assert.Equal(true, response.AdditionalProperties!["lari.anthropic.thinking_disabled_unsupported"]);
    }

    [Fact]
    public void TheRuleTableMarksTheModelsThatCannotDisableThinking()
    {
        Assert.False(AnthropicModelRules.For("claude-opus-5-5").ThinkingDisabled);
        Assert.False(AnthropicModelRules.For("claude-opus-5-5-20261101").ThinkingDisabled);
        Assert.False(AnthropicModelRules.For("claude-fable-5-2").ThinkingDisabled);
        Assert.Null(AnthropicModelRules.For("claude-haiku-5-5").ThinkingDisabled);
        Assert.Null(AnthropicModelRules.For("claude-unknown").ThinkingDisabled);
    }

    [Theory]
    [InlineData("claude-opus-5-5", false)]
    [InlineData("claude-fable-5-2", false)]
    [InlineData("claude-haiku-5-5", true)]
    [InlineData("claude-sonnet-4-5", true)]
    public async Task EffortNoneWithoutTheCachedListFollowsTheRuleTable(string model, bool sendsDisabled)
    {
        var handler = new Handler(Ok);
        using var client = Client(model, null, handler);

        await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

        using var body = Body(handler);
        Assert.Equal(sendsDisabled, body.RootElement.TryGetProperty("thinking", out _));
    }

    [Fact]
    public async Task EffortNoneLowersTheEffortWhereThinkingCannotBeDisabled()
    {
        var handler = new Handler(Ok);
        var capabilities = new AnthropicModelCapabilities
        {
            ThinkingDisabled = false,
            EffortLevels = new HashSet<string> { "medium", "high", "max" }
        };
        using var client = Client("claude-opus-5-5", capabilities, handler);

        var response = await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

        using var body = Body(handler);
        Assert.False(body.RootElement.TryGetProperty("thinking", out _));
        Assert.Equal("medium", body.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("medium", response.AdditionalProperties!["lari.anthropic.thinking_disabled_effort_lowered"]);
    }

    [Fact]
    public async Task DefaultEffortIsSentOnlyForModelsThatListIt()
    {
        var listed = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", Claude5, listed, o => o.DefaultEffort = "low"))
            await Ask(client);
        using (var body = Body(listed))
            Assert.Equal("low", body.RootElement.GetProperty("output_config").GetProperty("effort").GetString());

        var unlisted = new Handler(Ok);
        using (var client = Client("claude-old", new AnthropicModelCapabilities(), unlisted, o => o.DefaultEffort = "low"))
            await Ask(client);
        using (var body = Body(unlisted))
            Assert.False(body.RootElement.TryGetProperty("output_config", out _));

        var unset = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", Claude5, unset))
            await Ask(client);
        using (var body = Body(unset))
            Assert.False(body.RootElement.TryGetProperty("output_config", out _));
    }

    [Fact]
    public async Task NonStreamingThinkingOnlyMaxTokensStopIsFlaggedAsTruncatedByThinking()
    {
        // Claude 5 default display is "omitted": the thinking block has empty text and a signature
        // (https://platform.claude.com/docs/en/build-with-claude/thinking).
        var handler = new Handler("""
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","stop_reason":"max_tokens","stop_sequence":null,
             "content":[{"type":"thinking","thinking":"","signature":"sig-omitted"}],
             "usage":{"input_tokens":20,"output_tokens":64,"output_tokens_details":{"thinking_tokens":64}}}
            """);
        using var client = Client("claude-haiku-5-5", Claude5, handler);

        var response = await Ask(client, new ChatOptions { MaxOutputTokens = 64 });

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.Equal(string.Empty, response.Text);
        Assert.Equal(true, response.AdditionalProperties!["lari.anthropic.truncated_by_thinking"]);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("model_context_window_exceeded")]
    public async Task NonStreamingDropsTheToolCallTheOutputCeilingCutAndKeepsTheEarlierOnes(string stopReason)
    {
        var handler = new Handler("""
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","stop_reason":"__STOP__","stop_sequence":null,
             "content":[{"type":"tool_use","id":"toolu_1","name":"first","input":{"q":"a"}},{"type":"tool_use","id":"toolu_2","name":"second","input":{}}],
             "usage":{"input_tokens":20,"output_tokens":64}}
            """.Replace("__STOP__", stopReason));
        using var client = Client("claude-haiku-5-5", Claude5, handler);

        var response = await Ask(client, new ChatOptions { MaxOutputTokens = 64 });

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.Equal("toolu_1", Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>()).CallId);
        Assert.Equal("second", response.AdditionalProperties!["lari.anthropic.truncated_tool_call"]);
    }

    [Fact]
    public async Task StreamingThinkingOnlyMaxTokensStopIsFlaggedAndKeepsTheSealedBlock()
    {
        var handler = new Handler("""
            data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":20,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-omitted"}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"message_delta","delta":{"stop_reason":"max_tokens","stop_sequence":null},"usage":{"output_tokens":64}}

            data: {"type":"message_stop"}


            """);
        using var client = Client("claude-haiku-5-5", Claude5, handler);
        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions { MaxOutputTokens = 64 }, TestContext.Current.CancellationToken))
            updates.Add(update);

        var finish = updates.Single(u => u.FinishReason is not null);
        Assert.Equal(ChatFinishReason.Length, finish.FinishReason);
        Assert.Equal(true, finish.AdditionalProperties!["lari.anthropic.truncated_by_thinking"]);
        Assert.Equal(true, updates.Last().AdditionalProperties!["lari.anthropic.truncated_by_thinking"]);
        var block = Assert.Single(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()));
        Assert.StartsWith("anthropic-thinking:v1:", block.ProtectedData);
    }

    [Fact]
    public async Task CancellingWhileAThinkingBlockIsOpenEndsWithCancellationAndNoHalfBlock()
    {
        var opening = """
            data: {"type":"message_start","message":{"id":"msg_1","model":"claude-haiku-5-5","usage":{"input_tokens":5,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hmm"}}


            """;
        var handler = new Handler(Ok) { Streaming = () => new BlockingStream(Encoding.UTF8.GetBytes(opening)) };
        using var client = Client("claude-haiku-5-5", Claude5, handler);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var updates = new List<ChatResponseUpdate>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], null, cts.Token))
            {
                updates.Add(update);
                cts.Cancel();
            }
        });

        Assert.DoesNotContain(updates, u => u.Contents.OfType<TextReasoningContent>().Any(c => c.ProtectedData is not null));
    }

    [Fact]
    public async Task WarnsOncePerModelWhenThinkingIsActiveAndMaxTokensIsSmall()
    {
        var logger = new ListLogger();
        var model = "claude-sonnet-5-5-" + Guid.NewGuid().ToString("N");
        var handler = new Handler(Ok);
        using var client = Client(model, Claude5, handler, logger: logger);

        await Ask(client, new ChatOptions { MaxOutputTokens = 256 });
        await Ask(client, new ChatOptions { MaxOutputTokens = 256 });

        Assert.Single(logger.Messages, m => m.Contains("max_tokens is 256"));
    }

    [Fact]
    public async Task SamplingDroppedWhileThinkingIsLogged()
    {
        var logger = new ListLogger();
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", Claude5, handler, logger: logger);

        await Ask(client, new ChatOptions { Temperature = 0.2f, Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low } });

        using var body = Body(handler);
        Assert.False(body.RootElement.TryGetProperty("temperature", out _));
        Assert.Contains(logger.Messages, m => m.Contains("dropped because thinking is configured"));
    }

    [Theory]
    [InlineData("2048", 2048)]
    [InlineData("0", 32000)]
    [InlineData("abc", 32000)]
    [InlineData(null, 32000)]
    public async Task MaxOutputTokensComesFromTheModuleParameterWithAFallback(string? configured, int expected)
    {
        var handler = new Handler(Ok);
        var loggerFactory = new ListLoggerFactory();
        var factory = new AnthropicChatClientFactory(new FakeHttpClientFactory(handler), loggerFactory: loggerFactory);
        var config = new Dictionary<string, string> { ["ApiKey"] = "key", ["Model"] = "claude-haiku-5-5" };
        if (configured is not null) config["MaxOutputTokens"] = configured;
        using var client = factory.CreateClient("anthropic", config);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        using var body = Body(handler);
        Assert.Equal(expected, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(configured is "abc", loggerFactory.Logger.Messages.Any(m => m.Contains("MaxOutputTokens")));
    }

    private sealed class Handler(string content) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public int Calls { get; private set; }
        public Func<Stream>? Streaming { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            HttpContent responseContent = Streaming is { } open
                ? new StreamContent(open())
                : new StringContent(content, Encoding.UTF8, content.StartsWith("data:", StringComparison.Ordinal) ? "text/event-stream" : "application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = responseContent };
        }
    }

    private sealed class BlockingStream(byte[] initial) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < initial.Length)
            {
                var count = Math.Min(buffer.Length, initial.Length - _position);
                initial.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ListLoggerFactory : ILoggerFactory
    {
        public ListLogger Logger { get; } = new();
        public ILogger CreateLogger(string categoryName) => Logger;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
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
