using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Application;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A skill read with read_skill stays active for the whole chat session: the next run of the same session starts with the skill's
/// tools already offered (revalidated, in the order of first activation), another session and another user never see it, and a
/// binding, skill or version that no longer qualifies is dropped. See docs/skills/conversation-activation.md.
/// </summary>
public sealed class ConversationSkillActivationTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    private static readonly string[] MemoryPermissions = [LariPermissions.ToolsExecute, "memory.search"];

    private static SkillDefinition Skill(string key, int version, params string[] allowedTools) => new()
    {
        TenantId = string.Empty,
        Key = key,
        Description = $"Use when {key} applies.",
        Instructions = $"Instructions of {key}.",
        AllowedTools = allowedTools,
        Version = version
    };

    [Fact]
    public async Task AnActivationSurvivesIntoTheNextRunOfTheSameSession_WithoutANewReadSkill()
    {
        var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")]);

        await h.RunAsync(h.NewSession());
        var second = await h.RunAsync(h.SessionId);

        Assert.DoesNotContain("tool_one", h.ToolLists[0]);
        Assert.Contains("tool_one", h.ToolLists[1]);
        Assert.Contains("tool_one", h.ToolLists[2]);
        Assert.Equal(3, h.ToolLists.Count);
        Assert.DoesNotContain(second, evt => evt.Type == AgentRunEventType.SkillActivated);
        var restored = Assert.Single(second, evt => evt.Type == AgentRunEventType.SkillRestored);
        using var data = JsonDocument.Parse(JsonSerializer.Serialize(restored.Data));
        var entry = Assert.Single(data.RootElement.GetProperty("restored").EnumerateArray());
        Assert.Equal("skill.one", entry.GetProperty("skillKey").GetString());
        Assert.Equal(["tool_one"], entry.GetProperty("grantedToolNames").EnumerateArray().Select(item => item.GetString()));
        Assert.Empty(data.RootElement.GetProperty("dropped").EnumerateArray());
    }

    [Fact]
    public async Task APreActivatedSkill_IsActiveFromTheFirstModelCall_WithItsInstructionsAndTools_AndNoReadSkillRound()
    {
        var h = await Harness.CreateAsync(
            [Final()],
            [Skill("skill.one", 1, "tool_one"), Skill("skill.two", 1, "tool_two")]);
        h.ReplaceBindings(new AgentSkillBinding("skill.one") { PreActivated = true }, new AgentSkillBinding("skill.two"));

        await h.RunAsync(null);

        var first = Assert.Single(h.Requests);
        Assert.Contains("Instructions of skill.one.", first.System, StringComparison.Ordinal);
        Assert.DoesNotContain("Instructions of skill.two.", first.System, StringComparison.Ordinal);
        Assert.Contains("tool_one", h.ToolLists[0]);
        Assert.DoesNotContain("tool_two", h.ToolLists[0]);
    }

    [Fact]
    public async Task SkillRestored_IsPublishedBeforeTheFirstModelCall_AndNotForARunWithNothingToRestore()
    {
        var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")]);

        var first = await h.RunAsync(h.NewSession());
        var second = await h.RunAsync(h.SessionId);

        Assert.DoesNotContain(first, evt => evt.Type == AgentRunEventType.SkillRestored);
        Assert.True(first.Single(evt => evt.Type == AgentRunEventType.SkillActivated).Sequence > 0);
        var restoredIndex = second.ToList().FindIndex(evt => evt.Type == AgentRunEventType.SkillRestored);
        var firstModelOutput = second.ToList().FindIndex(evt => evt.Type == AgentRunEventType.OutputDeltaProduced);
        Assert.True(restoredIndex >= 0);
        Assert.True(firstModelOutput > restoredIndex, "the marker comes before anything the first model call produced");
    }

    [Fact]
    public async Task ADifferentSessionDoesNotSeeTheActivation()
    {
        var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")]);

        await h.RunAsync(h.NewSession());
        var other = await h.RunAsync(h.NewSession());

        Assert.DoesNotContain("tool_one", h.ToolLists[2]);
        Assert.DoesNotContain(other, evt => evt.Type == AgentRunEventType.SkillRestored);
    }

    [Fact]
    public async Task ARunWithoutASession_KeepsTheSkillForThatRunOnly()
    {
        var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")]);

        await h.RunAsync(sessionId: null);
        await h.RunAsync(sessionId: null);

        Assert.Contains("tool_one", h.ToolLists[1]);
        Assert.DoesNotContain("tool_one", h.ToolLists[2]);
    }

    [Fact]
    public async Task AnotherUsersSession_RestoresNothing()
    {
        var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")]);
        await h.RunAsync(h.NewSession());

        var outcome = await Record.ExceptionAsync(() => h.RunAsync(h.SessionId, userId: "user-b"));

        Assert.NotNull(outcome);
        Assert.Equal(2, h.ToolLists.Count);
        Assert.Single((await h.Sessions.GetAsync(h.SessionGuid, TenantId, TestContext.Current.CancellationToken))!.ActiveSkills);
    }

    [Fact]
    public async Task ADisabledBinding_IsDropped_WithAReason_AndPrunedFromTheSession()
    {
        var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one"), Skill("skill.two", 1)]);
        await h.RunAsync(h.NewSession());

        h.ReplaceBindings(new AgentSkillBinding("skill.one") { IsEnabled = false }, new AgentSkillBinding("skill.two"));
        var second = await h.RunAsync(h.SessionId);

        Assert.DoesNotContain("tool_one", h.ToolLists[2]);
        AssertDropped(second, "skill.one", "binding-removed");
        Assert.Empty((await h.Sessions.GetAsync(h.SessionGuid, TenantId, TestContext.Current.CancellationToken))!.ActiveSkills);

        // Re-enabling the binding does not bring the skill back: it has to be read again.
        h.ReplaceBindings(new AgentSkillBinding("skill.one"));
        await h.RunAsync(h.SessionId);
        Assert.DoesNotContain("tool_one", h.ToolLists[3]);
    }

    [Fact]
    public async Task ARemovedBinding_ADisabledSkill_AMissingSkill_AndANewVersion_AreAllDropped()
    {
        foreach (var (mutate, reason) in new (Func<Harness, Task>, string)[]
        {
            (h => { h.ReplaceBindings(new AgentSkillBinding("skill.two")); return Task.CompletedTask; }, "binding-removed"),
            (h => h.Skills.UpsertAsync(Skill("skill.one", 1, "tool_one") with { IsEnabled = false }).AsTask(), "skill-disabled"),
            (h => h.Skills.RemoveAsync("skill.one", string.Empty).AsTask(), "skill-missing"),
            (h => h.Skills.UpsertAsync(Skill("skill.one", 2, "tool_one")).AsTask(), "version-changed"),
            (h => h.Skills.UpsertAsync(Skill("skill.one", 1, "tool_one") with { TenantId = TenantId }).AsTask(), "owner-changed"),
        })
        {
            var h = await Harness.CreateAsync([ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one"), Skill("skill.two", 1)]);
            await h.RunAsync(h.NewSession());

            await mutate(h);
            var second = await h.RunAsync(h.SessionId);

            Assert.DoesNotContain("tool_one", h.ToolLists[2]);
            AssertDropped(second, "skill.one", reason);
        }
    }

    [Fact]
    public async Task TheCap_UnloadsTheOldestSkillOfAnEarlierRun_SoANewSkillCanLoad()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), Final(), ReadSkill("skill.two"), Final()],
            [Skill("skill.one", 1, "tool_one"), Skill("skill.two", 1, "tool_two")],
            limits: new RuntimeLimits(MaxActiveSkillsPerConversation: 1));

        await h.RunAsync(h.NewSession());
        var second = await h.RunAsync(h.SessionId);

        Assert.Single(second, evt => evt.Type == AgentRunEventType.SkillActivated);
        var result = second.Single(evt => evt.Type == AgentRunEventType.ToolCallCompleted);
        Assert.Contains("was unloaded", JsonSerializer.Serialize(result.Data));
        Assert.Equal(["skill.two"], (await h.Sessions.GetAsync(h.SessionGuid, TenantId, TestContext.Current.CancellationToken))!.ActiveSkills.Select(entry => entry.SkillKey));
    }

    [Fact]
    public async Task TheCap_RefusesTheSkillOverTheLimit_WhenTheActiveOneWasLoadedInTheSameRun()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), ReadSkill("skill.two"), Final()],
            [Skill("skill.one", 1, "tool_one"), Skill("skill.two", 1, "tool_two")],
            limits: new RuntimeLimits(MaxActiveSkillsPerConversation: 1));

        var events = await h.RunAsync(h.NewSession());

        Assert.Single(events, evt => evt.Type == AgentRunEventType.SkillActivated);
        var refusal = events.Where(evt => evt.Type == AgentRunEventType.ToolCallCompleted).Last();
        Assert.Contains("1 active skills", JsonSerializer.Serialize(refusal.Data));
        Assert.Equal(["skill.one"], (await h.Sessions.GetAsync(h.SessionGuid, TenantId, TestContext.Current.CancellationToken))!.ActiveSkills.Select(entry => entry.SkillKey));
    }

    [Fact]
    public async Task ReReadingAnActiveSkill_IsNotRefusedByTheCap()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), Final(), ReadSkill("skill.one"), Final()],
            [Skill("skill.one", 1, "tool_one")],
            limits: new RuntimeLimits(MaxActiveSkillsPerConversation: 1));

        await h.RunAsync(h.NewSession());
        var second = await h.RunAsync(h.SessionId);

        Assert.Single(second, evt => evt.Type == AgentRunEventType.SkillActivated);
        Assert.Equal(["tool_one"], h.ToolOrder[^1].Where(name => name == "tool_one"));
    }

    [Fact]
    public async Task ToolOrder_IsTheOrderOfFirstActivation_AndTheListAtTheStartOfATurnEqualsTheEndOfThePreviousOne()
    {
        // skill.b is read first, then skill.a (alphabetical order would put a first).
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.b"), Final(), ReadSkill("skill.a"), Final(), Final(), Final()],
            [Skill("skill.a", 1, "tool_a"), Skill("skill.b", 1, "tool_b")]);

        await h.RunAsync(h.NewSession());
        await h.RunAsync(h.SessionId);
        await h.RunAsync(h.SessionId);
        await h.RunAsync(h.SessionId);

        // calls: 0 turn1 start, 1 turn1 end (b added), 2 turn2 start, 3 turn2 end (a added), 4 turn3 start, 5 turn4 start
        Assert.Equal(h.ToolOrder[1], h.ToolOrder[2]);
        Assert.Equal(h.ToolOrder[3], h.ToolOrder[4]);
        Assert.Equal(h.ToolOrder[4], h.ToolOrder[5]);
        var order = h.ToolOrder[4];
        Assert.Equal(["tool_b", "tool_a"], order.Where(name => name is "tool_a" or "tool_b"));
        Assert.Equal(["tool_b", "tool_a"], order.TakeLast(2));
    }

    [Fact]
    public async Task WithADelegationTarget_TheSkillToolsStayAfterTheDelegationFunctions_AndTheListIsStableAcrossTurns()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")], withDelegationTarget: true);

        await h.RunAsync(h.NewSession());
        await h.RunAsync(h.SessionId);

        var start = h.ToolOrder[0];
        Assert.True(start.Length > 2, "the delegation function is part of the list");
        Assert.Equal(h.ToolOrder[1], h.ToolOrder[2]);
        Assert.Equal("tool_one", h.ToolOrder[2][^1]);
        Assert.Equal(start, h.ToolOrder[2].Take(start.Length));
    }

    [Fact]
    public async Task ASkillThatGrantsABackgroundTool_BringsTheTwoQueryToolsWithIt_AndTheListIsStableAcrossTurns()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), Final(), Final()], [Skill("skill.one", 1, "tool_background")], withBackgroundActions: true);

        await h.RunAsync(h.NewSession());
        await h.RunAsync(h.SessionId);

        Assert.Equal(["tool_background", "get_background_action", "list_background_actions"], h.ToolOrder[2].TakeLast(3));
        Assert.Equal(h.ToolOrder[1], h.ToolOrder[2]);
    }

    [Fact]
    public async Task TheRequestOfARestoredTurn_StartsWithExactlyWhatTheLastRequestOfThePreviousTurnSent()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), CallTool("tool_one"), Final(), Final()], [Skill("skill.one", 1, "tool_one")]);

        await h.RunAsync(h.NewSession());
        await h.RunAsync(h.SessionId);

        Assert.True(h.Requests.Count == 4, $"requests {h.Requests.Count}: " + string.Join(" / ", h.Requests.Select(r => r.Messages.Count + " msgs, " + r.Tools.Length + " tools")));
        var last = h.Requests[2];
        var next = h.Requests[3];
        Assert.Equal(last.Tools, next.Tools);
        Assert.Equal(last.System, next.System);
        // The previous request's messages, then the final answer of that turn, are the start of the next request.
        Assert.True(next.Messages.Count > last.Messages.Count, string.Join("|", next.Messages));
        for (var index = 0; index < last.Messages.Count; index++)
        {
            Assert.True(last.Messages[index] == next.Messages[index], $"message {index} previous: {last.Messages[index]} NEXT: {next.Messages[index]}");
        }
    }

    [Fact]
    public async Task ToolOverride_StillNarrowsARestoredSkill_AndNarrowsItFurtherWhenTheOverrideChanges()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), Final(), Final(), Final()],
            [Skill("skill.one", 1, "tool_one", "tool_two")],
            toolOverride: ["tool_one", "tool_two"]);
        await h.RunAsync(h.NewSession());

        h.ReplaceBindings(new AgentSkillBinding("skill.one") { ToolOverride = ["tool_one"] });
        var second = await h.RunAsync(h.SessionId);

        Assert.Contains("tool_one", h.ToolLists[2]);
        Assert.DoesNotContain("tool_two", h.ToolLists[2]);
        Assert.Contains("tool_two", h.ToolLists[1]);
        var restored = Assert.Single(second, evt => evt.Type == AgentRunEventType.SkillRestored);
        Assert.Contains("\"grantedToolNames\":[\"tool_one\"]", JsonSerializer.Serialize(restored.Data));
    }

    [Fact]
    public async Task ARestoredSkill_NeverWidensAccess_AToolTheUserMayNotUseIsListedAsUnavailable()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.one"), Final(), Final()],
            [Skill("skill.one", 1, "secure_tool")],
            permissions: [LariPermissions.ToolsExecute]);

        await h.RunAsync(h.NewSession());
        var second = await h.RunAsync(h.SessionId);

        Assert.DoesNotContain("secure_tool", h.ToolLists[2]);
        var restored = Assert.Single(second, evt => evt.Type == AgentRunEventType.SkillRestored);
        Assert.Contains("\"unavailableToolNames\":[\"secure_tool\"]", JsonSerializer.Serialize(restored.Data));
    }

    [Fact]
    public async Task ADelegatedChild_HasNoSessionOfItsOwn_SoReadSkillNeitherReadsNorWritesTheParentsRecord()
    {
        var h = await Harness.CreateAsync([Final()], [Skill("skill.one", 1, "tool_one")]);
        var sessions = new InMemoryChatStore();
        var parent = new ChatSession(Guid.NewGuid(), TenantId, DateTimeOffset.UtcNow, UserId);
        await sessions.UpsertAsync(parent, TestContext.Current.CancellationToken);
        var runId = AgentRunId.Create();
        var tools = new SkillTools(h.Skills, new InMemorySkillActivationStore(), h.Runs, h.Registry, sessions);
        await h.Runs.CreateAsync(new AgentRun(runId, h.Agent.Id, h.Agent.VersionId, AgentRunState.Running, "x", TenantId, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        // The child's own session is empty; the parent's session is only its workspace reference.
        var context = new ToolInvocationContext("call", SkillTools.ReadSkillToolName, "{}", runId, TenantId) { UserId = UserId, WorkspaceSessionId = parent.Id.ToString() };
        var result = await tools.ReadSkill(context, "skill.one", TestContext.Current.CancellationToken);

        Assert.Equal("Instructions of skill.one.", result);
        Assert.Empty((await sessions.GetAsync(parent.Id, TenantId, TestContext.Current.CancellationToken))!.ActiveSkills);
    }

    [Fact]
    public async Task AnAgentThatDeclaresMemorySearch_IsToldToSearchBeforeSayingItDoesNotKnow_TheSameWayOnEveryTurn()
    {
        var h = await Harness.CreateAsync([Final()], [], permissions: MemoryPermissions);
        h.DeclareTools("search_memory");

        await h.RunAsync(h.NewSession());
        await h.RunAsync(h.SessionId);

        Assert.All(h.Requests, request => Assert.Contains(InMemoryAgentRuntime.MemorySearchInstruction, request.System, StringComparison.Ordinal));
        Assert.Equal(h.Requests[0].System, h.Requests[1].System);
    }

    [Fact]
    public async Task WithoutTheMemorySearchTool_OrWithoutPermissionForIt_ThereIsNoMemoryInstruction()
    {
        var undeclared = await Harness.CreateAsync([Final()], [], permissions: MemoryPermissions);
        var denied = await Harness.CreateAsync([Final()], []);
        denied.DeclareTools("search_memory");

        await undeclared.RunAsync(null);
        await denied.RunAsync(null);

        Assert.DoesNotContain("search_memory", Assert.Single(denied.ToolOrder));
        Assert.DoesNotContain(InMemoryAgentRuntime.MemorySearchInstruction, Assert.Single(undeclared.Requests).System, StringComparison.Ordinal);
        Assert.DoesNotContain(InMemoryAgentRuntime.MemorySearchInstruction, Assert.Single(denied.Requests).System, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("tool_one", false)]
    public async Task APreActivatedSkill_BringsTheMemoryInstructionOnlyWhenItGrantsTheSearch(string? toolOverride, bool expected)
    {
        var h = await Harness.CreateAsync([Final()], [Skill("skill.memory", 1, "search_memory", "tool_one")], permissions: MemoryPermissions);
        h.ReplaceBindings(new AgentSkillBinding("skill.memory") { PreActivated = true, ToolOverride = toolOverride is null ? null : [toolOverride] });

        await h.RunAsync(null);

        Assert.Equal(expected, Assert.Single(h.Requests).System.Contains(InMemoryAgentRuntime.MemorySearchInstruction, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMemorySearchThatASkillAddsLater_NeverChangesTheSystemPrompt()
    {
        var h = await Harness.CreateAsync(
            [ReadSkill("skill.memory"), Final(), Final()], [Skill("skill.memory", 1, "search_memory")], permissions: MemoryPermissions);

        await h.RunAsync(h.NewSession());
        await h.RunAsync(h.SessionId);

        Assert.Contains("search_memory", h.ToolOrder[2]);
        Assert.All(h.Requests, request => Assert.Equal(h.Requests[0].System, request.System));
    }

    [Fact]
    public void TheBuiltInMemorySkill_SaysToSearchBeforeSayingItDoesNotKnow()
        => Assert.Contains(
            "before you answer that you do not know",
            BuiltInSkillDefinitions.All().Single(skill => skill.Key == "core.user-memory").Instructions.ReplaceLineEndings(" "),
            StringComparison.Ordinal);

    private static void AssertDropped(IReadOnlyList<AgentRunEvent> events, string key, string reason)
    {
        var restored = Assert.Single(events, evt => evt.Type == AgentRunEventType.SkillRestored);
        using var data = JsonDocument.Parse(JsonSerializer.Serialize(restored.Data));
        var dropped = Assert.Single(data.RootElement.GetProperty("dropped").EnumerateArray());
        Assert.Equal(key, dropped.GetProperty("skillKey").GetString());
        Assert.Equal(reason, dropped.GetProperty("reason").GetString());
    }

    private static ChatResponse ReadSkill(string key)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent(
            $"call-{Guid.NewGuid():N}", SkillTools.ReadSkillToolName, new Dictionary<string, object?> { ["key"] = key }));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static ChatResponse CallTool(string name)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent($"call-{Guid.NewGuid():N}", name, new Dictionary<string, object?>()));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static ChatResponse Final() => new(new ChatMessage(ChatRole.Assistant, "Done."));

    private sealed class Harness
    {
        public required InMemoryAgentRuntime Runtime { get; init; }
        public required InMemoryChatStore Sessions { get; init; }
        public required InMemorySkillCatalog Skills { get; init; }
        public required InMemoryAgentRegistry Registry { get; init; }
        public required InMemoryRunStore Runs { get; init; }
        public required AgentDefinition Agent { get; set; }
        public required List<string[]> ToolOrder { get; init; }
        public required List<(string[] Tools, string System, List<string> Messages)> Requests { get; init; }
        public IReadOnlyList<HashSet<string>> ToolLists => ToolOrder.Select(names => names.ToHashSet(StringComparer.Ordinal)).ToList();
        public string? SessionId { get; private set; }
        public Guid SessionGuid => Guid.Parse(SessionId!);

        public string NewSession()
        {
            var session = new ChatSession(Guid.NewGuid(), TenantId, DateTimeOffset.UtcNow, UserId);
            Sessions.UpsertAsync(session).AsTask().Wait();
            return SessionId = session.Id.ToString();
        }

        public void ReplaceBindings(params AgentSkillBinding[] bindings)
        {
            Agent = Agent with { SkillBindings = bindings };
            Registry.Register(Agent);
        }

        public void DeclareTools(params string[] names)
        {
            Agent = Agent with { Tools = names.Select(name => new ToolDescriptor(name, name, [])).ToArray() };
            Registry.Register(Agent);
        }

        public async Task<IReadOnlyList<AgentRunEvent>> RunAsync(string? sessionId, string userId = UserId)
            => await Runtime.RunAsync(
                new AgentRunRequest(Agent.Id, "Go.") { TenantId = TenantId, UserId = userId, SessionId = sessionId },
                TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        public static async Task<Harness> CreateAsync(
            ChatResponse[] responses,
            SkillDefinition[] skills,
            RuntimeLimits? limits = null,
            string[]? toolOverride = null,
            string[]? permissions = null,
            bool withDelegationTarget = false,
            bool withBackgroundActions = false)
        {
            var order = new List<string[]>();
            var requests = new List<(string[] Tools, string System, List<string> Messages)>();
            var client = new Mock<IChatClient>();
            var call = 0;
            client.Setup(candidate => candidate.GetStreamingResponseAsync(
                    It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<ChatMessage> sent, ChatOptions options, CancellationToken _) =>
                {
                    var list = sent.ToList();
                    requests.Add((
                        (options.Tools?.OfType<AIFunction>().Select(function => $"{function.Name}|{function.Description}|{function.JsonSchema}") ?? []).ToArray(),
                        string.Join("|", list.Where(message => message.Role == ChatRole.System).Select(message => message.Text)),
                        list.Where(message => message.Role != ChatRole.System)
                            .Select(message => message.Role + ":" + JsonSerializer.Serialize(message.Contents, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)).ToList()));
                    order.Add((options.Tools?.OfType<AIFunction>().Select(function => function.Name) ?? []).ToArray());
                    return Stream(responses[Math.Min(call++, responses.Length - 1)]);
                });

            var sessions = new InMemoryChatStore();
            var catalog = new InMemorySkillCatalog(skills);
            var activations = new InMemorySkillActivationStore();
            var runs = new InMemoryRunStore();
            var registryAgents = new List<AgentDefinition>();
            var agent = AgentDefinitions.CreateDefault(
                "skill-agent",
                "Uses skills.",
                skillBindings: skills.Select(skill => new AgentSkillBinding(skill.Key) { ToolOverride = toolOverride }).ToArray()) with
            {
                TenantId = TenantId
            };
            if (withDelegationTarget)
            {
                var helper = AgentDefinitions.CreateDefault("helper-agent", "Helps.") with { TenantId = TenantId };
                agent = agent with { DelegationTargets = [helper.Id] };
                registryAgents.Add(helper);
            }

            registryAgents.Insert(0, agent);
            var registry = new InMemoryAgentRegistry(registryAgents);
            var toolRegistry = new InMemoryToolRegistry();
            var effectiveLimits = limits ?? RuntimeLimits.Default;
            await toolRegistry.RegisterAsync(
                new SkillTools(catalog, activations, runs, registry, sessions, effectiveLimits.MaxActiveSkillsPerConversation),
                cancellationToken: TestContext.Current.CancellationToken);
            var backgroundActions = withBackgroundActions ? new Mock<Lari.AI.Runtime.BackgroundActions.IBackgroundActionService>().Object : null;
            if (backgroundActions is not null)
            {
                await toolRegistry.RegisterAsync(new BackgroundActionTools(backgroundActions, runs), cancellationToken: TestContext.Current.CancellationToken);
            }

            var tools = new SkillGrantedTools();
            await toolRegistry.RegisterAsync(tools.GetType(), tools, cancellationToken: TestContext.Current.CancellationToken);

            var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
            await access.SeedAsync(TenantId, UserId, permissions: permissions ?? [LariPermissions.ToolsExecute, "tools.secure"], cancellationToken: TestContext.Current.CancellationToken);
            await access.SeedAsync(TenantId, "user-b", permissions: [LariPermissions.ToolsExecute], cancellationToken: TestContext.Current.CancellationToken);

            var runtime = new InMemoryAgentRuntime(
                agentRegistry: registry,
                runStore: runs,
                toolRegistry: toolRegistry,
                chatClientProvider: new DefaultChatClientProvider(client.Object),
                skillCatalog: catalog,
                skillActivationStore: activations,
                sessionStore: sessions,
                messageStore: sessions,
                authorizationService: new DefaultAuthorizationService(access.Resolver),
                contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.PermittedOnly },
                runtimeLimits: effectiveLimits,
                backgroundActions: backgroundActions);
            return new Harness { Runtime = runtime, Sessions = sessions, Skills = catalog, Registry = registry, Runs = runs, Agent = agent, ToolOrder = order, Requests = requests };
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
        {
            var message = response.Messages.First();
            yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
            await Task.Yield();
        }
    }

    private sealed class SkillGrantedTools
    {
        [Description("Tool one.")]
        [LariTool("tool_one")]
        public string One() => "one";

        [Description("Tool two.")]
        [LariTool("tool_two")]
        public string Two() => "two";

        [Description("Tool a.")]
        [LariTool("tool_a")]
        public string A() => "a";

        [Description("Tool b.")]
        [LariTool("tool_b")]
        public string B() => "b";

        [Description("A background tool.")]
        [LariTool("tool_background", Risk = ToolRisk.ReadOnly, ExecutionMode = ToolExecutionMode.Background)]
        public string Background() => "background";

        [Description("Searches memory.")]
        [LariTool("search_memory", RequiredPermissions = ["memory.search"])]
        public string SearchMemory() => "none";

        [Description("Permission protected.")]
        [LariTool("secure_tool", RequiredPermissions = ["invoices.search"])]
        public string Secure() => "secure";
    }
}
