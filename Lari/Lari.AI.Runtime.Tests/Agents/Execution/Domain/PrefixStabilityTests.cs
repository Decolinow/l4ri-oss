using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Anthropic binds a signed thinking block to the exact prefix (system, tools, every earlier message) it was
/// produced for, so a request must only ever grow at the end: round n+1 is round n plus the new messages, with the tools
/// of round n first and in the same order. These tests drive the real runtime through several model rounds (a memory
/// block injected, a skill read in round 1 that adds tools, signed reasoning in every assistant turn) and compare what the
/// model client receives in each round. Compaction and delegation are off unless a test says otherwise.
/// </summary>
public sealed class PrefixStabilityTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    [Fact]
    public async Task PrefixStability_SkillReadInRoundOneAndMemoryOn_EveryRoundExtendsThePreviousOne()
    {
        var rounds = await RunAsync(delegation: false);

        Assert.Equal(3, rounds.Count);
        AssertAppendOnly(rounds);
        // The skill tool is only offered once the skill was read (progressive disclosure is kept).
        Assert.DoesNotContain("search_invoices", rounds[0].Tools.Select(tool => tool.Name));
        Assert.Contains("search_invoices", rounds[1].Tools.Select(tool => tool.Name));
        // The memory block is part of every round, once, before the user message.
        Assert.All(rounds, round => Assert.Single(round.Messages, message => message.Contains("Relevant durable user memories", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PrefixStability_WithDelegationTargets_AppendsSkillToolsAfterTheDelegationFunctions()
    {
        var rounds = await RunAsync(delegation: true);

        Assert.Equal(3, rounds.Count);
        Assert.Contains(rounds[0].Tools, tool => tool.Name.StartsWith("delegate_to_", StringComparison.Ordinal));
        AssertAppendOnly(rounds);
    }

    [Fact]
    public async Task PrefixStability_NextTurnOfTheSession_ResendsTheRecalledMemoryOfTheEarlierTurn()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        var first = await RunAsync(delegation: false, store, sessionId, "Reconcile the statement.");
        var second = await RunAsync(delegation: false, store, sessionId, "And the next one?", finalOnly: true);

        // The memory block of turn 1 was part of what the model saw in turn 1 (and of its signed reasoning prefix), so turn 2
        // must resend it unchanged: turn 2 starts with everything turn 1 sent in its last round, plus turn 1's answer.
        var last = first[^1];
        var next = second[0];
        Assert.Equal(last.System, next.System);
        Assert.True(next.Messages.Count > last.Messages.Count);
        // The signed payload of a round that followed a tool-list change is cleared in the run (never sent again), so it is left out.
        static string Unsigned(string message) => System.Text.RegularExpressions.Regex.Replace(message, @"sig-\d+", string.Empty);
        Assert.Equal(last.Messages.Select(Unsigned).ToList(), next.Messages.Take(last.Messages.Count).Select(Unsigned).ToList());
    }

    [Fact]
    public async Task NextTurnOfTheSession_AfterTheRecalledMemoryWasDeleted_DoesNotResendTheStoredBlock()
    {
        var store = new InMemoryChatStore();
        var audit = new InMemoryMemoryAuditStore();
        var sessionId = Guid.NewGuid();
        await audit.RecordAsync(
            new MemoryAuditEntry(Guid.NewGuid(), TenantId, UserId, MemoryAuditAction.Write, "The user's bank is Example Bank", DateTimeOffset.UtcNow) { MemoryId = "id-1" },
            TestContext.Current.CancellationToken);

        var first = await RunAsync(delegation: false, store, sessionId, "Reconcile the statement.", auditStore: audit);
        Assert.Contains(first[0].Messages, message => message.Contains("Example Bank", StringComparison.Ordinal));

        // While the memory exists the next turn still resends the block exactly as it was.
        var kept = await RunAsync(delegation: false, store, sessionId, "And the next one?", finalOnly: true, auditStore: audit, recallNothing: true);
        Assert.Single(kept[0].Messages, message => message.Contains("Example Bank", StringComparison.Ordinal));

        await audit.MarkDeletedAsync(TenantId, "id-1", DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var after = await RunAsync(delegation: false, store, sessionId, "Anything else?", finalOnly: true, auditStore: audit, recallNothing: true);

        Assert.DoesNotContain(after[0].Messages, message => message.Contains("Example Bank", StringComparison.Ordinal));
        Assert.Contains(after[0].Messages, message => message.Contains("Anything else?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NextTurnOfTheSession_AfterAMemoryQuotedByASearchMemoryResultWasDeleted_DoesNotResendTheStoredToolResult()
    {
        var store = new InMemoryChatStore();
        var audit = new InMemoryMemoryAuditStore();
        var sessionId = Guid.NewGuid();
        await audit.RecordAsync(
            new MemoryAuditEntry(Guid.NewGuid(), TenantId, UserId, MemoryAuditAction.Write, "The user's pet is called Rex", DateTimeOffset.UtcNow) { MemoryId = "id-pet" },
            TestContext.Current.CancellationToken);
        await RunAsync(delegation: false, store, sessionId, "Reconcile the statement.", auditStore: audit, recallNothing: true);

        // An earlier search_memory call of the session, with the memory text in its stored result.
        var quoted = JsonSerializer.Serialize(new { found = true, memories = new[] { new { memoryId = "id-pet", content = "The user's pet is called Rex" } } });
        var now = DateTimeOffset.UtcNow;
        await store.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, now) { TenantId = TenantId, Content = "What is my pet called?" },
            TestContext.Current.CancellationToken);
        await store.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, now.AddSeconds(1))
            {
                TenantId = TenantId,
                AIContents = [new FunctionCallContent("call-mem", "search_memory", new Dictionary<string, object?> { ["query"] = "pet" })]
            },
            TestContext.Current.CancellationToken);
        await store.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Tool, now.AddSeconds(2))
            {
                TenantId = TenantId,
                AIContents = [new FunctionResultContent("call-mem", quoted)]
            },
            TestContext.Current.CancellationToken);
        await store.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, now.AddSeconds(3)) { TenantId = TenantId, Content = "Your pet is called Rex." },
            TestContext.Current.CancellationToken);

        var kept = await RunAsync(delegation: false, store, sessionId, "And the next one?", finalOnly: true, auditStore: audit, recallNothing: true);
        Assert.Contains(kept[0].Messages, message => message.Contains("\"memoryId\":\"id-pet\"", StringComparison.Ordinal));

        await audit.MarkDeletedAsync(TenantId, "id-pet", DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var after = await RunAsync(delegation: false, store, sessionId, "Anything else?", finalOnly: true, auditStore: audit, recallNothing: true);

        Assert.DoesNotContain(after[0].Messages, message => message.Contains("\"memoryId\":\"id-pet\"", StringComparison.Ordinal));
        Assert.Contains(after[0].Messages, message => message.Contains(MemoryToolResultTombstone.Placeholder, StringComparison.Ordinal));
        Assert.Contains(after[0].Messages, message => message.Contains("Anything else?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrefixStability_ClientThatWithholdsTools_DeclaresSkillToolsUpFrontAndKeepsTheSignedReasoning()
    {
        var rounds = await RunAsync(delegation: true, deferredTools: true);

        Assert.Equal(3, rounds.Count);
        AssertAppendOnly(rounds);
        // The list never changes, the skill tool included: it is declared and withheld from the first round.
        Assert.All(rounds, round => Assert.Equal(rounds[0].Tools, round.Tools));
        Assert.True(Assert.Single(rounds[0].Tools, tool => tool.Name == "search_invoices").Deferred);
        // Reading the skill cleared nothing.
        Assert.Contains(rounds[2].Messages, message => message.Contains("sig-1", StringComparison.Ordinal));
        Assert.Contains(rounds[2].Messages, message => message.Contains("sig-2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrefixStability_WithToolSearch_AppendsTheSkillToolWithheldOnlyAfterTheSkillIsRead()
    {
        var rounds = await RunAsync(delegation: false, deferredTools: true, toolSearch: true);

        Assert.Equal(3, rounds.Count);
        AssertAppendOnly(rounds);
        // Tool search must not find it before the skill is read.
        Assert.DoesNotContain(rounds[0].Tools, tool => tool.Name == "search_invoices");
        Assert.True(rounds[1].Tools[^1] is { Name: "search_invoices", Deferred: true });
        Assert.Equal(rounds[0].Tools, rounds[1].Tools.Take(rounds[0].Tools.Count));
        Assert.Equal(rounds[1].Tools, rounds[2].Tools);
        // Appending a withheld tool cleared nothing.
        Assert.Contains(rounds[1].Messages, message => message.Contains("sig-1", StringComparison.Ordinal));
        Assert.Contains(rounds[2].Messages, message => message.Contains("sig-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecallAsToolResult_EveryRoundAndTheNextTurnExtendThePreviousOne_AndTheBlockIsOnlyAToolResult()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        var first = await RunAsync(delegation: false, store, sessionId, "Reconcile the statement.", recallAsToolResult: true);
        var second = await RunAsync(delegation: false, store, sessionId, "And the next one?", finalOnly: true, recallNothing: true, recallAsToolResult: true);

        AssertAppendOnly(first);
        // Declared from the first round.
        Assert.Contains("recall_memory", first[0].Tools.Select(tool => tool.Name));
        var block = Assert.Single(first[0].Messages, message => message.Contains("Example Bank", StringComparison.Ordinal));
        Assert.StartsWith("tool|result:recall_", block, StringComparison.Ordinal);
        Assert.Equal(block, first[0].Messages[^1]);
        Assert.Contains(":recall_memory:", first[0].Messages[^2], StringComparison.Ordinal);

        static string Unsigned(string message) => System.Text.RegularExpressions.Regex.Replace(message, @"sig-\d+", string.Empty);
        var last = first[^1];
        Assert.Equal(last.Messages.Select(Unsigned).ToList(), second[0].Messages.Take(last.Messages.Count).Select(Unsigned).ToList());
    }

    [Fact]
    public async Task RecallAsToolResult_AfterTheMemoryWasDeleted_DropsTheCallAndTheResult()
    {
        var store = new InMemoryChatStore();
        var audit = new InMemoryMemoryAuditStore();
        var sessionId = Guid.NewGuid();
        await audit.RecordAsync(
            new MemoryAuditEntry(Guid.NewGuid(), TenantId, UserId, MemoryAuditAction.Write, "The user's bank is Example Bank", DateTimeOffset.UtcNow) { MemoryId = "id-1" },
            TestContext.Current.CancellationToken);
        await RunAsync(delegation: false, store, sessionId, "Reconcile the statement.", auditStore: audit, recallAsToolResult: true);

        await audit.MarkDeletedAsync(TenantId, "id-1", DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var after = await RunAsync(delegation: false, store, sessionId, "Anything else?", finalOnly: true, auditStore: audit, recallNothing: true, recallAsToolResult: true);

        Assert.DoesNotContain(after[0].Messages, message => message.Contains("Example Bank", StringComparison.Ordinal));
        Assert.DoesNotContain(after[0].Messages, message => message.Contains(":recall_memory:", StringComparison.Ordinal));
    }

    private static void AssertAppendOnly(IReadOnlyList<Round> rounds)
    {
        for (var i = 1; i < rounds.Count; i++)
        {
            var previous = rounds[i - 1];
            var current = rounds[i];
            Assert.Equal(previous.System, current.System);
            Assert.True(
                current.Tools.Count >= previous.Tools.Count
                && previous.Tools.SequenceEqual(current.Tools.Take(previous.Tools.Count)),
                $"Tools of round {i + 1} must start with the tools of round {i} in the same order.{Environment.NewLine}"
                + $"round {i}: {string.Join(", ", previous.Tools.Select(tool => tool.Name))}{Environment.NewLine}"
                + $"round {i + 1}: {string.Join(", ", current.Tools.Select(tool => tool.Name))}");
            Assert.True(current.Messages.Count > previous.Messages.Count, $"Round {i + 1} must add messages.");
            Assert.Equal(previous.Messages, current.Messages.Take(previous.Messages.Count).ToList());
        }
    }

    private sealed record ToolSnapshot(string Name, string Description, string Schema, bool Deferred);

    [Fact]
    public async Task ServerCompaction_IsAskedOnEveryRoundAndKeepsTheSignedReasoning()
    {
        var triggers = new List<object?>();

        var rounds = await RunAsync(delegation: false, deferredTools: true, compactionTriggers: triggers);

        Assert.Equal(3, rounds.Count);
        Assert.All(triggers, trigger => Assert.IsType<int>(trigger));
        Assert.Contains(rounds[2].Messages, message => message.Contains("sig-1", StringComparison.Ordinal));
    }

    private sealed record Round(string System, IReadOnlyList<ToolSnapshot> Tools, IReadOnlyList<string> Messages);

    private static async Task<List<Round>> RunAsync(
        bool delegation,
        InMemoryChatStore? store = null,
        Guid? sessionId = null,
        string input = "Reconcile the statement.",
        bool finalOnly = false,
        IMemoryAuditStore? auditStore = null,
        bool recallNothing = false,
        bool deferredTools = false,
        List<object?>? compactionTriggers = null,
        bool recallAsToolResult = false,
        bool toolSearch = false)
    {
        var skill = new SkillDefinition
        {
            TenantId = string.Empty,
            Key = "finance.reconcile",
            Description = "Use when the user asks to reconcile a bank statement.",
            Instructions = "Call search_invoices then match invoices.",
            AllowedTools = ["search_invoices"],
        };
        var toolRegistry = new InMemoryToolRegistry();
        var runStore = new InMemoryRunStore();
        var skillCatalog = new InMemorySkillCatalog([skill]);
        var skillActivationStore = new InMemorySkillActivationStore();

        var agent = AgentDefinitions.CreateDefault(
            "finance-agent",
            "Handles finance requests.",
            "You are a finance agent.",
            skillBindings: [new AgentSkillBinding(skill.Key)],
            autoDelegateToAllAgents: delegation) with
        {
            TenantId = TenantId,
            Tools = [new ToolDescriptor("lookup_note", "Looks a note up.", []) { FromMcpServer = toolSearch }],
            ToolExposureMode = toolSearch ? ToolExposureMode.Deferred : null
        };
        var agents = new List<AgentDefinition> { agent };
        if (delegation)
        {
            agents.Add(AgentDefinitions.CreateDefault("specialist", "Handles details.", "You are a specialist.") with { TenantId = TenantId });
        }

        var agentRegistry = new InMemoryAgentRegistry(agents);
        await toolRegistry.RegisterAsync(
            new SkillTools(skillCatalog, skillActivationStore, runStore, agentRegistry),
            cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(typeof(InvoiceTool), new InvoiceTool(), cancellationToken: TestContext.Current.CancellationToken);

        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: [LariPermissions.ToolsExecute], cancellationToken: TestContext.Current.CancellationToken);

        var memoryService = new Mock<IMemoryService>();
        memoryService
            .Setup(m => m.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(recallNothing ? new List<MemorySearchResult>() : new List<MemorySearchResult>
            {
                new("id-1", "The user's bank is Example Bank", 0.9, "session-1", "facts", 3, "matched", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)),
            });
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault(TenantId) with { AutoInjectIntoContext = true },
            cancellationToken: TestContext.Current.CancellationToken);

        var rounds = new List<Round>();
        var responses = new Queue<Func<ChatResponse>>(finalOnly
            ?
            [
                () => Final("Done again."),
            ]
            :
            [
                () => Compacting(compactionTriggers, Call("call-read", SkillTools.ReadSkillToolName, new Dictionary<string, object?> { ["key"] = skill.Key }, "sig-1")),
                () => Call("call-search", "search_invoices", new Dictionary<string, object?>(), "sig-2"),
                () => Final("Reconciled."),
            ]);
        var client = new Mock<IChatClient>();
        if (deferredTools)
        {
            client
                .Setup(candidate => candidate.GetService(typeof(Func<string?, bool>), "lari.tools.deferred"))
                .Returns((object)(Func<string?, bool>)(_ => true));
        }

        if (compactionTriggers is not null)
        {
            client
                .Setup(candidate => candidate.GetService(typeof(Func<string?, bool>), "lari.context.server_edits"))
                .Returns((object)(Func<string?, bool>)(_ => true));
        }

        client
            .Setup(candidate => candidate.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions options, CancellationToken _) =>
            {
                // The runtime mutates its message list after the call, so the request is serialised now.
                var list = messages.ToList();
                compactionTriggers?.Add(options.AdditionalProperties?.GetValueOrDefault("lari.context.server_compaction"));
                rounds.Add(new Round(
                    string.Join("\n", list.Where(m => m.Role == ChatRole.System).Select(m => m.Text)),
                    (options.Tools ?? []).OfType<AIFunction>()
                        .Select(f => new ToolSnapshot(f.Name, f.Description, f.JsonSchema.GetRawText(), f.AdditionalProperties.ContainsKey("lari.tool.defer_loading")))
                        .ToList(),
                    list.Where(m => m.Role != ChatRole.System).Select(Serialize).ToList()));
                return ToStream(responses.Dequeue()());
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            runStore: runStore,
            toolRegistry: toolRegistry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            skillCatalog: skillCatalog,
            skillActivationStore: skillActivationStore,
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            memoryContextInjector: new MemoryContextInjector(memoryService.Object, rankingPolicyStore: rankingStore, auditStore: auditStore)
            {
                RecallsAsToolResult = recallAsToolResult
            },
            messageStore: store,
            sessionStore: null,
            runtimeLimits: RuntimeLimits.Default with { MaxAutoDelegationTargets = 20 },
            contextOptions: toolSearch ? new RuntimeContextOptions { DeferredToolsMinimum = 1 }
                : compactionTriggers is null ? null : new RuntimeContextOptions { Strategy = CompactionStrategy.ServerCompaction });

        var request = new AgentRunRequest(agent.Id, input) { TenantId = TenantId, UserId = UserId };
        if (sessionId is { } session)
        {
            request = request with { SessionId = session.ToString() };
        }

        await runtime.RunAsync(request, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        return rounds;
    }

    private static ChatResponse Compacting(List<object?>? enabled, ChatResponse response)
    {
        if (enabled is not null)
        {
            response.Messages[0].Contents.Insert(0, new TextReasoningContent(string.Empty)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.context.compaction"] = "{}" }
            });
        }

        return response;
    }

    private static string Serialize(ChatMessage message)
    {
        var text = new StringBuilder(message.Role.Value).Append('|');
        foreach (var content in message.Contents)
        {
            text.Append(content switch
            {
                TextContent t => "text:" + t.Text,
                TextReasoningContent r => $"reasoning:{r.Text}:{r.ProtectedData}",
                FunctionCallContent c => $"call:{c.CallId}:{c.Name}:{JsonSerializer.Serialize(c.Arguments)}",
                FunctionResultContent r => $"result:{r.CallId}:{(r.Result is string s ? s : JsonSerializer.Serialize(r.Result))}",
                _ => content.GetType().Name
            }).Append('\u001f');
        }

        return text.ToString();
    }

    private static ChatResponse Call(string callId, string name, Dictionary<string, object?> arguments, string signature)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new TextReasoningContent("thinking " + signature) { ProtectedData = signature });
        message.Contents.Add(new FunctionCallContent(callId, name, arguments));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static ChatResponse Final(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static async IAsyncEnumerable<ChatResponseUpdate> ToStream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }

    private sealed class InvoiceTool
    {
        [Description("Searches invoices.")]
        [LariTool("search_invoices")]
        public string Search() => "no matches";
    }
}
