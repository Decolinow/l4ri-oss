using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicApiFeatureTests
{
    [Fact]
    public async Task MapsImagesPdfAndRemoteImageUrls()
    {
        var handler = new CapturingHandler(JsonResponse);
        using var client = Client(handler);
        var user = new ChatMessage(ChatRole.User,
        [
            new TextContent("What is in these files?"),
            new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
            new UriContent("https://example.test/photo.jpg", "image/jpeg"),
            new DataContent(new byte[] { 4, 5 }, "application/pdf")
        ]);

        await client.GetResponseAsync([user], cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("AQID", content[1].GetProperty("source").GetProperty("data").GetString());
        Assert.Equal("url", content[2].GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("https://example.test/photo.jpg", content[2].GetProperty("source").GetProperty("url").GetString());
        Assert.Equal("document", content[3].GetProperty("type").GetString());
        Assert.Equal("BAU=", content[3].GetProperty("source").GetProperty("data").GetString());
    }

    [Fact]
    public async Task ReplaysSignedThinkingBlocksInTheirOriginalPositionAroundToolCalls()
    {
        var initial = new CapturingHandler("""
            {"id":"m1","model":"claude-test","stop_reason":"tool_use","content":[
              {"type":"thinking","thinking":"before","signature":"sig-1"},
              {"type":"text","text":"Preparing."},
              {"type":"tool_use","id":"tool_1","name":"lookup","input":{"q":"x"}},
              {"type":"redacted_thinking","data":"opaque-2"},
              {"type":"text","text":"After tool."}]}
            """);
        using var firstClient = Client(initial);
        var firstResponse = await firstClient.GetResponseAsync([new ChatMessage(ChatRole.User, "Find x")], cancellationToken: TestContext.Current.CancellationToken);
        var assistant = firstResponse.Messages[0];

        var next = new CapturingHandler(JsonResponse);
        using var nextClient = Client(next);
        await nextClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Find x"), assistant, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("tool_1", "found")])],
            cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(next.RequestBody!);
        var replayed = body.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(new[] { "thinking", "text", "tool_use", "redacted_thinking", "text" },
            replayed.EnumerateArray().Select(item => item.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task KeepsParallelToolResultsInTheirOriginalOrder()
    {
        var handler = new CapturingHandler(JsonResponse);
        using var client = Client(handler);
        var calls = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("tool_1", "lookup", new Dictionary<string, object?>()),
            new FunctionCallContent("tool_2", "lookup", new Dictionary<string, object?>())
        ]);
        var results = new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("tool_1", "first"),
            new FunctionResultContent("tool_2", "second")
        ]);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Run both"), calls, results], cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var toolResults = body.RootElement.GetProperty("messages")[2].GetProperty("content");
        Assert.Equal("tool_1", toolResults[0].GetProperty("tool_use_id").GetString());
        Assert.Equal("tool_2", toolResults[1].GetProperty("tool_use_id").GetString());
    }

    [Fact]
    public async Task DispatchesTheLastSseEventAtEofAndKeepsThinkingBeforeToolUse()
    {
        var stream = """
            data: {"type":"message_start","message":{"id":"m1","model":"claude-test","usage":{"input_tokens":1,"output_tokens":0}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"checking"}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-1"}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"tool_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{}"}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":2}}

            data: {"type":"message_stop"}
            """;
        var handler = new CapturingHandler(stream);
        using var client = Client(handler);
        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Find x")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        var reasoningIndex = updates.FindIndex(update => update.Contents.OfType<TextReasoningContent>().Any(content => content.ProtectedData is not null));
        var toolIndex = updates.FindIndex(update => update.Contents.OfType<FunctionCallContent>().Any());
        Assert.True(reasoningIndex >= 0);
        Assert.True(toolIndex > reasoningIndex);
        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(update => update.FinishReason is not null).FinishReason);
    }

    [Theory]
    [InlineData("claude-sonnet-5-5", null, true)]
    [InlineData("claude-sonnet-5-5", 35_000L, true)]
    [InlineData("claude-sonnet-4-6", null, false)]
    public async Task TaskBudget_IsSentWithItsBetaOnlyToModelsThatAcceptIt(string model, long? remaining, bool sent)
    {
        var handler = new CapturingHandler(JsonResponse);
        using var client = Client(handler);
        var options = new ChatOptions
        {
            ModelId = model,
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatRequestOptions.TaskBudgetTokens] = 50_000 }
        };
        // What the runtime adds after it compacted the history.
        if (remaining is { } left) options.AdditionalProperties[ChatRequestOptions.TaskBudgetRemaining] = left;

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var budget = body.RootElement.TryGetProperty("output_config", out var config) && config.TryGetProperty("task_budget", out var value)
            ? value
            : (JsonElement?)null;
        Assert.Equal(sent, budget is not null);
        Assert.Equal(sent, handler.Betas.Contains("task-budgets-2026-03-13"));
        if (budget is not { } element) return;
        Assert.Equal("tokens", element.GetProperty("type").GetString());
        Assert.Equal(50_000, element.GetProperty("total").GetInt64());
        Assert.Equal(remaining, element.TryGetProperty("remaining", out var sentRemaining) ? sentRemaining.GetInt64() : null);
    }

    private static AnthropicChatClient Client(CapturingHandler handler)
        => new(new AnthropicOptions { ApiKey = "key", Model = "claude-test" }, new HttpClient(handler));

    private const string JsonResponse = """
        {"id":"m2","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}
        """;

    private sealed class CapturingHandler(string responseBody) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }
        public string Betas { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Betas = request.Headers.TryGetValues("anthropic-beta", out var betas) ? string.Join(",", betas) : string.Empty;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8,
                    responseBody.StartsWith("data:", StringComparison.Ordinal) ? "text/event-stream" : "application/json")
            };
        }
    }
}
