using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Withheld tools (<c>defer_loading</c>) and the system message that offers them (<c>tool_addition</c>).</summary>
public sealed class AnthropicToolChangeTests
{
    private static AIFunction Tool(string name, bool deferred = false) => AIFunctionFactory.Create(() => "r", new AIFunctionFactoryOptions
    {
        Name = name,
        AdditionalProperties = deferred ? new Dictionary<string, object?> { ["lari.tool.defer_loading"] = true } : null
    });

    private static ChatOptions Options() => new() { Tools = [Tool("read_skill"), Tool("search_invoices", deferred: true)] };

    // The marker as a stored message brings it back: JSON.
    private static List<ChatMessage> Conversation() =>
    [
        new(ChatRole.User, "question"),
        new(ChatRole.Assistant, [new FunctionCallContent("toolu_1", "read_skill", new Dictionary<string, object?>())]),
        new(ChatRole.Tool,
        [
            new FunctionResultContent("toolu_1", "instructions")
            {
                AdditionalProperties = new() { ["lari.tool.additions"] = JsonSerializer.SerializeToElement(new[] { "search_invoices" }) }
            }
        ]),
    ];

    private static async Task<(JsonElement Body, string? Beta)> SendAsync(string model, List<ChatMessage> messages, bool toolChanges = true)
    {
        var handler = new CapturingHandler();
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = model, MaxOutputTokens = 1024, MidConversationToolChanges = toolChanges, ServerSideFallback = true }, new HttpClient(handler));
        await client.GetResponseAsync(messages, Options(), TestContext.Current.CancellationToken);
        return (handler.Body, handler.Beta);
    }

    [Fact]
    public async Task ToolAddition_FollowsTheToolResultAndStaysThereOnLaterRequests()
    {
        var messages = Conversation();
        var (first, beta) = await SendAsync("claude-opus-5-5", messages);
        messages.Add(new ChatMessage(ChatRole.Assistant, "done"));
        messages.Add(new ChatMessage(ChatRole.User, "again"));
        var (second, _) = await SendAsync("claude-opus-5-5", messages);

        Assert.Equal("server-side-fallback-2026-07-01,inline-tools-2026-09-15", beta);
        Assert.True(first.GetProperty("tools")[1].GetProperty("defer_loading").GetBoolean());
        Assert.False(first.GetProperty("tools")[0].TryGetProperty("defer_loading", out _));
        var sent = first.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToList();
        Assert.Equal(4, sent.Count);
        var addition = first.GetProperty("messages")[3];
        Assert.Equal("system", addition.GetProperty("role").GetString());
        Assert.Equal("search_invoices", addition.GetProperty("content")[0].GetProperty("tool").GetProperty("name").GetString());
        Assert.Equal(sent, second.GetProperty("messages").EnumerateArray().Take(4).Select(message => message.GetRawText()).ToList());
    }

    [Fact]
    public async Task ModelWithoutToolChanges_GetsTheOfferedToolPlainlyAndNoSystemMessage()
    {
        var (body, beta) = await SendAsync("claude-sonnet-5", Conversation());

        Assert.Null(beta);
        Assert.Equal(2, body.GetProperty("tools").GetArrayLength());
        Assert.False(body.GetProperty("tools")[1].TryGetProperty("defer_loading", out _));
        Assert.Equal(3, body.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task ModelWithoutToolChanges_DoesNotGetAWithheldToolNothingOffered()
    {
        var (body, _) = await SendAsync("claude-sonnet-5", [new ChatMessage(ChatRole.User, "question")]);

        Assert.Equal(1, body.GetProperty("tools").GetArrayLength());
    }

    // A conversation recorded with the option on (it carries the offer markers) and one older than the feature.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionOff_AnOldConversationContinuesAsBefore(bool offerMarkers)
    {
        var messages = Conversation();
        if (!offerMarkers)
        {
            ((FunctionResultContent)messages[2].Contents[0]).AdditionalProperties = null;
        }

        messages.Add(new ChatMessage(ChatRole.Assistant, "done"));
        messages.Add(new ChatMessage(ChatRole.User, "again"));
        var (body, beta) = await SendAsync("claude-opus-5-5", messages, toolChanges: false);

        Assert.Equal("server-side-fallback-2026-07-01", beta);
        Assert.Equal(
            ["user", "assistant", "user", "assistant", "user"],
            body.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("role").GetString()!).ToArray());
        Assert.DoesNotContain(body.GetProperty("tools").EnumerateArray(), tool => tool.TryGetProperty("defer_loading", out _));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public JsonElement Body { get; private set; }

        public string? Beta { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Body = json.RootElement.Clone();
            Beta = request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(",", values) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"msg_1","model":"claude-test","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn"}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
