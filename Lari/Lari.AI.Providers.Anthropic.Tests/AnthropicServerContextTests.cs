using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicServerContextTests
{
    private const string CompactionKey = "lari.context.server_compaction";
    private const string ClearingKey = "lari.context.clear_tool_uses";
    private const string Block = """{"type":"compaction","content":"Summary so far"}""";

    private static readonly string Compacted =
        """{"id":"m1","model":"claude-opus-5-5","stop_reason":"end_turn","content":[""" + Block + """,{"type":"text","text":"ok"}],"usage":{"input_tokens":20,"output_tokens":5,"iterations":[{"type":"compaction","input_tokens":900,"output_tokens":40},{"type":"message","input_tokens":20,"output_tokens":5}]}}""";

    [Fact]
    public async Task CompactionIsAskedForBilledAndSentBack()
    {
        var handler = new Handler(Compacted);
        using var client = Client(handler, "claude-opus-5-5");
        var options = Options(CompactionKey, 150_000);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, TestContext.Current.CancellationToken);

        Assert.Contains("compact-2026-01-12", handler.Beta);
        Assert.Equal(920, response.Usage!.InputTokenCount);
        Assert.Equal(45, response.Usage.OutputTokenCount);
        using (var first = JsonDocument.Parse(handler.Body!))
        {
            var edit = first.RootElement.GetProperty("context_management").GetProperty("edits")[0];
            Assert.Equal("compact_20260112", edit.GetProperty("type").GetString());
            Assert.Equal(150_000, edit.GetProperty("trigger").GetProperty("value").GetInt32());
            Assert.Contains("Do not call any tool", edit.GetProperty("instructions").GetString(), StringComparison.Ordinal);
        }

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi"), response.Messages[0], new ChatMessage(ChatRole.User, "more")],
            options, TestContext.Current.CancellationToken);

        using var second = JsonDocument.Parse(handler.Body!);
        using var sent = JsonDocument.Parse(Block);
        Assert.True(JsonElement.DeepEquals(sent.RootElement, second.RootElement.GetProperty("messages")[1].GetProperty("content")[0]));
    }

    [Fact]
    public async Task ARequestThatDoesNotAskForCompactionLeavesTheBlockOut()
    {
        var handler = new Handler(Compacted);
        using var client = Client(handler, "claude-opus-5-5");
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options(CompactionKey, 150_000), TestContext.Current.CancellationToken);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi"), response.Messages[0], new ChatMessage(ChatRole.User, "more")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("compaction", handler.Body);
        Assert.Null(handler.Beta);
    }

    [Fact]
    public async Task ACompactionWithoutASummaryIsNotSentBackAndTheHistoryStays()
    {
        var handler = new Handler("""{"id":"m1","model":"x","stop_reason":"end_turn","content":[{"type":"compaction","content":null},{"type":"text","text":"ok"}]}""");
        using var client = Client(handler, "claude-opus-5-5");
        var options = Options(CompactionKey, 150_000);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, TestContext.Current.CancellationToken);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi"), response.Messages[0], new ChatMessage(ChatRole.User, "more")],
            options, TestContext.Current.CancellationToken);

        using var body = System.Text.Json.JsonDocument.Parse(handler.Body!);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.DoesNotContain("\"type\":\"compaction\"", messages.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClearingToolUsesSendsItsEditAndHeader()
    {
        var handler = new Handler("""{"id":"m1","model":"x","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"context_management":{"applied_edits":[{"type":"clear_tool_uses_20250919","cleared_tool_uses":4}]}}""");
        using var client = Client(handler, "claude-opus-5-5");
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options(ClearingKey, 100_000), TestContext.Current.CancellationToken);

        Assert.Equal("context-management-2025-06-27", handler.Beta);
        Assert.Contains("clear_tool_uses_20250919", handler.Body);
        Assert.Equal(4L, response.AdditionalProperties!["lari.anthropic.cleared_tool_uses"]);
    }

    [Theory]
    [InlineData("claude-haiku-4-5", AnthropicOptions.DefaultBaseUrl)]
    [InlineData("claude-opus-5-5", "https://gateway.example.test")]
    public async Task OtherModelsAndHostsSendNoContextEdit(string model, string baseUrl)
    {
        var handler = new Handler("""{"id":"m1","model":"x","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}""");
        using var client = Client(handler, model, baseUrl);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options(CompactionKey, 150_000), TestContext.Current.CancellationToken);

        Assert.DoesNotContain("context_management", handler.Body);
        var supports = (Func<string?, bool>)client.GetService(typeof(Func<string?, bool>), "lari.context.server_edits")!;
        Assert.False(supports(model));
    }

    private static ChatOptions Options(string key, int trigger)
        => new() { AdditionalProperties = new AdditionalPropertiesDictionary { [key] = trigger } };

    private static AnthropicChatClient Client(HttpMessageHandler handler, string model, string baseUrl = AnthropicOptions.DefaultBaseUrl)
        => new(new AnthropicOptions { ApiKey = "test-key", Model = model, BaseUrl = baseUrl, ServerSideFallback = false }, new HttpClient(handler));

    private sealed class Handler(string response) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? Beta { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Beta = request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(",", values) : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
