using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Application;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A deterministic plan step that names a specialist (<c>delegate_to_*</c>, or the older <c>agent_*</c> alias) runs the
/// specialist through the delegation coordinator: the same edges, limits, cycle check, access policy and child tracking as a
/// model-driven delegation.
/// </summary>
public sealed class PlanDelegationTests
{
    private const string TenantId = "tenant-a";

    private static AgentDefinition Agent(string name, params AgentDefinition[] targets) =>
        AgentDefinitions.CreateDefault(name, name + " agent", delegationTargets: targets.Select(t => t.Id).ToList()) with { TenantId = TenantId };

    private static InMemoryAgentRuntime Runtime(RuntimeLimits? limits = null, params AgentDefinition[] agents) =>
        new(agentRegistry: new InMemoryAgentRegistry(agents), runtimeLimits: limits);

    private static async Task<List<AgentRunEvent>> RunPlanAsync(
        InMemoryAgentRuntime runtime, AgentDefinition parent, string plan, string? sessionId = null, string userId = "user-a", Guid? runId = null) =>
        await runtime.RunAsync(new AgentRunRequest(parent.Id, plan)
        {
            RunId = runId,
            TenantId = TenantId,
            UserId = userId,
            SessionId = sessionId,
            ExecutionMode = AgentRunExecutionMode.Deterministic
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

    private static string Step(string tool, string input) =>
        tool + "|" + JsonSerializer.Serialize(new { input });

    private static string Output(IEnumerable<AgentRunEvent> events) =>
        string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced && e.SourceRunId is null && e.ParentRunId is null).Select(e => e.Message));

    private static bool IsError(AgentRunEvent toolCompleted) =>
        JsonSerializer.SerializeToElement(toolCompleted.Data).GetProperty("isError").GetBoolean();

    [Fact]
    public async Task AgentAliasStep_DelegatesThroughTheCoordinator()
    {
        var child = Agent("Child");
        var parent = Agent("Parent", child);
        var runtime = Runtime(agents: [parent, child]);

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Child", "hello specialist"));

        Assert.Contains(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.Contains(events, e => e.Type == AgentRunEventType.DelegationCompleted);
        var parentRunId = events[0].RunId;
        var childStarted = Assert.Single(events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId);
        Assert.Equal(parentRunId, childStarted.ParentRunId);
        var completed = Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted && e.RunId == parentRunId);
        Assert.False(IsError(completed));
        Assert.Contains("hello specialist", Output(events));
    }

    [Fact]
    public async Task DelegateToStep_DelegatesThroughTheCoordinator()
    {
        var child = Agent("Child");
        var parent = Agent("Parent", child);
        var runtime = Runtime(agents: [parent, child]);

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("delegate_to_child", "via the function name"));

