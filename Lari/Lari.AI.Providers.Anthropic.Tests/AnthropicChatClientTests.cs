using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicChatClientTests
{
    [Fact]
    public async Task SendsMessagesAndMapsResponseAndUsage()
    {
        var handler = new Handler(HttpStatusCode.OK, """
            {"id":"msg_1","model":"claude-test","stop_reason":"end_turn",
             "content":[{"type":"text","text":"Hello"}],
             "usage":{"input_tokens":10,"output_tokens":4,"cache_read_input_tokens":5,"cache_creation_input_tokens":3,
             "cache_creation":{"ephemeral_5m_input_tokens":3},"output_tokens_details":{"thinking_tokens":2}}}
            """);
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "test-key", Model = "claude-test" }, new HttpClient(handler));

        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.System, "Be helpful"), new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Hello", result.Text);
        Assert.Equal(22, result.Usage!.TotalTokenCount);
        Assert.Equal(3, result.Usage.AdditionalCounts!["cache_write_input_tokens"]);
        Assert.Equal("test-key", handler.ApiKey);
        Assert.Equal(AnthropicOptions.DefaultApiVersion, handler.Version);
        Assert.Equal(2, result.Usage.ReasoningTokenCount);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("Be helpful", body.RootElement.GetProperty("system").GetString());
        Assert.Equal("claude-test", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("Hi", body.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task MapsAuthenticationFailureWithoutExposingBody()
    {
        var handler = new Handler(HttpStatusCode.Unauthorized, FixtureFile.ReadText("error.401.json"));
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "test-key", Model = "claude-test" }, new HttpClient(handler));

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
        Assert.DoesNotContain("invalid x-api-key", error.Message);
    }

    [Fact]
    public async Task StreamsTextToolsAndCumulativeUsage()
    {
        var handler = new Handler(HttpStatusCode.OK, """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_1","model":"claude-test","usage":{"input_tokens":10,"output_tokens":1,"cache_read_input_tokens":5}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"tool_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"query\":"}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"hi\"}"}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":4}}

            data: {"type":"message_stop"}

            """ + "\n");
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "claude-test" }, new HttpClient(handler));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.Equal("Hello", string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text)));
        var call = Assert.Single(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
        Assert.Equal("tool_1", call.CallId);
        Assert.Equal("hi", ((JsonElement)call.Arguments!["query"]!).GetString());
        var usage = Assert.Single(updates.SelectMany(u => u.Contents.OfType<UsageContent>())).Details;
        Assert.Equal(19, usage.TotalTokenCount);
        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason is not null).FinishReason);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task RejectsTruncatedStream()
    {
        var handler = new Handler(HttpStatusCode.OK, "data: {\"type\":\"ping\"}\n\n");
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "claude-test" }, new HttpClient(handler));
        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            {
                _ = update;
            }
        });
        Assert.Equal(LariErrorCategory.ProviderError, error.Category);
    }

    [Fact]
    public async Task PreservesToolCallsAndResultsInNextRequest()
    {
        var handler = new Handler(HttpStatusCode.OK, """
            {"id":"msg_2","model":"claude-test","stop_reason":"end_turn",
             "content":[{"type":"text","text":"Done"}],"usage":{"input_tokens":20,"output_tokens":2}}
            """);
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "claude-test" }, new HttpClient(handler));
        var assistant = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("tool_1", "lookup", new Dictionary<string, object?> { ["query"] = "hi" })]);
        var tool = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("tool_1", new { value = 42 })]);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi"), assistant, tool], cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("tool_use", messages[1].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("user", messages[2].GetProperty("role").GetString());
        var result = messages[2].GetProperty("content")[0];
        Assert.Equal("tool_1", result.GetProperty("tool_use_id").GetString());
        using var value = JsonDocument.Parse(result.GetProperty("content").GetString()!);
        Assert.Equal(42, value.RootElement.GetProperty("value").GetInt32());
    }

    private sealed class Handler(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? ApiKey { get; private set; }
        public string? Version { get; private set; }
        public string? WorkspaceId { get; private set; }
        public Uri? RequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            RequestUri = request.RequestUri;
            ApiKey = request.Headers.GetValues("x-api-key").Single();
            Version = request.Headers.GetValues("anthropic-version").Single();
            WorkspaceId = request.Headers.TryGetValues("anthropic-workspace-id", out var workspaceIds) ? workspaceIds.Single() : null;
            var response = new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
            if ((int)status == 529) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        }
    }

    [Fact]
    public async Task UsesWorkspaceHeaderAndNormalizesBaseUrlWithV1()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"msg_1","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}""");
        using var client = new AnthropicChatClient(new AnthropicOptions
        {
            ApiKey = "test-key", Model = "claude-test", BaseUrl = "https://anthropic.example/proxy/v1", WorkspaceId = "workspace_1"
        }, new HttpClient(handler));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("workspace_1", handler.WorkspaceId);
        Assert.EndsWith("/proxy/v1/messages", handler.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task MapsOverloadAndRetryAfterWithoutExposingUpstreamBody()
    {
        var handler = new Handler((HttpStatusCode)529, FixtureFile.ReadText("error.529.overloaded.json"));
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "m", MaxRetries = 0 }, new HttpClient(handler));

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.True(error.IsRetryable);
        Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
        Assert.DoesNotContain("Overloaded", error.Message);
    }
}
