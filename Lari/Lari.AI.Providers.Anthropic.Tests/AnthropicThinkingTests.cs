using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicThinkingTests
{
    private static AnthropicChatClient Client(Handler handler, int? budget = 2048, string apiVersion = AnthropicOptions.DefaultApiVersion) =>
        new(new AnthropicOptions { ApiKey = "key", Model = "claude-test", MaxOutputTokens = 8192, ThinkingBudgetTokens = budget, ApiVersion = apiVersion }, new HttpClient(handler));

    private const string Stream = """
        data: {"type":"message_start","message":{"id":"msg_1","model":"claude-test","usage":{"input_tokens":10,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Let me "}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"think."}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-abc"}}

        data: {"type":"content_block_stop","index":0}

        data: {"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"opaque-data"}}

        data: {"type":"content_block_stop","index":1}

        data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"tool_1","name":"lookup","input":{}}}

        data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{}"}}

        data: {"type":"content_block_stop","index":2}

        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":9}}

        data: {"type":"message_stop"}


        """;

    [Fact]
    public async Task StreamsReasoningAndKeepsEachOpaqueBlockInTheTranscript()
    {
        using var client = Client(new Handler(HttpStatusCode.OK, Stream));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        var reasoning = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).ToList();
        Assert.Equal("Let me think.", string.Concat(reasoning.Select(r => r.Text)));
        var sealedBlocks = reasoning.Where(r => r.ProtectedData is not null).ToArray();
        Assert.Equal(2, sealedBlocks.Length);
        Assert.All(sealedBlocks, block => Assert.DoesNotContain("sig-abc", block.Text));
        Assert.Single(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
    }

    [Fact]
    public async Task ReplaysThinkingBlocksInOrderBeforeToolUse()
    {
        using var first = Client(new Handler(HttpStatusCode.OK, Stream));
        var assistant = new ChatMessage(ChatRole.Assistant, []);
        await foreach (var update in first.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            foreach (var content in update.Contents)
                if (content is TextReasoningContent r && r.ProtectedData is not null) assistant.Contents.Add(r);
                else if (content is FunctionCallContent f) assistant.Contents.Add(f);

        var second = new Handler(HttpStatusCode.OK, """{"id":"m2","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"Done"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = Client(second);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi"), assistant,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("tool_1", "ok")])], cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(second.Body!);
        var content2 = body.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("thinking", content2[0].GetProperty("type").GetString());
        Assert.Equal("Let me think.", content2[0].GetProperty("thinking").GetString());
        Assert.Equal("sig-abc", content2[0].GetProperty("signature").GetString());
        Assert.Equal("redacted_thinking", content2[1].GetProperty("type").GetString());
        Assert.Equal("opaque-data", content2[1].GetProperty("data").GetString());
        Assert.Equal("tool_use", content2[2].GetProperty("type").GetString());
        Assert.Equal(2048, body.RootElement.GetProperty("thinking").GetProperty("budget_tokens").GetInt32());
    }

    [Fact]
    public async Task ReadsThinkingFromNonStreamingResponse()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"m","model":"claude-test","stop_reason":"end_turn","content":[{"type":"thinking","thinking":"hmm","signature":"s1"},{"type":"text","text":"Hello"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = Client(handler);
        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Hello", result.Text);
        var reasoning = Assert.Single(result.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("hmm", reasoning.Text);
        Assert.NotNull(reasoning.ProtectedData);
    }

    [Fact]
    public async Task IgnoresForeignOrTamperedProtectedDataAndOmitsSamplingWhileThinking()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"m","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = Client(handler);
        var foreign = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("x") { ProtectedData = "other-provider-blob" }, new TextContent("hi")]);
        var tampered = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("x") { ProtectedData = "anthropic-thinking:v1:!!!" }, new TextContent("hey")]);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi"), foreign, new ChatMessage(ChatRole.User, "Again"), tampered, new ChatMessage(ChatRole.User, "Go")],
            new ChatOptions { Temperature = 0.2f, TopP = 0.9f }, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.False(body.RootElement.TryGetProperty("temperature", out _));
        Assert.False(body.RootElement.TryGetProperty("top_p", out _));
        foreach (var message in body.RootElement.GetProperty("messages").EnumerateArray())
            foreach (var block in message.GetProperty("content").EnumerateArray())
                Assert.Equal("text", block.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(512)]
    [InlineData(8192)]
    public async Task RejectsBudgetOutsideTheAllowedRange(int budget)
    {
        using var client = Client(new Handler(HttpStatusCode.OK, "{}"), budget);
        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
    }

    [Fact]
    public async Task WithoutBudgetSamplingIsSentAndNoThinkingParameter()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"m","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = Client(handler, budget: null, apiVersion: AnthropicOptions.LegacySamplingApiVersion);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions { Temperature = 0.2f }, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.False(body.RootElement.TryGetProperty("thinking", out _));
        Assert.True(body.RootElement.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task AdaptiveThinkingMapsEffortAndOutputAndStopSequences()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"m","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = Client(handler, budget: null);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh, Output = ReasoningOutput.Summary },
            StopSequences = ["DONE"]
        }, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("adaptive", body.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("summarized", body.RootElement.GetProperty("thinking").GetProperty("display").GetString());
        Assert.Equal("xhigh", body.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("DONE", body.RootElement.GetProperty("stop_sequences")[0].GetString());
    }

    // A sampling setting never fails a request: it is left out where the API version or the model refuses it.
    [Theory]
    [InlineData(AnthropicOptions.DefaultApiVersion, "claude-haiku-4-5", false)]
    [InlineData(AnthropicOptions.LegacySamplingApiVersion, "claude-haiku-4-5", true)]
    [InlineData(AnthropicOptions.LegacySamplingApiVersion, "claude-haiku-5-5", false)]
    [InlineData(AnthropicOptions.LegacySamplingApiVersion, "claude-sonnet-5-5", false)]
    [InlineData(AnthropicOptions.LegacySamplingApiVersion, "claude-opus-4-7", false)]
    public async Task SamplingParametersAreDroppedWhereTheyAreRefused(string apiVersion, string model, bool sent)
    {
        var handler = new Handler(HttpStatusCode.OK,
            """{"id":"msg_1","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = Client(handler, budget: null, apiVersion: apiVersion);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hi")],
            new ChatOptions { ModelId = model, Temperature = 0.2f, TopP = 0.8f },
            TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(sent, body.RootElement.TryGetProperty("temperature", out _));
        Assert.Equal(sent, body.RootElement.TryGetProperty("top_p", out _));
        Assert.Equal("ok", response.Text);
        Assert.Equal(!sent, response.AdditionalProperties?.ContainsKey("lari.anthropic.sampling_dropped") == true);
    }

    private sealed class Handler(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
