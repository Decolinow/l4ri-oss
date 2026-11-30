using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// A signed thinking block is bound to the exact prefix (system, tools, earlier messages) it was produced for. The host can change
/// that prefix between two model rounds (injected memory or context), so the API answers HTTP 400 "bound to a different
/// conversation". The client then repeats the request once without the thinking blocks.
/// </summary>
public sealed class AnthropicThinkingBindingMismatchTests
{
    private const string Mismatch = """{"type":"error","error":{"type":"invalid_request_error","message":"messages.1.content.0: Invalid `signature` in `thinking` block. The block is bound to a different conversation."}}""";
    private const string Ok = """{"id":"m","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private sealed class Sequence(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var (status, body) = answers[Math.Min(Requests.Count, answers.Length) - 1];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static ChatMessage[] History()
    {
        var item = new Dictionary<string, object?> { ["type"] = "thinking", ["thinking"] = "why", ["signature"] = "sig" };
        var protectedData = "anthropic-thinking:v1:" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { item }));
        var assistant = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("why") { ProtectedData = protectedData }]);
        assistant.Contents.Add(new FunctionCallContent("tool_1", "lookup", new Dictionary<string, object?> { ["q"] = "x" }));
        return
        [
            new ChatMessage(ChatRole.User, "Find x"),
            assistant,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("tool_1", "found")])
        ];
    }

    [Fact]
    public async Task AThinkingBindingMismatch_IsRepeatedOnceWithoutTheThinkingBlocks()
    {
        var handler = new Sequence((HttpStatusCode.BadRequest, Mismatch), (HttpStatusCode.OK, Ok));
        using var client = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "key", Model = "claude-test", MaxOutputTokens = 8192, ThinkingBudgetTokens = 2048 }, new HttpClient(handler));

        var response = await client.GetResponseAsync(History(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"type\":\"thinking\"", handler.Requests[0]);
        Assert.DoesNotContain("\"type\":\"thinking\"", handler.Requests[1]);
        Assert.Contains("\"type\":\"tool_use\"", handler.Requests[1]); // the tool call stays, only the thinking goes
    }

    [Fact]
    public async Task AMismatchInAnOpenToolRound_AlsoTurnsThinkingOffInTheRepeatedRequest()
    {
        var handler = new Sequence((HttpStatusCode.BadRequest, Mismatch), (HttpStatusCode.OK, Ok));
        using var client = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "key", Model = "claude-test", MaxOutputTokens = 8192, ThinkingBudgetTokens = 2048 }, new HttpClient(handler));

        await client.GetResponseAsync(History(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("\"thinking\":{\"type\":\"enabled\"", handler.Requests[0]);
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"", handler.Requests[1]);
    }

    [Fact]
    public void ATurnThatHeldOnlyThinkingBlocks_IsRemovedInsteadOfLeftWithEmptyContent()
    {
        var body = new Dictionary<string, object?>
        {
            ["messages"] = new object[]
            {
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hi" },
                new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "thinking", ["thinking"] = "t", ["signature"] = "s" } }
                },
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = "again" }
            }
        };

        Assert.True(AnthropicChatClient.TryDropThinkingBlocks(body));

        var json = JsonSerializer.Serialize(body["messages"]);
        Assert.DoesNotContain("\"assistant\"", json);
        Assert.DoesNotContain("\"content\":[]", json);
    }

    [Fact]
    public async Task ASecondMismatchIsNotRepeatedAgain()
    {
        var handler = new Sequence((HttpStatusCode.BadRequest, Mismatch), (HttpStatusCode.BadRequest, Mismatch));
        using var client = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "key", Model = "claude-test", MaxOutputTokens = 8192, ThinkingBudgetTokens = 2048 }, new HttpClient(handler));

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await client.GetResponseAsync(History(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(2, handler.Requests.Count);
    }
}