        Assert.Single(events, e => e.Type == AgentRunEventType.DelegationCompleted);
        Assert.Contains("via the function name", Output(events));
    }

    [Fact]
    public async Task AgentAlias_ForANameWithUnderscoresAndSpaces_Resolves()
    {
        var withUnderscore = Agent("data_team");
        var withSpace = Agent("Risk Team");
        var parent = Agent("Parent", withUnderscore, withSpace);
        var runtime = Runtime(agents: [parent, withUnderscore, withSpace]);

        var events = await RunPlanAsync(runtime, parent,
            "tool-seq:" + Step("agent_data_team", "one") + "," + Step("agent_Risk_Team", "two"));

        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationCompleted));
        Assert.Contains("one", Output(events));
        Assert.Contains("two", Output(events));
    }

    [Fact]
    public async Task AgentAlias_ForATargetOutsideTheDelegationEdges_IsRefused()
    {
        var stranger = Agent("Stranger");
        var parent = Agent("Parent");
        var runtime = Runtime(agents: [parent, stranger]);

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Stranger", "anything"));

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != events[0].RunId);
        Assert.True(IsError(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted)));
        Assert.Contains("not enabled", Output(events));
    }

    [Fact]
    public async Task AgentAlias_ForADisabledTarget_IsRefused()
    {
        var child = Agent("Child") with { IsEnabled = false };
        var parent = Agent("Parent", child);
        var runtime = Runtime(agents: [parent, child]);

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Child", "anything"));

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.True(IsError(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted)));
    }

    [Fact]
    public async Task AgentAlias_RespectsMaxChildAgents()
    {
        var child = Agent("Child");
        var parent = Agent("Parent", child);
        var runtime = Runtime(RuntimeLimits.Default with { MaxChildAgents = 1 }, parent, child);

        var events = await RunPlanAsync(runtime, parent,
            "tool-seq:" + Step("agent_Child", "first") + "," + Step("agent_Child", "second"));

        Assert.Single(events, e => e.Type == AgentRunEventType.DelegationStarted);
        var completed = events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted && e.ParentRunId is null).ToList();
        Assert.False(IsError(completed[0]));
        Assert.True(IsError(completed[1]));
        Assert.Contains("max child agents", Output(events), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentAlias_CycleIsRejected()
    {
        var parent = Agent("Parent");
        parent = parent with { DelegationTargets = [parent.Id] };
        var runtime = Runtime(agents: [parent]);

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Parent", "again"));

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != events[0].RunId);
        Assert.True(IsError(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted)));
        Assert.Contains("cycle", Output(events), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentAlias_StopsAtTheDelegationDepthLimit()
    {
        var leaf = Agent("Leaf");
        var middle = Agent("Middle", leaf);
        var parent = Agent("Parent", middle);
        var runtime = Runtime(RuntimeLimits.Default with { MaxDelegationDepth = 1 }, parent, middle, leaf);

        var events = await RunPlanAsync(runtime, parent,
            "tool-seq:" + Step("agent_Middle", "tool-seq:" + Step("agent_Leaf", "deep")));

        // The first hop is depth 1 and runs; the second would be depth 2.
        Assert.Contains("maximum delegation depth", Output(events), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChildOfADeterministicPlanRunsDeterministic()
    {
        var leaf = Agent("Leaf");
        var middle = Agent("Middle", leaf);
        var parent = Agent("Parent", middle);
        var runtime = Runtime(agents: [parent, middle, leaf]);

        var events = await RunPlanAsync(runtime, parent,
            "tool-seq:" + Step("agent_Middle", "tool-seq:" + Step("agent_Leaf", "leaf reached")));

        Assert.True(events.Count(e => e.Type == AgentRunEventType.DelegationCompleted) >= 2);
        Assert.Contains("leaf reached", Output(events));
    }

    [Fact]
    public async Task AgentAlias_ChildMessagesAreNotInTheParentSession()
    {
        var child = Agent("Child");
        var parent = Agent("Parent", child);
        var runtime = Runtime(agents: [parent, child]);
        var session = Guid.NewGuid().ToString();

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Child", "private task"), session);

        var parentRunId = events[0].RunId;
        var native = events.Where(e => e.RunId != parentRunId && e.SourceRunId is null).ToList();
        Assert.NotEmpty(native);
        Assert.All(native, e => Assert.Null(e.SessionId));
    }

    [Fact]
    public async Task AgentAlias_ForATargetTheUserMayNotRun_IsDeniedBeforeTheChildStarts()
    {
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, "user-a", profileIds: ["developer"], cancellationToken: TestContext.Current.CancellationToken);
        var restricted = AgentDefinitions.CreateDefault("Restricted", "Needs a role.", requiredRoles: ["Specialist"]) with { TenantId = TenantId };
        var parent = Agent("Parent", restricted);
        var authorization = new DefaultAuthorizationService(access.Resolver);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, restricted]),
            authorizationService: authorization,
            toolExposurePolicy: new DefaultToolExposurePolicy(authorization, new DefaultAgentAccessPolicy(access.Resolver)),
            contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.Always });

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Restricted", "restricted work"));

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != events[0].RunId);
        Assert.True(IsError(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted)));
        Assert.Contains("not permitted", Output(events), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentAlias_StepWithoutATask_IsAnErrorResult()
    {
        var child = Agent("Child");
        var parent = Agent("Parent", child);
        var runtime = Runtime(agents: [parent, child]);

        var events = await RunPlanAsync(runtime, parent, "tool-seq:agent_Child|{}");

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.True(IsError(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted)));
    }

    [Fact]
    public async Task ParallelPlan_DelegatesEachStepAndKeepsTheChildEvents()
    {
        var one = Agent("One");
        var two = Agent("Two");
        var parent = Agent("Parent", one, two);
        var runtime = Runtime(agents: [parent, one, two]);

        var events = await RunPlanAsync(runtime, parent,
            "tool-parallel:" + Step("agent_One", "alpha") + "," + Step("agent_Two", "beta"));

        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationCompleted));
        var output = Output(events);
        Assert.Contains("alpha", output);
        Assert.Contains("beta", output);
    }

    [Fact]
    public async Task AgentAlias_ChildThatFails_GivesAnErrorResultAndTheParentContinues()
    {
        var child = Agent("Child") with { Tools = [new ToolDescriptor("Boom", "Always fails", [])] };
        var parent = Agent("Parent", child);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, child]),
            toolInvoker: new ThrowingInvoker());

        var events = await RunPlanAsync(runtime, parent, "tool-seq:" + Step("agent_Child", "tool-seq:Boom") + "," + Step("agent_Child", "second"));

        var parentRunId = events[0].RunId;
        var completed = events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted && e.RunId == parentRunId).ToList();
        Assert.True(IsError(completed[0]));
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed && e.RunId != parentRunId);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted && e.RunId == parentRunId);
    }

    private sealed class ThrowingInvoker : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("tool exploded");
    }

    [Fact]
    public async Task AModelCallNamedAfterTheAliasIsNotADelegation()
    {
        var child = Agent("Child");
        var parent = Agent("Parent", child);
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent("call_1", "agent_Child", new Dictionary<string, object?> { ["input"] = "x" }));
        var client = new Mock<IChatClient>();
        client.SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsync(new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls }))
            .Returns(ToAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, child]),
            chatClientProvider: new DefaultChatClientProvider(client.Object));

        var events = await runtime.RunAsync(new AgentRunRequest(parent.Id, "go") { TenantId = TenantId, UserId = "user-a" },
            TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != events[0].RunId);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsync(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }
}
