using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The delegations a model asks for in one round: the leading ones run together (up to <c>MaxParallelDelegations</c>), results and the
/// checkpoint keep the order asked, and a child that waits for a decision does not make the parent ask for its finished siblings again.
/// Concurrency is proved with gates: a child holds until the test releases it, so two children can only both be running when they run together.
/// </summary>
public sealed class ParallelDelegationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Scenario
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<string, int> _modelCalls = new();

        public required AgentDefinition Parent { get; init; }

        public required InMemoryAgentRuntime Runtime { get; init; }

        public required InMemoryRunStore RunStore { get; init; }

        /// <summary>The results the parent's model saw in the tool message of its second round, in the order they appear there.</summary>
        public List<(string CallId, string Result)> ParentSawResults { get; } = [];

        public ConcurrentQueue<string> Log { get; } = new();

        private TaskCompletionSource Gate(string task) => _gates.GetOrAdd(task, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private TaskCompletionSource Started(string task) => _started.GetOrAdd(task, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Release(string task) => Gate(task).TrySetResult();

        public Task WaitStartedAsync(string task) => Started(task).Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        public int ModelCallsOf(string task) => _modelCalls.GetValueOrDefault(task);

        public async IAsyncEnumerable<ChatResponseUpdate> ChildAsync(string task, bool gatedByApproval, IReadOnlyList<ChatMessage> history, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            _modelCalls.AddOrUpdate(task, 1, (_, count) => count + 1);
            var secretCall = "secret-" + task;
            var afterApproval = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Any(result => result.CallId == secretCall);
            if (gatedByApproval && !afterApproval)
            {
                Log.Enqueue("asks:" + task);
                Started(task).TrySetResult();
                yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(secretCall, "SecretTool") }, FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }

            if (!gatedByApproval)
            {
                Log.Enqueue("start:" + task);
                Started(task).TrySetResult();
                await Gate(task).Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                Log.Enqueue("end:" + task);
            }

            yield return new ChatResponseUpdate { Contents = { new TextContent("Report of " + task) } };
        }
    }

    /// <summary>The parent asks for the calls in order; <paramref name="gated"/> names the tasks whose child asks for an approval.</summary>
    private static Scenario Create(
        (string CallId, string Agent, string Task)[] calls,
        string[]? gated = null,
        int parallelDelegations = 3)
    {
        gated ??= [];
        var names = new[] { "Alpha", "Beta", "Gamma", "Delta" };
        var children = names.Select(name => AgentDefinitions.CreateDefault(name, "Specialist.", "You are a specialist.") with
        {
            Tools = [new ToolDescriptor("SecretTool", "Reads a secret.", []) { RequiresApproval = true }]
        }).ToArray();
        var parent = AgentDefinitions.CreateDefault(
            "Orchestrator", "Delegates.", "You orchestrate.", delegationTargets: children.Select(child => child.Id).ToList());

        Scenario? scenario = null;
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken token) =>
            {
                var history = messages.ToList();
                var offered = options?.Tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? [];
                if (offered.Any(name => name.StartsWith("delegate_to_", StringComparison.Ordinal)))
                {
                    var results = history.Where(message => message.Role == ChatRole.Tool).SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToList();
                    if (results.Count > 0)
                    {
                        scenario!.ParentSawResults.AddRange(results.Select(result => (result.CallId, result.Result?.ToString() ?? string.Empty)));
                        return Text("Parent done.");
                    }

                    return ParentCalls(calls);
                }

                var task = history.First(message => message.Role == ChatRole.User).Text;
                return scenario!.ChildAsync(task, gated.Contains(task), history, token);
            });

        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(invoker => invoker.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Returns((ToolInvocationContext context, CancellationToken _) => ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "secret-value")));

        var runStore = new InMemoryRunStore();
        var chatStore = new Lari.AI.Runtime.Conversations.Infrastructure.InMemory.InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, .. children]),
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            toolInvoker: toolInvoker.Object,
            runStore: runStore,
            runEventBus: new InMemoryRunEventBus(),
            sessionStore: chatStore,
            messageStore: chatStore,
            runtimeLimits: RuntimeLimits.Default with
            {
                MaxParallelDelegations = parallelDelegations
            });
        scenario = new Scenario { Parent = parent, Runtime = runtime, RunStore = runStore };
        return scenario;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ParentCalls((string CallId, string Agent, string Task)[] calls)
    {
        var update = new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
        foreach (var (callId, agent, task) in calls)
        {
            update.Contents.Add(new FunctionCallContent(callId, "delegate_to_" + agent.ToLowerInvariant(), new Dictionary<string, object?> { ["task"] = task }));
        }

        yield return update;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Text(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private static Task<List<AgentRunEvent>> StartAsync(Scenario scenario)
        => Task.Run(
            () => scenario.Runtime.RunAsync(new AgentRunRequest(scenario.Parent.Id, "Go.") { TenantId = string.Empty }, Ct).ToListAsync(Ct).AsTask(),
            Ct);

    private static AgentRunId[] ChildRunIds(IEnumerable<AgentRunEvent> events, AgentRunId parentRunId)
        => events.Where(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).Select(e => e.RunId).Distinct().ToArray();

    [Fact]
    public async Task TwoDelegationsOfOneRound_RunTogether_AndTheirResultsKeepTheOrderAsked()
    {
        var scenario = Create([("c1", "Alpha", "t1"), ("c2", "Beta", "t2")]);

        var run = StartAsync(scenario);
        // Both children are running before either one ends: one after the other, t2 could not start while t1 holds its gate.
        await scenario.WaitStartedAsync("t1");
        await scenario.WaitStartedAsync("t2");
        scenario.Release("t2");
        await Task.Delay(50, Ct);
        scenario.Release("t1");
        var events = await run;

        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal([("c1", "Report of t1"), ("c2", "Report of t2")], scenario.ParentSawResults.Select(r => (r.CallId, r.Result)).ToArray());
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationStarted));
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationCompleted));
    }

    [Fact]
    public async Task WithAParallelLimitOfOne_TheDelegationsRunOneAfterTheOther()
    {
        var scenario = Create([("c1", "Alpha", "t1"), ("c2", "Beta", "t2")], parallelDelegations: 1);

        var run = StartAsync(scenario);
        await scenario.WaitStartedAsync("t1");
        await Task.Delay(100, Ct);
        Assert.DoesNotContain("start:t2", scenario.Log);
        scenario.Release("t1");
        await scenario.WaitStartedAsync("t2");
        scenario.Release("t2");
        var events = await run;

        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal(["c1", "c2"], scenario.ParentSawResults.Select(r => r.CallId).ToArray());
    }

    [Fact]
    public async Task MoreDelegationsThanTheLimit_NeverRunMoreThanTheLimitAtOnce()
    {
        var scenario = Create([("c1", "Alpha", "t1"), ("c2", "Beta", "t2"), ("c3", "Gamma", "t3")], parallelDelegations: 2);

        var run = StartAsync(scenario);
        await scenario.WaitStartedAsync("t1");
        await scenario.WaitStartedAsync("t2");
        await Task.Delay(100, Ct);
        Assert.DoesNotContain("start:t3", scenario.Log);
        scenario.Release("t1");
        scenario.Release("t2");
        await scenario.WaitStartedAsync("t3");
        scenario.Release("t3");
        var events = await run;

        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal(["c1", "c2", "c3"], scenario.ParentSawResults.Select(r => r.CallId).ToArray());
    }

    [Fact]
    public async Task AChildThatWaitsForApproval_KeepsTheResultOfItsFinishedSibling_AndTheParentResumesWithBothInTheOrderAsked()
    {
        var scenario = Create([("c1", "Alpha", "gated"), ("c2", "Beta", "fast")], gated: ["gated"]);

        var run = StartAsync(scenario);
        await scenario.WaitStartedAsync("fast");
        scenario.Release("fast");
        var events = await run;
        var parentRunId = events[0].RunId;
        var gatedRunId = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.ToolCallCheckpoint!.WaitingForDelegation!.ChildRunId;

        // The parent pauses on the gated child; the sibling that finished has its result in the checkpoint and is not asked again.
        var paused = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!;
        Assert.Equal(AgentRunState.WaitingForApproval, paused.State);
        var checkpoint = paused.ToolCallCheckpoint!;
        Assert.Equal("c1", checkpoint.WaitingForDelegation!.CallId);
        Assert.Null(checkpoint.SiblingDelegations);
        var kept = Assert.Single(checkpoint.CompletedCalls);
        Assert.Equal("c2", kept.CallId);
        Assert.Contains("Report of fast", kept.Response);
        Assert.Equal(1, scenario.ModelCallsOf("fast"));

        await scenario.Runtime.ApproveToolAsync(gatedRunId, string.Empty, "secret-gated", decidedBy: "approver", cancellationToken: Ct);
        await scenario.Runtime.ResumeAsync(gatedRunId, string.Empty, Ct).ToListAsync(Ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.State);
        Assert.Equal(["c1", "c2"], scenario.ParentSawResults.Select(r => r.CallId).ToArray());
        Assert.Contains("Report of gated", scenario.ParentSawResults[0].Result);
        Assert.Contains("Report of fast", scenario.ParentSawResults[1].Result);
        Assert.Equal(1, scenario.ModelCallsOf("fast"));
    }

    [Fact]
    public async Task ASiblingThatFinishesAfterTheOtherPaused_IsNotAskedAgain_WhenTheFirstOneIsTheFastOne()
    {
        var scenario = Create([("c1", "Alpha", "fast"), ("c2", "Beta", "gated")], gated: ["gated"]);

        var run = StartAsync(scenario);
        await scenario.WaitStartedAsync("fast");
        await scenario.WaitStartedAsync("gated");
        scenario.Release("fast");
        var events = await run;
        var parentRunId = events[0].RunId;
        var gatedRunId = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.ToolCallCheckpoint!.WaitingForDelegation!.ChildRunId;

        var checkpoint = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.ToolCallCheckpoint!;
        Assert.Equal("c2", checkpoint.WaitingForDelegation!.CallId);
        Assert.Equal("c1", Assert.Single(checkpoint.CompletedCalls).CallId);

        await scenario.Runtime.ApproveToolAsync(gatedRunId, string.Empty, "secret-gated", decidedBy: "approver", cancellationToken: Ct);
        await scenario.Runtime.ResumeAsync(gatedRunId, string.Empty, Ct).ToListAsync(Ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.State);
        Assert.Equal(["c1", "c2"], scenario.ParentSawResults.Select(r => r.CallId).ToArray());
        Assert.Equal(1, scenario.ModelCallsOf("fast"));
    }

    [Fact]
    public async Task TwoChildrenWaitingForApproval_AreBothInTheCheckpoint_AndTheParentResumesOnlyWhenTheLastOneEnds()
    {
        var scenario = Create([("c1", "Alpha", "g1"), ("c2", "Beta", "g2")], gated: ["g1", "g2"]);

        var events = await StartAsync(scenario);
        var parentRunId = events[0].RunId;
        var childIds = ChildRunIds(events, parentRunId);
        Assert.Equal(2, childIds.Length);

        var paused = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!;
        Assert.Equal(AgentRunState.WaitingForApproval, paused.State);
        var checkpoint = paused.ToolCallCheckpoint!;
        Assert.Equal(["c1", "c2"], checkpoint.AllDelegationWaits().Select(wait => wait.CallId).ToArray());
        Assert.Equal(2, checkpoint.DelegationCount);
        Assert.Empty(checkpoint.CompletedCalls);

        // A person who knows only the root run reaches the approval of either child through it.
        var first = checkpoint.WaitingForDelegation!.ChildRunId;
        var second = Assert.Single(checkpoint.SiblingDelegations!).ChildRunId;
        Assert.Equal(first, await DelegatedApproval.ResolveAsync(scenario.RunStore, parentRunId, string.Empty, "secret-g1", Ct));
        Assert.Equal(second, await DelegatedApproval.ResolveAsync(scenario.RunStore, parentRunId, string.Empty, "secret-g2", Ct));

        // The second child ends first: the parent keeps waiting, now for the first one only, with the second's result kept.
        await scenario.Runtime.ApproveToolAsync(second, string.Empty, "secret-g2", decidedBy: "approver", cancellationToken: Ct);
        await scenario.Runtime.ResumeAsync(second, string.Empty, Ct).ToListAsync(Ct);

        var stillPaused = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!;
        Assert.Equal(AgentRunState.WaitingForApproval, stillPaused.State);
        Assert.Equal(first, stillPaused.ToolCallCheckpoint!.WaitingForDelegation!.ChildRunId);
        Assert.Null(stillPaused.ToolCallCheckpoint.SiblingDelegations);
        Assert.Equal("c2", Assert.Single(stillPaused.ToolCallCheckpoint.CompletedCalls).CallId);
        Assert.Empty(scenario.ParentSawResults);

        await scenario.Runtime.ApproveToolAsync(first, string.Empty, "secret-g1", decidedBy: "approver", cancellationToken: Ct);
        await scenario.Runtime.ResumeAsync(first, string.Empty, Ct).ToListAsync(Ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.State);
        Assert.Equal([("c1", "g1"), ("c2", "g2")], scenario.ParentSawResults.Select(r => (r.CallId, r.Result.Contains("Report of g1") ? "g1" : "g2")).ToArray());
    }

    [Fact]
    public async Task CancellingAParentThatWaitsOnTwoChildren_CancelsBothOfThem()
    {
        var scenario = Create([("c1", "Alpha", "g1"), ("c2", "Beta", "g2")], gated: ["g1", "g2"]);
        var events = await StartAsync(scenario);
        var parentRunId = events[0].RunId;
        var childIds = ChildRunIds(events, parentRunId);

        await scenario.Runtime.CancelWaitingRunAsync(parentRunId, string.Empty, Ct);

        Assert.Equal(AgentRunState.Cancelled, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, Ct))!.State);
        foreach (var childId in childIds)
        {
            Assert.Equal(AgentRunState.Cancelled, (await scenario.RunStore.GetAsync(childId, string.Empty, Ct))!.State);
        }
    }

    [Fact]
    public async Task CancellingTheParentWhileChildrenRun_CancelsEveryChildThatWasRunning()
    {
        var scenario = Create([("c1", "Alpha", "t1"), ("c2", "Beta", "t2")]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var run = Task.Run(
            () => scenario.Runtime.RunAsync(new AgentRunRequest(scenario.Parent.Id, "Go.") { TenantId = string.Empty }, cancellation.Token)
                .ToListAsync(CancellationToken.None).AsTask(),
            Ct);
        await scenario.WaitStartedAsync("t1");
        await scenario.WaitStartedAsync("t2");
        await cancellation.CancelAsync();
        List<AgentRunEvent>? events = null;
        try
        {
            events = await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        catch (OperationCanceledException)
        {
            // The stream may end by throwing the cancellation; the stored states below are what counts.
        }

        var startedChildren = scenario.Log.Count(entry => entry.StartsWith("start:", StringComparison.Ordinal));
        Assert.Equal(2, startedChildren);
        Assert.DoesNotContain("end:t1", scenario.Log);
        Assert.DoesNotContain("end:t2", scenario.Log);
        Assert.All(events ?? [], e => Assert.NotEqual(AgentRunEventType.RunCompleted, e.Type));
    }
}
