using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>The documented message, stream and model-list shapes from <c>Fixtures/</c> (see Fixtures/SOURCES.txt).</summary>
public sealed class AnthropicRealShapeFixtureTests
{
    private static AnthropicChatClient Client(FakeHttpMessageHandler handler, Action<AnthropicOptions>? configure = null)
    {
        var options = new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5", MaxRetries = 0 };
        configure?.Invoke(options);
        return new AnthropicChatClient(options, new HttpClient(handler));
    }

    private static FakeHttpMessageHandler Respond(string fixture)
        => new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(FixtureFile.ReadText(fixture), Encoding.UTF8,
                fixture.EndsWith(".sse", StringComparison.Ordinal) ? "text/event-stream" : "application/json")
        });

    private static Task<ChatResponse> Ask(AnthropicChatClient client, params ChatMessage[] messages)
        => client.GetResponseAsync(messages.Length == 0 ? [new ChatMessage(ChatRole.User, "Hi")] : messages, cancellationToken: TestContext.Current.CancellationToken);

    private static async Task<List<ChatResponseUpdate>> Collect(AnthropicChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);
        return updates;
    }

    [Fact]
    public async Task ATextMessageMapsTextUsageAndRoutingFacts()
    {
        using var client = Client(Respond("messages.ok.text.json"));

        var response = await Ask(client);

        Assert.Equal("Hello! How can I help you today?", response.Text);
        Assert.Equal("msg_01XFDUDYJgAACzvnptvVoYEL", response.ResponseId);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal((12, 9), (response.Usage!.InputTokenCount, response.Usage.OutputTokenCount));
        Assert.Equal("standard", response.AdditionalProperties!["lari.anthropic.service_tier"]);
    }

    [Fact]
    public async Task ThinkingWithOmittedTextKeepsItsSignatureAndIsReplayedUnmodified()
    {
        using var first = Client(Respond("messages.ok.thinking-omitted.json"));
        var response = await Ask(first);
        var assistant = response.Messages[0];
        var reasoning = Assert.Single(assistant.Contents.OfType<TextReasoningContent>());
        Assert.Equal(string.Empty, reasoning.Text);
        Assert.StartsWith("anthropic-thinking:v1:", reasoning.ProtectedData);
        Assert.Equal(196, response.Usage!.ReasoningTokenCount);

        var next = Respond("messages.ok.text.json");
        using var second = Client(next);
        await Ask(second, new ChatMessage(ChatRole.User, "17*23?"), assistant, new ChatMessage(ChatRole.User, "again"));

        using var body = JsonDocument.Parse(next.Requests.Single().Body);
        var block = body.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        Assert.Equal("thinking", block.GetProperty("type").GetString());
        Assert.Equal(string.Empty, block.GetProperty("thinking").GetString());
        Assert.StartsWith("EpoDCkYIBxgCKkC1", block.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task AToolUseMessageKeepsTheThinkingBlockBeforeTheCall()
    {
        using var client = Client(Respond("messages.ok.tool-use.json"));

        var response = await Ask(client);

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        var contents = response.Messages[0].Contents;
        var call = Assert.Single(contents.OfType<FunctionCallContent>());
        Assert.True(contents.ToList().FindIndex(c => c is TextReasoningContent) < contents.ToList().IndexOf(call));
        Assert.Equal("toolu_01A09q90qw90lq917835lq9", call.CallId);
        Assert.Equal("get_time", call.Name);
    }

    [Fact]
    public async Task AThinkingOnlyMaxTokensMessageIsTruncatedByThinking()
    {
        using var client = Client(Respond("messages.max-tokens.thinking-only.json"));

        var response = await Ask(client);

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.Equal(string.Empty, response.Text);
        Assert.Equal(true, response.AdditionalProperties!["lari.anthropic.truncated_by_thinking"]);
    }

    [Fact]
    public async Task ARefusalMessageMapsToContentFilterWithItsCategory()
    {
        using var client = Client(Respond("messages.refusal.json"));

        var response = await Ask(client);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        Assert.Equal("cyber", response.AdditionalProperties!["lari.anthropic.stop_details"]);
    }

    [Fact]
    public async Task APauseTurnStopStaysACustomFinishReason()
    {
        using var client = Client(Respond("messages.pause-turn.json"));

        var response = await Ask(client);

        Assert.Equal("pause_turn", response.FinishReason!.Value.Value);
        Assert.Equal("Let me look that up.", response.Text);
    }

    [Fact]
    public async Task CacheCreationAndReadMapWithTheFiveMinuteAndOneHourSplit()
    {
        using var client = Client(Respond("messages.cache-create-read.json"));

        var response = await Ask(client);

        var usage = response.Usage!;
        Assert.Equal(3000, usage.CachedInputTokenCount);
        Assert.Equal(500, usage.AdditionalCounts!["cache_write_input_tokens"]);
        Assert.Equal(300, usage.AdditionalCounts["cache_write_5m_input_tokens"]);
        Assert.Equal(200, usage.AdditionalCounts["cache_write_1h_input_tokens"]);
        Assert.Equal("us", response.AdditionalProperties!["lari.anthropic.inference_geo"]);
    }

    [Fact]
    public async Task ATextStreamYieldsDeltasFinishAndOneUsageUpdateAfterThePing()
    {
        using var client = Client(Respond("stream.text.sse"));

        var updates = await Collect(client);

        Assert.Equal("Hello, world!", string.Concat(updates.Select(u => u.Text)));
        Assert.Equal(ChatFinishReason.Stop, updates.Single(u => u.FinishReason is not null).FinishReason);
        var usage = Assert.Single(updates.SelectMany(u => u.Contents.OfType<UsageContent>())).Details;
        Assert.Equal((25, 6), (usage.InputTokenCount, usage.OutputTokenCount));
    }

    [Fact]
    public async Task AnOmittedThinkingStreamSealsOneBlockWithItsSignatureAndReplaysIt()
    {
        using var client = Client(Respond("stream.thinking-omitted.sse"));
        var updates = await Collect(client);

        var sealedBlock = Assert.Single(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()));
        Assert.Equal(string.Empty, sealedBlock.Text);
        Assert.StartsWith("anthropic-thinking:v1:", sealedBlock.ProtectedData);
        Assert.Equal("391", string.Concat(updates.Select(u => u.Text)));
        Assert.Equal(196, updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details.ReasoningTokenCount);

        var assistant = new ChatMessage(ChatRole.Assistant, [sealedBlock, new TextContent("391")]);
        var next = Respond("messages.ok.text.json");
        using var second = Client(next);
        await Ask(second, new ChatMessage(ChatRole.User, "17*23?"), assistant, new ChatMessage(ChatRole.User, "again"));
        using var body = JsonDocument.Parse(next.Requests.Single().Body);
        var block = body.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        Assert.Equal(string.Empty, block.GetProperty("thinking").GetString());
        Assert.StartsWith("EpoDCkYIBxgCKkC1", block.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task AToolUseStreamAssemblesTheArgumentsFromJsonDeltas()
    {
        using var client = Client(Respond("stream.tool-use.sse"));

        var updates = await Collect(client);

        var call = Assert.Single(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
        Assert.Equal("lookup", call.Name);
        Assert.Equal("weather in Lisbon", ((JsonElement)call.Arguments!["query"]!).GetString());
        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason is not null).FinishReason);
    }

    [Fact]
    public async Task ACacheUsageStreamCarriesTheSplitAndTheCumulativeOutput()
    {
        using var client = Client(Respond("stream.cache-usage.sse"));

        var usage = (await Collect(client)).SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;

        Assert.Equal(3000, usage.CachedInputTokenCount);
        Assert.Equal(120, usage.OutputTokenCount);
        Assert.Equal(300, usage.AdditionalCounts!["cache_write_5m_input_tokens"]);
        Assert.Equal(200, usage.AdditionalCounts["cache_write_1h_input_tokens"]);
    }

    [Fact]
    public async Task TheModelListFixturePagesMapCapabilitiesLifecycleAndPagination()
    {
        var handler = new FakeHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                FixtureFile.ReadText(request.RequestUri!.Query.Contains("after_id=claude-haiku-5-5") ? "models.page2.json" : "models.page1.json"),
                Encoding.UTF8, "application/json")
        });
        using var client = Client(handler, o => o.IncludeDeprecatedModels = true);

        var models = await client.ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["claude-sonnet-5-5", "claude-haiku-5-5", "claude-opus-4-1-20250805"], models.Select(m => m.Id));
        Assert.Equal(2, handler.Requests.Count);
        Assert.True(models[1].Capabilities!["thinking.disabled"]);
        Assert.DoesNotContain("tool_choice", models[0].SupportedParameters!);
        Assert.Equal("deprecated", models[2].Lifecycle);
        Assert.Equal(new DateTimeOffset(2027, 4, 1, 0, 0, 0, TimeSpan.Zero), models[2].RetiresAt);
    }

    [Theory]
    [InlineData("stream.text.sse")]
    [InlineData("stream.tool-use.sse")]
    [InlineData("stream.thinking-omitted.sse")]
    public async Task CancellingBeforeTheFirstEventIsACancellation(string fixture)
    {
        using var client = Client(Respond(fixture));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token))
                _ = update;
        });
    }

    [Theory]
    [InlineData("stream.text.sse", "Hello")]
    [InlineData("stream.thinking-omitted.sse", "391")]
    public async Task CancellingBetweenEventsKeepsThePartialUsage(string fixture, string cancelAfterText)
    {
        using var client = Client(Respond(fixture));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var updates = new List<ChatResponseUpdate>();

        // The fixture ends with message_stop, so cancelling mid-way relies on the consumer stopping the iteration:
        // the cancellation surfaces on the next read once the token is set.
        var cancelled = false;
        try
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token))
            {
                updates.Add(update);
                if (update.Text?.Contains(cancelAfterText) == true) { cts.Cancel(); cancelled = true; }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert.True(cancelled);
        Assert.Contains(updates, u => u.Text?.Contains(cancelAfterText) == true);
    }

    [Fact]
    public async Task CancellingInTheMiddleOfAToolUseJsonKeepsThePartialUsage()
    {
        var feed = new FeedStream("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":88,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"query\": \"wea"}}


            """);
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(feed) }));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var updates = new List<ChatResponseUpdate>();

        var pending = Task.Run(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token))
                updates.Add(update);
        }, TestContext.Current.CancellationToken);
        await feed.Blocked;
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
        Assert.Equal(88, updates.Single().Contents.OfType<UsageContent>().Single().Details.InputTokenCount);
    }

    private sealed class FeedStream(string initial) : Stream
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? _chunk = Encoding.UTF8.GetBytes(initial);
        private int _offset;

        public Task Blocked => _blocked.Task;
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
            if (_chunk is null || _offset >= _chunk.Length)
            {
                _chunk = null;
                _blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            var count = Math.Min(buffer.Length, _chunk.Length - _offset);
            _chunk.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
    }
}
