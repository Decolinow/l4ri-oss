using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Mid-conversation system messages and message threads: what goes over the wire with each option on and off.</summary>
public sealed class AnthropicSystemAndThreadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Threads are remembered process-wide by API key and base URL, so every client here has its own key.
    private static AnthropicChatClient Client(Handler handler, bool systemMessages = false, bool threads = false)
        => new(new AnthropicOptions
        {
            ApiKey = Guid.NewGuid().ToString("N"),
            Model = "claude-opus-5-5",
            MaxOutputTokens = 1024,
            MidConversationSystemMessages = systemMessages,
            MessageThreads = threads
        }, new HttpClient(handler));

    private static List<ChatMessage> Conversation() =>
    [
        new(ChatRole.System, "original"),
        new(ChatRole.User, "question"),
    ];

    private static List<ChatMessage> NextTurn(List<ChatMessage> messages)
        => [.. messages, new(ChatRole.Assistant, "ok"), new(ChatRole.User, "again")];

    [Fact]
    public async Task ALaterSystemMessage_StaysInItsPlace()
    {
        var handler = new Handler();
        using var client = Client(handler, systemMessages: true);

        await client.GetResponseAsync([.. Conversation(), new ChatMessage(ChatRole.System, "changed")], cancellationToken: Ct);

        var body = handler.Bodies[0];
        Assert.DoesNotContain("changed", body.GetProperty("system").GetRawText(), StringComparison.Ordinal);
        var last = body.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("system", last.GetProperty("role").GetString());
        Assert.Equal("changed", last.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task WithTheOptionOff_EverySystemMessageMakesTheSystemField()
    {
        var handler = new Handler();
        using var client = Client(handler);

        await client.GetResponseAsync([.. Conversation(), new ChatMessage(ChatRole.System, "changed")], cancellationToken: Ct);

        Assert.Contains("changed", handler.Bodies[0].GetProperty("system").GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Bodies[0].GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task AnEffortChange_IsItsOwnMessageWithItsBeta()
    {
        var handler = new Handler();
        using var client = Client(handler, systemMessages: true);
        var effort = new ChatMessage(ChatRole.System, string.Empty)
        {
            AdditionalProperties = new() { ["lari.system.effort"] = nameof(ReasoningEffort.High) }
        };

        await client.GetResponseAsync([.. Conversation(), effort], cancellationToken: Ct);

        var last = handler.Bodies[0].GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("system", last.GetProperty("role").GetString());
        Assert.Equal("high", last.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Contains("mid-conversation-output-config-2026-07-01", handler.Betas[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALaterRequest_ContinuesTheThreadWithOnlyItsNewMessages()
    {
        var handler = new Handler();
        using var client = Client(handler, threads: true);
        var first = Conversation();

        await client.GetResponseAsync(first, cancellationToken: Ct);
        await client.GetResponseAsync(NextTurn(first), cancellationToken: Ct);

        Assert.Equal("create", handler.Bodies[0].GetProperty("thread").GetProperty("type").GetString());
        var second = handler.Bodies[1];
        Assert.Equal("continue", second.GetProperty("thread").GetProperty("type").GetString());
        Assert.Equal("msg_1", second.GetProperty("thread").GetProperty("previous_message_id").GetString());
        Assert.Equal(1, second.GetProperty("messages").GetArrayLength());
        Assert.False(second.TryGetProperty("system", out _));
        Assert.All(handler.Betas, beta => Assert.Contains("message-threads-2026-08-12", beta, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHistoryThatNoLongerMatches_StartsANewThread()
    {
        var handler = new Handler();
        using var client = Client(handler, threads: true);
        var first = Conversation();
        await client.GetResponseAsync(first, cancellationToken: Ct);
        first[1] = new ChatMessage(ChatRole.User, "edited question");

        await client.GetResponseAsync(NextTurn(first), cancellationToken: Ct);

        Assert.Equal("create", handler.Bodies[1].GetProperty("thread").GetProperty("type").GetString());
        Assert.Equal(3, handler.Bodies[1].GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task AThreadTheApiCannotContinue_IsSentAgainInFull()
    {
        var handler = new Handler { RefuseContinue = true };
        using var client = Client(handler, threads: true);
        var first = Conversation();
        await client.GetResponseAsync(first, cancellationToken: Ct);

        var response = await client.GetResponseAsync(NextTurn(first), cancellationToken: Ct);

        Assert.Equal("ok", response.Text);
        Assert.Equal(3, handler.Bodies.Count);
        Assert.Equal("create", handler.Bodies[2].GetProperty("thread").GetProperty("type").GetString());
        Assert.Equal(3, handler.Bodies[2].GetProperty("messages").GetArrayLength());
        Assert.True(handler.Bodies[2].TryGetProperty("system", out _));
    }

    [Fact]
    public async Task ChangedTools_StartANewThread()
    {
        var handler = new Handler();
        using var client = Client(handler, threads: true);
        var first = Conversation();
        await client.GetResponseAsync(first, cancellationToken: Ct);
        var tool = AIFunctionFactory.Create(() => "found", "lookup");

        await client.GetResponseAsync(NextTurn(first), new ChatOptions { Tools = [tool] }, Ct);

        Assert.Equal("create", handler.Bodies[1].GetProperty("thread").GetProperty("type").GetString());
        Assert.Equal(3, handler.Bodies[1].GetProperty("messages").GetArrayLength());
        Assert.True(handler.Bodies[1].TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task WithThreadsOff_NothingAboutThreadsIsSent()
    {
        var handler = new Handler();
        using var client = Client(handler);

        await client.GetResponseAsync(Conversation(), cancellationToken: Ct);

        Assert.False(handler.Bodies[0].TryGetProperty("thread", out _));
        Assert.DoesNotContain("message-threads", handler.Betas[0], StringComparison.Ordinal);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<JsonElement> Bodies { get; } = [];
        public List<string> Betas { get; } = [];
        public bool RefuseContinue { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = json.RootElement.Clone();
            Bodies.Add(body);
            Betas.Add(request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(",", values) : string.Empty);
            if (RefuseContinue && body.TryGetProperty("thread", out var thread) && thread.GetProperty("type").GetString() == "continue")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(
                        """{"type":"error","error":{"type":"not_found_error","message":"thread not found"}}""", Encoding.UTF8, "application/json")
                };
            }

            var answer = """{"id":"msg_N","model":"claude-test","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn"}"""
                .Replace("msg_N", $"msg_{Bodies.Count}", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
