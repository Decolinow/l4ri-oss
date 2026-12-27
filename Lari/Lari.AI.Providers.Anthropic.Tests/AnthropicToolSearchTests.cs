using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Tools the model finds with the server-side tool search, and the search blocks replayed with the history.</summary>
public sealed class AnthropicToolSearchTests
{
    private const string Reply =
        """{"id":"msg_1","model":"claude-test","stop_reason":"tool_use","content":[{"type":"server_tool_use","id":"srvtoolu_1","name":"tool_search_tool_bm25","input":{"query":"invoices"}},{"type":"tool_search_tool_result","tool_use_id":"srvtoolu_1","content":{"type":"tool_search_tool_search_result","tool_references":[{"type":"tool_reference","tool_name":"tool_0"}]}},{"type":"tool_use","id":"toolu_1","name":"tool_0","input":{}}]}""";

    private static AIFunction Tool(string name, bool deferred) => AIFunctionFactory.Create(() => "r", new AIFunctionFactoryOptions
    {
        Name = name,
        AdditionalProperties = deferred ? new Dictionary<string, object?> { ["lari.tool.search_deferred"] = true } : null
    });

    private static ChatOptions Options() => new()
    {
        Tools = [Tool("read_skill", false), .. Enumerable.Range(0, 49).Select(index => (AITool)Tool($"tool_{index}", true))]
    };

    private static async Task<(JsonElement Body, string? Beta, ChatResponse Response)> SendAsync(string model, List<ChatMessage> messages)
    {
        var handler = new CapturingHandler();
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = model, MaxOutputTokens = 1024, ServerSideFallback = true }, new HttpClient(handler));
        var response = await client.GetResponseAsync(messages, Options(), TestContext.Current.CancellationToken);
        return (handler.Body, handler.Beta, response);
    }

    [Fact]
    public async Task FiftyTools_SendTheSearchToolAndWithholdTheMarkedOnes()
    {
        var (body, beta, _) = await SendAsync("claude-opus-5-5", [new ChatMessage(ChatRole.User, "question")]);

        var tools = body.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(51, tools.Count);
        Assert.Equal("tool_search_tool_bm25_20251119", tools[0].GetProperty("type").GetString());
        Assert.Equal(
            ["tool_search_tool_bm25", "read_skill"],
            tools.Where(tool => !tool.TryGetProperty("defer_loading", out _)).Select(tool => tool.GetProperty("name").GetString()!).ToArray());
        // Only the refusal fallback, which these models use by default: tool search needs no beta.
        Assert.Equal("server-side-fallback-2026-07-01", beta);
    }

    [Fact]
    public async Task SearchBlocks_AreReplayedAndTheToolListDoesNotChange()
    {
        List<ChatMessage> messages = [new ChatMessage(ChatRole.User, "question")];
        var (first, _, response) = await SendAsync("claude-opus-5-5", messages);
        messages.AddRange(response.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_1", "done")]));

        var (second, _, _) = await SendAsync("claude-opus-5-5", messages);

        Assert.Equal(first.GetProperty("tools").GetRawText(), second.GetProperty("tools").GetRawText());
        Assert.Equal(
            ["server_tool_use", "tool_search_tool_result", "tool_use"],
            second.GetProperty("messages")[1].GetProperty("content").EnumerateArray().Select(block => block.GetProperty("type").GetString()!).ToArray());
    }

    [Fact]
    public async Task ModelWithoutToolSearch_GetsTheWholeList()
    {
        var (body, _, _) = await SendAsync("claude-3-5-haiku", [new ChatMessage(ChatRole.User, "question")]);

        var tools = body.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(50, tools.Count);
        Assert.DoesNotContain(tools, tool => tool.TryGetProperty("defer_loading", out _));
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
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }
}
