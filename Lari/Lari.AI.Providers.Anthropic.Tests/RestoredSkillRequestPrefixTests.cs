using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.Extensions.AI;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// A skill read in one turn is restored at the start of the next turn of the session. The provider caches a prefix (tools, system,
/// messages), so the first request body of the later turn must begin with exactly the bytes the last request of the earlier turn sent.
/// This runs the real runtime with the real Anthropic body builder and compares the request bodies, not only the tool names.
/// </summary>
public sealed class RestoredSkillRequestPrefixTests
{
    private const string Tenant = "tenant-a";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFirstRequestOfARestoredTurn_StartsWithTheBytesTheLastRequestOfThePreviousTurnSent(bool historyReadLikeFromADatabase)
    {
        var bodies = new List<JsonElement>();
        var script = new Queue<string>(
        [
            Tool("toolu_1", "get_random_number", """{"min":1,"max":9}""", "Step 1."),
            Tool("toolu_2", "search_skills", """{"query":"identifier"}""", "Step 2."),
            Tool("toolu_3", "read_skill", """{"key":"skill.one"}""", "Step 3."),
            Tool("toolu_4", "tool_one", "{}", "Step 4."),
            Text("Here is the identifier."),
            Tool("toolu_5", "tool_one", "{}", null),
            Text("Another identifier."),
        ]);
        var handler = new RecordingHandler(bodies, script);
        using var client = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5", MaxOutputTokens = 4096, PromptCaching = true, MidConversationToolChanges = true },
            new HttpClient(handler));

