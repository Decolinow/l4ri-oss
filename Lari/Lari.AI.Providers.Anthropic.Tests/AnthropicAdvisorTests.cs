using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>The advisor tool: when it is declared, what it costs and how its turn is repeated.</summary>
public sealed class AnthropicAdvisorTests
{
    private const string Consulted = """
        data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-5-5","usage":{"input_tokens":10,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","id":"srvtoolu_1","name":"advisor","input":{}}}

        data: {"type":"content_block_stop","index":0}

        data: {"type":"content_block_start","index":1,"content_block":{"type":"advisor_tool_result","tool_use_id":"srvtoolu_1","content":{"type":"advisor_redacted_result","encrypted_content":"abc"}}}

        data: {"type":"content_block_stop","index":1}

        data: {"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}

        data: {"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"done"}}

        data: {"type":"content_block_stop","index":2}

        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":30,"output_tokens":20,"iterations":[{"type":"message","input_tokens":10,"output_tokens":5},{"type":"advisor_message","model":"claude-opus-5-5","input_tokens":800,"output_tokens":1600},{"type":"message","input_tokens":20,"output_tokens":15}]}}

        data: {"type":"message_stop"}


        """;

    [Fact]
    public async Task TheAdvisorIsDeclared_ItsUsageIsCountedApart_AndItsTurnIsRepeated()
    {
        var (client, requests) = Client();
        var options = Asking("claude-opus-5-5", 2);

        var response = await client.GetStreamingResponseAsync([new(ChatRole.User, "q")], options, TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);
        var history = new List<ChatMessage> { new(ChatRole.User, "q"), response.Messages[0], new(ChatRole.User, "again") };
        await client.GetStreamingResponseAsync(history, options, TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);
        await client.GetStreamingResponseAsync(history, null, TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        var (body, beta) = requests[0];
        var tool = body.GetProperty("tools")[0];
        Assert.Equal("advisor_20260301", tool.GetProperty("type").GetString());
        Assert.Equal("claude-opus-5-5", tool.GetProperty("model").GetString());
        Assert.Equal(2, tool.GetProperty("max_uses").GetInt32());
        Assert.Equal(ChatRequestOptions.AdvisorMaxOutputTokens, tool.GetProperty("max_tokens").GetInt32());
        Assert.Contains("advisor-tool-2026-03-01", beta);
        Assert.Equal(30, response.Usage!.InputTokenCount);
        Assert.Equal(1, response.Usage.AdditionalCounts!["advisor_calls"]);
        Assert.Equal(800, response.Usage.AdditionalCounts["advisor_input_tokens"]);
        Assert.Equal(1600, response.Usage.AdditionalCounts["advisor_output_tokens"]);
        Assert.Contains("advisor_tool_result", requests[1].Body.GetProperty("messages")[1].GetRawText());
        // Without the tool the API refuses the advisor blocks, so they are left out.
        Assert.DoesNotContain("advisor", requests[2].Body.GetRawText());
    }

    [Theory]
    [InlineData("claude-opus-4-8")] // Weaker than the executor's accepted advisors.
    [InlineData(null)]
    public async Task WithoutAUsableAdvisor_TheRequestIsUnchanged(string? advisor)
    {
        var (client, requests) = Client();

        await client.GetStreamingResponseAsync([new(ChatRole.User, "q")], advisor is null ? null : Asking(advisor, 3), TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        Assert.False(requests[0].Body.TryGetProperty("tools", out _));
        Assert.DoesNotContain("advisor-tool", requests[0].Beta);
    }

    [Theory]
    [InlineData("claude-sonnet-5-5", "claude-opus-5-5", true)]
    [InlineData("claude-sonnet-5-5", "claude-opus-4-8", false)]
    [InlineData("claude-haiku-4-5-20251001", "claude-sonnet-4-6", true)]
    [InlineData("claude-opus-5-5", "claude-sonnet-5-5", false)]
    [InlineData("claude-fable-5-2", "claude-fable-5-1", false)]
    [InlineData("gpt-5", "claude-opus-5-5", false)]
    [InlineData(null, "claude-opus-5-5", true)]
    [InlineData(null, "claude-haiku-5-5", true)]
    [InlineData(null, "claude-haiku-4-5", false)]
    public void PairsFollowTheCompatibilityTable(string? executor, string advisor, bool allowed)
        => Assert.Equal(allowed, AnthropicModelRules.CanAdvise(advisor, executor));

    private static ChatOptions Asking(string advisor, int maxUses) => new()
    {
        AdditionalProperties = new() { [ChatRequestOptions.AdvisorModel] = advisor, [ChatRequestOptions.AdvisorMaxUses] = maxUses }
    };

    private static (AnthropicChatClient Client, List<(JsonElement Body, string Beta)> Requests) Client()
    {
        var requests = new List<(JsonElement, string)>();
        var handler = new FakeHttpMessageHandler(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            requests.Add((body.RootElement.Clone(), request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(",", values) : string.Empty));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Consulted, Encoding.UTF8, "text/event-stream") };
        });
        return (new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "claude-sonnet-5-5", MaxRetries = 0 }, new HttpClient(handler)), requests);
    }
}
