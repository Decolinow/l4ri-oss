using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// The request after tool rounds must satisfy the Messages API rules. Regression: a live RAG run failed with HTTP 400 in
/// iteration 3 because the runtime stores an assistant turn as text, reasoning, tool call, while the API requires the
/// thinking blocks first (and the runtime concatenates the envelopes of several thinking blocks).
/// </summary>
public sealed class AnthropicToolRoundRequestShapeTests
{
    private const string Ok = """{"id":"m","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private static AnthropicChatClient Client(Handler handler) =>
        new(new AnthropicOptions { ApiKey = "key", Model = "claude-test", MaxOutputTokens = 8192, ThinkingBudgetTokens = 2048 }, new HttpClient(handler));

    private static string Envelope(string block)
    {
        var item = block == "redacted"
            ? new Dictionary<string, object?> { ["type"] = "redacted_thinking", ["data"] = "opaque" }
            : new Dictionary<string, object?> { ["type"] = "thinking", ["thinking"] = block, ["signature"] = "sig-" + block };
        return "anthropic-thinking:v1:" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { item }));
    }

    private static ChatMessage AssistantTurn(string text, string id, string? protectedData)
    {
        // The runtime layout: text first, then the reasoning, then the tool calls.
        var message = new ChatMessage(ChatRole.Assistant, text);
        if (protectedData is not null) message.Contents.Add(new TextReasoningContent("why") { ProtectedData = protectedData });
        message.Contents.Add(new FunctionCallContent(id, "search_knowledge_base", new Dictionary<string, object?> { ["query"] = "q" }));
        return message;
    }

    private static async Task<JsonElement> Send(params ChatMessage[] messages)
    {
        var handler = new Handler(Ok);
        using var client = Client(handler);
        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        return JsonDocument.Parse(handler.Body!).RootElement.Clone();
    }

    /// <summary>The documented rules, asserted on the JSON body.</summary>
    private static void AssertValidMessagesBody(JsonElement body)
    {
        var messages = body.GetProperty("messages").EnumerateArray().ToList();
        Assert.NotEmpty(messages);
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        var cacheControls = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var role = messages[i].GetProperty("role").GetString();
            if (i > 0) Assert.NotEqual(messages[i - 1].GetProperty("role").GetString(), role);
            var blocks = messages[i].GetProperty("content").EnumerateArray().ToList();
            Assert.NotEmpty(blocks);
            var types = blocks.Select(b => b.GetProperty("type").GetString()).ToList();
            foreach (var block in blocks)
            {
                if (block.TryGetProperty("cache_control", out _)) cacheControls++;
                switch (block.GetProperty("type").GetString())
                {
                    case "text":
                        Assert.False(string.IsNullOrWhiteSpace(block.GetProperty("text").GetString()));
                        break;
                    case "tool_result":
                        Assert.Equal("user", role);
                        if (block.GetProperty("is_error").GetBoolean()) Assert.False(string.IsNullOrWhiteSpace(block.GetProperty("content").GetString()));
                        break;
                }
            }
            if (role == "assistant")
            {
                // Thinking blocks come first; none follows a text or tool_use block.
                var firstOther = types.FindIndex(t => t is not ("thinking" or "redacted_thinking"));
                if (firstOther >= 0) Assert.DoesNotContain(types.Skip(firstOther), t => t is "thinking" or "redacted_thinking");
                var toolIds = blocks.Where(b => b.GetProperty("type").GetString() == "tool_use").Select(b => b.GetProperty("id").GetString()).ToList();
                if (toolIds.Count > 0)
                {
                    Assert.True(i + 1 < messages.Count, "tool_use without a following user message");
                    var results = messages[i + 1].GetProperty("content").EnumerateArray()
                        .TakeWhile(b => b.GetProperty("type").GetString() == "tool_result").Select(b => b.GetProperty("tool_use_id").GetString()).ToList();
                    Assert.Equal(toolIds.OrderBy(x => x), results.OrderBy(x => x));
                }
            }
            else
            {
                // tool_result blocks lead the user message.
                var firstNonResult = types.FindIndex(t => t != "tool_result");
                if (firstNonResult >= 0) Assert.DoesNotContain("tool_result", types.Skip(firstNonResult));
            }
        }
        Assert.True(cacheControls <= 4);
    }

    [Fact]
    public async Task ToolRoundsWithTextThinkingAndToolUseSendTheThinkingFirst()
    {
        // The live failure: iteration 2 produced thinking + text + tool_use.
        var body = await Send(
            new ChatMessage(ChatRole.User, "question"),
            AssistantTurn(string.Empty, "toolu_1", null),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_1", "{\"hits\":[]}")]),
            AssistantTurn("The first search did not return anything, so I will run a narrower search.", "toolu_2", Envelope("hmm")),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_2", "{\"hits\":[]}")]));

        AssertValidMessagesBody(body);
        var content = body.GetProperty("messages")[3].GetProperty("content");
        Assert.Equal(["thinking", "text", "tool_use"], content.EnumerateArray().Select(b => b.GetProperty("type").GetString()));
        Assert.Equal("sig-hmm", content[0].GetProperty("signature").GetString());
    }

    [Fact]
    public async Task ConcatenatedEnvelopesOfSeveralThinkingBlocksAreAllReplayedFirst()
    {
        var joined = Envelope("one") + Envelope("redacted") + Envelope("two");
        var body = await Send(
            new ChatMessage(ChatRole.User, "question"),
            AssistantTurn("text", "toolu_1", joined),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_1", "r")]));

        AssertValidMessagesBody(body);
        var types = body.GetProperty("messages")[1].GetProperty("content").EnumerateArray().Select(b => b.GetProperty("type").GetString());
        Assert.Equal(["thinking", "redacted_thinking", "thinking", "text", "tool_use"], types);
    }

    [Fact]
    public async Task ErrorAndEmptyToolResultsAndBlankTextProduceValidBlocks()
    {
        var failed = new FunctionResultContent("toolu_1", null) { Exception = new ArgumentException("documentId must be a valid UUID") };
        var emptyFailure = new FunctionResultContent("toolu_2", null) { Exception = new InvalidOperationException(" ") };
        var body = await Send(
            new ChatMessage(ChatRole.User, "question"),
            new ChatMessage(ChatRole.Assistant, [new TextContent("   "),
                new FunctionCallContent("toolu_1", "search_document", new Dictionary<string, object?> { ["documentId"] = "x" }),
                new FunctionCallContent("toolu_2", "search_document", null)]),
            new ChatMessage(ChatRole.Tool, [failed, emptyFailure]),
            new ChatMessage(ChatRole.User, "   "));

        AssertValidMessagesBody(body);
        var results = body.GetProperty("messages")[2].GetProperty("content").EnumerateArray().ToList();
        Assert.All(results, r => Assert.True(r.GetProperty("is_error").GetBoolean()));
        Assert.Contains("valid UUID", results[0].GetProperty("content").GetString());
        Assert.Equal(3, body.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task InvalidRequestErrorsCarryAnthropicsExplanationButNeverTheKey()
    {
        const string requestBody = """{"type":"error","error":{"type":"invalid_request_error","message":"messages.3.content.0: Expected `thinking`, but found `text`. key sk-ant-api03-SECRET"},"request_id":"req_011ChRHXasp3gwdhJxhhoywX"}""";
        using var client = Client(new Handler(requestBody, HttpStatusCode.BadRequest));

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("HTTP 400 (invalid_request_error), request id req_011ChRHXasp3gwdhJxhhoywX.", error.Message);
        Assert.Contains("messages.3.content.0: Expected `thinking`, but found `text`.", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("SECRET", (string)error.Data["anthropic.error_message"]!);
    }

    private sealed class Handler(string content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
