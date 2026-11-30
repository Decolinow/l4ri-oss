using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// Anthropic signs a thinking block against the prefix it was produced for (system, tools, the messages before it).
/// The fake below does the same: the signature it issues is a hash of that prefix and it answers HTTP 400 when a replayed
/// block's prefix differs. A two-round tool loop built by the real body builder must replay the block without a retry when the
/// prefix is append-only, and the drop-and-retry safety net must still recover when it is not.
/// </summary>
public sealed class AnthropicPrefixStabilityTests
{
    private static AIFunction Tool(string name) => AIFunctionFactory.Create((string key) => "r", name, "Tool " + name);

    private static ChatOptions Options(params string[] tools) => new() { Tools = tools.Select(name => (AITool)Tool(name)).ToList() };

    private static AnthropicChatClient Client(HttpMessageHandler handler) =>
        new(new AnthropicOptions { ApiKey = "key", Model = "claude-test", MaxOutputTokens = 8192, ThinkingBudgetTokens = 2048 }, new HttpClient(handler));

    private static readonly ChatMessage[] Round1 =
    [
        new(ChatRole.System, "You are an agent."),
        new(ChatRole.User, "<DURABLE_MEMORY_CONTEXT> recalled"),
        new(ChatRole.User, "question"),
    ];

    private static List<ChatMessage> Round2(ChatResponse first)
    {
        var messages = new List<ChatMessage>(Round1);
        messages.AddRange(first.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_1", "{\"hits\":[]}")]));
        return messages;
    }

    [Fact]
    public async Task PrefixStability_AppendOnlyRounds_ReplayTheSignedThinkingBlockWithoutARetry()
    {
        var handler = new SigningHandler();
        using var client = Client(handler);

        var first = await client.GetResponseAsync(Round1, Options("lookup_note", "read_skill"), TestContext.Current.CancellationToken);
        // Round 2 offers the same tools, the new tool of the skill at the end, and the earlier messages plus the new ones.
        var second = await client.GetResponseAsync(Round2(first), Options("lookup_note", "read_skill", "search_invoices"), TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Requests);
        Assert.Equal(0, handler.Refusals);
        Assert.False(second.AdditionalProperties?.ContainsKey("lari.anthropic.thinking_blocks_dropped") ?? false);
        Assert.Equal("done", second.Text);
    }

    [Fact]
    public async Task PrefixStability_AnOpenToolRoundWhoseSignedBlockWasCleared_IsSentWithThinkingOffAndNeverRefused()
    {
        var handler = new SigningHandler();
        using var client = Client(handler);

        var first = await client.GetResponseAsync(Round1, Options("lookup_note"), TestContext.Current.CancellationToken);
        // The runtime cleared the signed payload because a skill added tools; the readable reasoning stays.
        Lari.AI.Runtime.Agents.Application.ThinkingReplay.Reset(first.Messages.ToList());
        var second = await client.GetResponseAsync(Round2(first), Options("lookup_note", "search_invoices"), TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.Refusals);
        Assert.Equal(2, handler.Requests);
        Assert.Equal("disabled", handler.LastThinkingType);
        Assert.Equal("enabled", handler.FirstThinkingType);
        Assert.Equal("done", second.Text);
    }

    [Fact]
    public async Task PrefixStability_ADifferentToolOrderInRoundTwo_IsRefusedAndRecoveredByDroppingTheBlocks()
    {
        // What the runtime did before the prefix-stability fix when a skill added tools in the middle of the list (before the delegation functions).
        var handler = new SigningHandler();
        using var client = Client(handler);

        var first = await client.GetResponseAsync(Round1, Options("lookup_note", "read_skill", "delegate_to_x"), TestContext.Current.CancellationToken);
        var second = await client.GetResponseAsync(Round2(first), Options("lookup_note", "read_skill", "search_invoices", "delegate_to_x"), TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.Refusals);
        Assert.Equal(3, handler.Requests);
        Assert.True(second.AdditionalProperties?.ContainsKey("lari.anthropic.thinking_blocks_dropped"));
        Assert.Equal("done", second.Text);
    }

    [Fact]
    public async Task PrefixStability_AChangedSystemOrEarlierMessage_IsRefusedByTheFake()
    {
        var handler = new SigningHandler();
        using var client = Client(handler);
        var first = await client.GetResponseAsync(Round1, Options("lookup_note"), TestContext.Current.CancellationToken);
        var changed = Round2(first);
        // The recalled-memory block of round 1 is missing in round 2 (the block that was not stored with the turn).
        changed.RemoveAt(1);

        await client.GetResponseAsync(changed, Options("lookup_note"), TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.Refusals);
    }

    [Fact]
    public async Task PrefixStability_RoundsAfterACompaction_ReplayOnlyTheNewSignedBlockWithoutARetry()
    {
        // A compaction rewrote the history (summary first) and the runtime cleared the old signed payload: the earlier
        // assistant turn is replayed with no thinking block. The model then signs a new block for the new prefix.
        var handler = new SigningHandler { ToolRoundsBeforeAnswer = 2 };
        using var client = Client(handler);
        var compacted = new List<ChatMessage>
        {
            new(ChatRole.System, "You are an agent."),
            new(ChatRole.User, "Earlier context was compacted. Preserve these excerpts: the user asked about invoices."),
            new(ChatRole.User, "question"),
            new(ChatRole.Assistant, [new TextReasoningContent("hmm"), new FunctionCallContent("toolu_0", "lookup_note", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_0", "{\"hits\":[]}")]),
        };

        var first = await client.GetResponseAsync(compacted, Options("lookup_note"), TestContext.Current.CancellationToken);
        var next = new List<ChatMessage>(compacted);
        next.AddRange(first.Messages);
        next.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_1", "{\"hits\":[1]}")]));
        var second = await client.GetResponseAsync(next, Options("lookup_note"), TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.Refusals);
        Assert.Equal(2, handler.Requests);
        Assert.Equal([0, 1], handler.ThinkingBlocksSeen);
        Assert.False(first.AdditionalProperties?.ContainsKey("lari.anthropic.thinking_blocks_dropped") ?? false);
        Assert.False(second.AdditionalProperties?.ContainsKey("lari.anthropic.thinking_blocks_dropped") ?? false);
        Assert.Equal("done", second.Text);
    }

    [Fact]
    public async Task PrefixStability_ThinkingBlockFromBeforeACompaction_IsStillRecoveredByTheRetry()
    {
        var handler = new SigningHandler();
        using var client = Client(handler);
        var first = await client.GetResponseAsync(Round1, Options("lookup_note"), TestContext.Current.CancellationToken);
        // A history that was compacted without the reset: the summary replaced the memory block, the signed block stayed.
        var stale = Round2(first);
        stale[1] = new ChatMessage(ChatRole.User, "Earlier context was compacted. Preserve these excerpts: recalled");

        var dropped = new List<(long Value, string? Reason)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AnthropicDiagnostics.MeterName && instrument.Name == "lari.anthropic.thinking_blocks_dropped")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? reason = null;
            foreach (var tag in tags) if (tag.Key == "reason") reason = tag.Value?.ToString();
            lock (dropped) dropped.Add((value, reason));
        });
        listener.Start();

        var second = await client.GetResponseAsync(stale, Options("lookup_note"), TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.Refusals);
        Assert.Equal("done", second.Text);
        Assert.True(second.AdditionalProperties?.ContainsKey("lari.anthropic.thinking_blocks_dropped"));
        // The meter is process-wide and other tests drop blocks too, so this checks the counter moved with this reason.
        lock (dropped)
        {
            Assert.NotEmpty(dropped);
            Assert.All(dropped, entry => Assert.Equal(AnthropicDiagnostics.ReasonBindingMismatch, entry.Reason));
        }
    }

    private sealed class SigningHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public int Refusals { get; private set; }

        /// <summary>How many tool results the conversation must hold before the fake answers with text instead of another tool call.</summary>
        public int ToolRoundsBeforeAnswer { get; init; } = 1;

        /// <summary>Thinking blocks each accepted request carried.</summary>
        public List<int> ThinkingBlocksSeen { get; } = [];

        public string? FirstThinkingType { get; private set; }

        public string? LastThinkingType { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
            var messages = body.GetProperty("messages").EnumerateArray().ToList();
            LastThinkingType = body.TryGetProperty("thinking", out var thinkingParameter) ? thinkingParameter.GetProperty("type").GetString() : null;
            FirstThinkingType ??= LastThinkingType;
            for (var i = 0; i < messages.Count; i++)
            {
                foreach (var block in messages[i].GetProperty("content").EnumerateArray())
                {
                    if (block.GetProperty("type").GetString() == "thinking"
                        && !IsValid(body, i, block.GetProperty("signature").GetString()!))
                    {
                        Refusals++;
                        return Json(HttpStatusCode.BadRequest,
                            """{"type":"error","error":{"type":"invalid_request_error","message":"messages.1.content.0: Invalid `signature` in `thinking` block. The block is bound to a different conversation."}}""");
                    }
                }
            }

            ThinkingBlocksSeen.Add(messages.Sum(message => message.GetProperty("content").EnumerateArray()
                .Count(block => block.GetProperty("type").GetString() == "thinking")));
            var toolResults = messages.Sum(message => message.GetProperty("content").EnumerateArray()
                .Count(block => block.GetProperty("type").GetString() == "tool_result"));
            if (toolResults >= ToolRoundsBeforeAnswer)
            {
                return Json(HttpStatusCode.OK, """{"id":"m2","model":"claude-test","stop_reason":"end_turn","content":[{"type":"text","text":"done"}],"usage":{"input_tokens":1,"output_tokens":1}}""");
            }

            var toolCount = body.TryGetProperty("tools", out var offered) ? offered.GetArrayLength() : 0;
            var signature = toolCount + ":" + Sign(body, messages.Count, toolCount);
            return Json(HttpStatusCode.OK,
                "{\"id\":\"m1\",\"model\":\"claude-test\",\"stop_reason\":\"tool_use\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"hmm\",\"signature\":\"" + signature + "\"},{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"lookup_note\",\"input\":{\"key\":\"k\"}}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}");
        }

        /// <summary>
        /// The block was signed for "<c>n</c> tools, then these messages": it stays valid when the request still starts with
        /// the same system, the same first n tools in the same order and the same earlier messages. A tool appended at the end
        /// is accepted by this model of the API (the live behaviour is checked separately); a reordered or removed tool is not.
        /// </summary>
        private static bool IsValid(JsonElement body, int messageIndex, string signature)
        {
            var parts = signature.Split(':');
            return int.TryParse(parts[0], out var toolCount) && parts.Length == 2 && parts[1] == Sign(body, messageIndex, toolCount);
        }

        private static string Sign(JsonElement body, int messageCount, int toolCount)
        {
            var prefix = new StringBuilder();
            prefix.Append(body.TryGetProperty("system", out var system) ? system.GetRawText() : string.Empty).Append('|');
            if (body.TryGetProperty("tools", out var tools))
                foreach (var tool in tools.EnumerateArray().Take(toolCount)) prefix.Append(tool.GetRawText()).Append('|');
            foreach (var message in body.GetProperty("messages").EnumerateArray().Take(messageCount))
                prefix.Append(message.GetRawText()).Append('|');
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix.ToString())));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string content)
            => new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    }
}
