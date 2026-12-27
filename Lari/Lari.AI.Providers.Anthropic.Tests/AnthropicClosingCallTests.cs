using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicClosingCallTests
{
    // The API refuses a history with tool blocks when the request defines no tools.
    [Fact]
    public async Task ACallWithNoToolUseAfterAToolRoundStillDefinesTheToolsAndForbidsThem()
    {
        var handler = new Handler();
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5" }, new HttpClient(handler), ownsClient: true, catalog: null, logger: null);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Hi"),
            new(ChatRole.Assistant, [new FunctionCallContent("tool_1", "get_time", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("tool_1", "noon")])
        ];

        await client.GetResponseAsync(messages, new ChatOptions { Tools = [new TimeFunction()], ToolMode = ChatToolMode.None }, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Single(body.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("""{"type":"none"}""", body.RootElement.GetProperty("tool_choice").GetRawText());
    }

    private sealed class TimeFunction : AIFunction
    {
        public override string Name => "get_time";
        public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new((object?)null);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
