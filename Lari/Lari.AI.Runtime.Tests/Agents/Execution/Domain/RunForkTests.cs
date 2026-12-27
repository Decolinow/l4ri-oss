using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A run repeated from a step (<see cref="AgentRunRequest.RequireApprovalForChanges"/>): every change asks again, in the run itself
/// and in the runs it delegates to, before and after a pause. Also the plan of what such a run starts from.
/// </summary>
public sealed class RunForkTests
{
    private const string Tenant = "";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Ledger
    {
        public int Reads;
        public int Writes;

        [LariTool("read_entry", Risk = ToolRisk.ReadOnly)]
        public string Read(string key)
        {
            Interlocked.Increment(ref Reads);
            return $"value of {key}";
        }

        [LariTool("save_entry", Risk = ToolRisk.Write)]
        public string Save(string key)
        {
            Interlocked.Increment(ref Writes);
            return $"saved {key}";
        }
    }

    private sealed class Script(Func<List<ChatMessage>, ChatMessage> next) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(next(messages.ToList())));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var message = next(messages.ToList());
            yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static ChatMessage Call(string callId, string name, string argument = "key", string value = "one")
        => new(ChatRole.Assistant, [new FunctionCallContent(callId, name, new Dictionary<string, object?> { [argument] = value })]);

    private static ChatMessage Say(string text) => new(ChatRole.Assistant, text);

    private static bool HasResult(List<ChatMessage> messages, string callId)
        => messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(r => r.CallId == callId);

    private sealed record World(
        InMemoryAgentRuntime Runtime, InMemoryRunStore Runs, InMemoryChatStore Chat, Ledger Ledger, AgentDefinition Agent);

    private static async Task<World> CreateAsync(Func<List<ChatMessage>, ChatMessage> model)
    {
        var ledger = new Ledger();
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(ledger, cancellationToken: Ct);
        var descriptors = await tools.ListAsync(ToolQuery.All, Ct);
        var helper = AgentDefinitions.CreateDefault("Helper", "Writes.", "You write.", tools: [.. descriptors]);
        var agent = AgentDefinitions.CreateDefault("Clerk", "Keeps the ledger.", "You keep it.", tools: [.. descriptors], delegationTargets: [helper.Id]);
        var runs = new InMemoryRunStore();
        var chat = new InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent, helper]),
            chatClientProvider: new DefaultChatClientProvider(new Script(model)),
            toolRegistry: tools,
            toolInvoker: new ReflectionToolInvoker(tools),
            runStore: runs,
            sessionStore: chat,
            messageStore: chat);
        return new World(runtime, runs, chat, ledger, agent);
    }

    private static async Task<List<AgentRunEvent>> RunAsync(World world, string input, bool askForChanges, Guid? sessionId = null, Guid? runId = null)
        => await world.Runtime.RunAsync(new AgentRunRequest(world.Agent.Id, input)
        {
            RunId = runId,
            TenantId = Tenant,
            SessionId = (sessionId ?? Guid.NewGuid()).ToString(),
            RequireApprovalForChanges = askForChanges
        }, Ct).ToListAsync(Ct);

    [Fact]
    public async Task AFlaggedRun_ReadsFreely_AndAsksBeforeAWrite()
    {
        var world = await CreateAsync(messages => !HasResult(messages, "r") ? Call("r", "read_entry")
            : !HasResult(messages, "w") ? Call("w", "save_entry") : Say("done"));

        var events = await RunAsync(world, "go", askForChanges: true);

        Assert.Equal(1, world.Ledger.Reads);
        Assert.Equal(0, world.Ledger.Writes);
        Assert.Contains(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var run = await world.Runs.GetAsync(events[0].RunId, Tenant, Ct);
        Assert.Equal(AgentRunState.WaitingForApproval, run!.State);
        Assert.True(run.RequireApprovalForChanges);
    }

    [Fact]
    public async Task WithoutTheFlag_TheSameWriteRuns()
    {
        var world = await CreateAsync(messages => !HasResult(messages, "w") ? Call("w", "save_entry") : Say("done"));

        await RunAsync(world, "go", askForChanges: false);

        Assert.Equal(1, world.Ledger.Writes);
    }

    [Fact]
    public async Task ADelegatedRun_AsksToo_AndStillAsksAfterItResumes()
    {
        var world = await CreateAsync(messages => messages.First(m => m.Role == ChatRole.User).Text == "go"
            ? !HasResult(messages, "d") ? Call("d", "delegate_to_helper", "task", "write both") : Say("done")
            : !HasResult(messages, "w1") ? Call("w1", "save_entry")
            : !HasResult(messages, "w2") ? Call("w2", "save_entry", "key", "two") : Say("written"));

        var events = await RunAsync(world, "go", askForChanges: true);

        Assert.Equal(0, world.Ledger.Writes);
        var root = events[0].RunId;
        var childId = events.First(e => e.Type == AgentRunEventType.ApprovalRequested && e.RunId != root).RunId;
        var child = await world.Runs.GetAsync(childId, Tenant, Ct);
        Assert.True(child!.RequireApprovalForChanges);

        await world.Runtime.ApproveToolAsync(childId, Tenant, "w1", decidedBy: "approver", cancellationToken: Ct);
        await world.Runtime.ResumeAsync(childId, Tenant, cancellationToken: Ct).ToListAsync(Ct);

        // The first write was approved; the second one, after the resume, asks again.
        Assert.Equal(1, world.Ledger.Writes);
        Assert.Equal(AgentRunState.WaitingForApproval, (await world.Runs.GetAsync(childId, Tenant, Ct))!.State);
    }

    [Fact]
    public async Task APlanStep_ThatWrites_IsNotRun()
    {
        var world = await CreateAsync(_ => Say("unused"));

        await world.Runtime.RunAsync(new AgentRunRequest(world.Agent.Id, "tool-seq:save_entry|{\"key\":\"one\"}")
        {
            TenantId = Tenant,
            ExecutionMode = AgentRunExecutionMode.Deterministic,
            RequireApprovalForChanges = true
        }, Ct).ToListAsync(Ct);

        Assert.Equal(0, world.Ledger.Writes);
    }

    [Fact]
    public async Task AnExternalCliAgent_DoesNotStartUnderTheFlag()
    {
        var agent = AgentDefinitions.CreateDefault("Coder", "Codes.", "You code.") with { ExecutionKind = AgentExecutionKinds.ClaudeCode };
        var backend = new Mock<IAgentExecutionBackend>();
        backend.SetupGet(b => b.ExecutionKind).Returns(AgentExecutionKinds.ClaudeCode);
        var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]), executionBackends: [backend.Object]);

        await Assert.ThrowsAnyAsync<Exception>(() => runtime.RunAsync(
            new AgentRunRequest(agent.Id, "go") { TenantId = Tenant, RequireApprovalForChanges = true }, Ct).ToListAsync(Ct).AsTask());

        backend.Verify(b => b.ExecuteAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APlanCopiesTheHistoryUpToTheStep_AndTheForkRunsOnItWithoutANewMessage()
    {
        var requests = new List<List<ChatMessage>>();
        var world = await CreateAsync(messages =>
        {
            requests.Add(messages);
            return !HasResult(messages, "r") ? Call("r", "read_entry")
                : !HasResult(messages, "w") ? Call("w", "save_entry") : Say("done");
        });
        var sessionId = Guid.NewGuid();
        var events = await RunAsync(world, "go", askForChanges: false, sessionId);
        var runId = events[0].RunId;
        var afterRead = events.First(e => e.Type == AgentRunEventType.ToolCallCompleted).Sequence;
        var history = await world.Chat.GetHistoryAsync(sessionId, Tenant, 100, Ct);
        var newSession = Guid.NewGuid();
        var newRun = Guid.NewGuid();

        var plan = RunForkPlan.Create(history, events, runId, afterRead, newSession, newRun);

        Assert.Equal(RunForkRefusal.None, plan.Refusal);
        Assert.Equal(["save_entry"], plan.ToolsRunAfter);
        Assert.All(plan.Messages, m => Assert.Equal(newSession, m.SessionId));
        Assert.All(plan.Messages, m => Assert.Equal(newRun, m.RunId));
        Assert.All(plan.Messages, m => Assert.Equal(runId.Value.ToString(), m.Metadata[ChatMessageKinds.ForkedFromKey]));
        Assert.Empty(plan.Messages.Select(m => m.Id).Intersect(history.Select(m => m.Id)));
        Assert.DoesNotContain(plan.Messages.SelectMany(m => m.AIContents).OfType<FunctionCallContent>(), c => c.CallId == "w");

        await world.Chat.UpsertAsync(new ChatSession(newSession, Tenant, DateTimeOffset.UtcNow), Ct);
        foreach (var message in plan.Messages) await world.Chat.AddAsync(message, Ct);
        requests.Clear();
        await RunAsync(world, string.Empty, askForChanges: true, newSession, newRun);

        // The read is reused, the write asks, and no empty message of the person was added.
        Assert.Equal(1, world.Ledger.Reads);
        Assert.Equal(1, world.Ledger.Writes);
        Assert.Single(requests[0], m => m.Role == ChatRole.User);
        Assert.Equal(AgentRunState.WaitingForApproval, (await world.Runs.GetAsync(new AgentRunId(newRun), Tenant, Ct))!.State);
    }

    [Fact]
    public async Task APlanIsRefused_InsideARound_AndWhenTheHistoryIsGone()
    {
        var world = await CreateAsync(messages => !HasResult(messages, "r") ? Call("r", "read_entry") : Say("done"));
        var sessionId = Guid.NewGuid();
        var events = await RunAsync(world, "go", askForChanges: false, sessionId);
        var runId = events[0].RunId;
        var requested = events.First(e => e.Type == AgentRunEventType.ToolCallRequested).Sequence;
        var completed = events.First(e => e.Type == AgentRunEventType.ToolCallCompleted).Sequence;
        var history = await world.Chat.GetHistoryAsync(sessionId, Tenant, 100, Ct);

        Assert.Equal(RunForkRefusal.InsideRound, RunForkPlan.Create(history, events, runId, requested, Guid.NewGuid(), Guid.NewGuid()).Refusal);
        Assert.Equal(RunForkRefusal.HistoryGone, RunForkPlan.Create([], events, runId, completed, Guid.NewGuid(), Guid.NewGuid()).Refusal);
    }
}
