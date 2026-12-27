using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicStrictToolTests
{
    private const string Closed =
        """{"type":"object","properties":{"q":{"type":"string","maxLength":9}},"required":["q"],"additionalProperties":false}""";
    private const string Open = """{"type":"object","properties":{"q":{"type":"string"}},"required":["q"]}""";

    [Fact]
    public async Task OnlyAClosedSchemaIsStrictAndLosesItsBounds()
    {
        var handler = new Handler("""{"id":"m1","model":"x","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}""", "application/json");
        using var client = Client(handler);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Tools = [new Tool("closed", Closed), new Tool("open", Open)] }, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        var tools = body.RootElement.GetProperty("tools");
        Assert.True(tools[0].GetProperty("strict").GetBoolean());
        Assert.False(tools[0].GetProperty("input_schema").GetProperty("properties").GetProperty("q").TryGetProperty("maxLength", out _));
        Assert.False(tools[0].TryGetProperty("eager_input_streaming", out _));
        Assert.False(tools[1].TryGetProperty("strict", out _));
    }

    [Fact]
    public async Task ByDefaultOnlyAMarkedToolIsStrictAndNothingIsStreamedEarly()
    {
        var events = string.Concat(
            """data: {"type":"message_start","message":{"id":"m1","model":"claude-test"}}""", "\n\n",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}""", "\n\n",
            """data: {"type":"message_stop"}""", "\n\n");
        var handler = new Handler(events, "text/event-stream");
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "test-key", Model = "claude-test" }, new HttpClient(handler));
        await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Tools = [new Tool("plain", Closed), new Tool("marked", Closed, strict: true)] }, TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        var tools = body.RootElement.GetProperty("tools");
        Assert.False(tools[0].TryGetProperty("strict", out _));
        Assert.True(tools[1].GetProperty("strict").GetBoolean());
        Assert.False(tools[0].TryGetProperty("eager_input_streaming", out _));
    }

    [Theory]
    [InlineData("tool_use", 1)]
    [InlineData("refusal", 0)]
    [InlineData("max_tokens", 0)]
    public async Task AStreamedStrictCallRunsOnlyWhenTheTurnAskedForIt(string stopReason, int calls)
    {
        var events = string.Concat(
            """data: {"type":"message_start","message":{"id":"m1","model":"claude-test"}}""", "\n\n",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"closed","input":{}}}""", "\n\n",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"q\":\"a\"}"}}""", "\n\n",
            """data: {"type":"content_block_stop","index":0}""", "\n\n",
            """data: {"type":"message_delta","delta":{"stop_reason":"STOP"}}""".Replace("STOP", stopReason), "\n\n",
            """data: {"type":"message_stop"}""", "\n\n");
        var handler = new Handler(events, "text/event-stream");
        using var client = Client(handler);
        var response = await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Tools = [new Tool("closed", Closed)] }, TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        Assert.Equal(calls, response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Count());
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.True(body.RootElement.GetProperty("tools")[0].GetProperty("eager_input_streaming").GetBoolean());
    }

    private static AnthropicChatClient Client(HttpMessageHandler handler)
        => new(new AnthropicOptions { ApiKey = "test-key", Model = "claude-test", StrictTools = true, EagerToolInputStreaming = true }, new HttpClient(handler));

    private sealed class Tool(string name, string schema, bool strict = false) : AIFunction
    {
        public override string Name => name;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            strict ? new Dictionary<string, object?> { ["lari.tool.strict"] = true } : new Dictionary<string, object?>();
        public override JsonElement JsonSchema { get; } = JsonDocument.Parse(schema).RootElement.Clone();

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => ValueTask.FromResult<object?>(null);
    }

    private sealed class Handler(string response, string mediaType) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, mediaType) };
        }
    }
}