        var sessions = new InMemoryChatStore();
        var catalog = new InMemorySkillCatalog([new SkillDefinition
        {
            TenantId = string.Empty,
            Key = "skill.one",
            Description = "Use when an identifier is needed.",
            Instructions = "ONE-4471: call tool_one.",
            AllowedTools = ["tool_one"]
        }]);
        var activations = new InMemorySkillActivationStore();
        var runs = new InMemoryRunStore();
        var agent = AgentDefinitions.CreateDefault(
            "skill-agent", "Uses skills.",
            skillBindings: [new AgentSkillBinding("skill.one")]) with
        {
            Tools = [new Lari.AI.Core.Tools.Domain.ToolDescriptor("get_random_number", "Gets a random number.", [])],
            TenantId = Tenant,
            SystemPrompt = "Filler. Rules: use tools."
        };
        var registry = new InMemoryAgentRegistry([agent]);
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new SkillTools(catalog, activations, runs, registry, sessions), cancellationToken: TestContext.Current.CancellationToken);
        var granted = new Granted();
        await tools.RegisterAsync(granted.GetType(), granted, cancellationToken: TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runStore: runs,
            toolRegistry: tools,
            chatClientProvider: new DefaultChatClientProvider(client),
            skillCatalog: catalog,
            skillActivationStore: activations,
            sessionStore: sessions,
            messageStore: historyReadLikeFromADatabase ? new StoredShapeStore(sessions) : sessions);

        var session = new ChatSession(Guid.NewGuid(), Tenant, DateTimeOffset.UtcNow, "user-a");
        await sessions.UpsertAsync(session, TestContext.Current.CancellationToken);
        foreach (var input in new[] { "Work step by step: numbers, then search_skills \"identifier\", read_skill, tool_one.", "One more identifier please." })
        {
            await runtime.RunAsync(
                new AgentRunRequest(agent.Id, input) { TenantId = Tenant, UserId = "user-a", SessionId = session.Id.ToString() },
                TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        }

        // requests 0..4 are turn 1 (the last one, 4, carries the final answer request), request 5 is the first of turn 2.
        Assert.Equal(7, bodies.Count);
        var last = bodies[4];
        var next = bodies[5];
        Assert.Equal(last.GetProperty("tools").GetRawText(), next.GetProperty("tools").GetRawText());
        Assert.Equal(last.GetProperty("system").GetRawText(), next.GetProperty("system").GetRawText());
        var lastMessages = last.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToList();
        var nextMessages = next.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToList();
        for (var index = 0; index < lastMessages.Count; index++)
        {
            Assert.True(lastMessages[index] == nextMessages[index], $"message {index} differs:\nprevious: {lastMessages[index]}\nnext:     {nextMessages[index]}");
        }
    }

    private static string Text(string text) =>
        Stream("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
               "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":" + JsonSerializer.Serialize(text) + "}}",
               "{\"type\":\"content_block_stop\",\"index\":0}", "end_turn");

    private static string Tool(string id, string name, string inputJson, string? preamble)
    {
        var events = new List<string>();
        var index = 0;
        if (preamble is not null)
        {
            events.Add("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}");
            events.Add("{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":" + JsonSerializer.Serialize(preamble) + "}}");
            events.Add("{\"type\":\"content_block_stop\",\"index\":0}");
            index = 1;
        }

        events.Add("{\"type\":\"content_block_start\",\"index\":" + index + ",\"content_block\":{\"type\":\"tool_use\",\"id\":\"" + id + "\",\"name\":\"" + name + "\",\"input\":{}}}");
        events.Add("{\"type\":\"content_block_delta\",\"index\":" + index + ",\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":" + JsonSerializer.Serialize(inputJson) + "}}");
        events.Add("{\"type\":\"content_block_stop\",\"index\":" + index + "}");
        return Stream([.. events, "tool_use"]);
    }

    private static string Stream(params string[] eventsAndStop)
    {
        var stop = eventsAndStop[^1];
        var builder = new StringBuilder();
        builder.Append("data: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"model\":\"claude-haiku-5-5\",\"usage\":{\"input_tokens\":5,\"output_tokens\":1}}}\n\n");
        foreach (var item in eventsAndStop[..^1]) builder.Append("data: ").Append(item).Append("\n\n");
        builder.Append($"data: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{stop}\"}},\"usage\":{{\"output_tokens\":2}}}}\n\n");
        builder.Append("data: {\"type\":\"message_stop\"}\n\n");
        return builder.ToString();
    }

    private sealed class RecordingHandler(List<JsonElement> bodies, Queue<string> script) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(script.Dequeue(), Encoding.UTF8, "text/event-stream") };
        }
    }

    /// <summary>
    /// Hands the history back the way a database does, not the way it was written: the keys of each tool call's arguments in another
    /// order (PostgreSQL jsonb sorts them by length) and the numbers as the stored type (long, double), nested objects as dictionaries.
    /// </summary>
    private sealed class StoredShapeStore(InMemoryChatStore inner) : IChatMessageStore
    {
        public ValueTask AddAsync(ChatMessageRecord message, CancellationToken cancellationToken = default) => inner.AddAsync(message, cancellationToken);

        public async ValueTask<IReadOnlyList<ChatMessageRecord>> GetHistoryAsync(Guid sessionId, string tenantId, int limit = 50, CancellationToken cancellationToken = default)
        {
            var history = await inner.GetHistoryAsync(sessionId, tenantId, limit, cancellationToken);
            return [.. history.Select(record => record with { AIContents = [.. record.AIContents.Select(AsStored)] })];
        }

        private static AIContent AsStored(AIContent content)
        {
            if (content is not FunctionCallContent { Arguments: { Count: > 0 } arguments } call) return content;
            var stored = new Dictionary<string, object?>();
            foreach (var pair in arguments.Reverse())
                stored[pair.Key] = pair.Value is JsonElement { ValueKind: JsonValueKind.Number } number
                    ? (number.TryGetInt64(out var whole) ? whole : number.GetDouble())
                    : pair.Value;
            return new FunctionCallContent(call.CallId, call.Name, stored);
        }
    }

    private sealed class Granted
    {
        [Description("Gets a random number.")]
        [LariTool("get_random_number")]
        public string Random([Description("Minimum.")] int min, [Description("Maximum.")] int max) => "7";

        [Description("Issues an identifier.")]
        [LariTool("tool_one")]
        public string One() => "11111111-1111-1111-1111-111111111111";
    }
}
