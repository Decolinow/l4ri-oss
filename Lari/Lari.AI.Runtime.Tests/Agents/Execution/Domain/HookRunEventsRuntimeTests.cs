using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The hook run events (<c>HookStarted</c>, <c>HookCompleted</c>, <c>HookFailed</c>) as the runtime publishes them: numbered on the
/// run's own sequence, in order, after the event that triggered the hook, never triggering hooks, and visible on the root run's stream
/// also for a hook of a delegated child.
/// </summary>
public sealed class HookRunEventsRuntimeTests
{
    [Fact]
    public async Task AHookOfARunEvent_IsReportedOnTheRunsStream_InOrder_AndHookEventsDoNotTriggerHooks()
    {
        var agent = AgentDefinitions.CreateDefault(
            "Hooked",
            "Has hooks.",
            hooks:
            [
                new AgentHookDefinition("on-start", AgentRunEventType.RunStarted, new HookAction(HookActionType.ExecuteTool, "noop")),
                new AgentHookDefinition("always-fails", AgentRunEventType.RunStarted, new HookAction(HookActionType.ExecuteTool, "boom")),
                // Bound to a hook event in code: it must never run, or a hook could start itself.
                new AgentHookDefinition("on-own-report", AgentRunEventType.HookCompleted, new HookAction(HookActionType.ExecuteTool, "noop"))
            ]);
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var executor = new RecordingExecutor();
        var bus = new InMemoryRunEventBus();
        using var observation = Observe(bus);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(Replies("Done.")),
            runEventBus: bus,
            hookService: new DefaultHookService(executor));

        var yielded = await runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var runId = yielded[0].RunId;
        var events = await observation.EventsOfAsync(runId, expectedHookEvents: 4);

        var hookEvents = events.Where(e => e.Type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted or AgentRunEventType.HookFailed).ToArray();
        Assert.Equal(
            [AgentRunEventType.HookStarted, AgentRunEventType.HookCompleted, AgentRunEventType.HookStarted, AgentRunEventType.HookFailed],
            hookEvents.Select(e => e.Type));
        var runStarted = events.First(e => e.Type == AgentRunEventType.RunStarted);
        Assert.All(hookEvents, e => Assert.True(e.Sequence > runStarted.Sequence));
        Assert.Equal(hookEvents.Select(e => e.Sequence).OrderBy(sequence => sequence), hookEvents.Select(e => e.Sequence));
        Assert.Equal(events.Count, events.Select(e => e.Sequence).Distinct().Count());
        Assert.All(hookEvents, e =>
        {
            Assert.Equal(runId, e.RunId);
            Assert.Equal(runId, e.RootRunId);
            Assert.Equal(agent.Name, e.AgentName);
        });

        // The hook ran for RunStarted only: the hook bound to HookCompleted never ran, and no hook ran for a hook event.
        Assert.Equal(["noop", "boom"], executor.Targets);
        // The run itself is unaffected by the failing hook.
        Assert.Contains(yielded, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(yielded, e => e.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain(yielded, e => e.Type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted or AgentRunEventType.HookFailed);
    }

    [Fact]
    public async Task AHookOfADelegatedChild_IsAlsoProjectedOntoTheRootRunsStream()
    {
        var child = AgentDefinitions.CreateDefault(
            "Specialist",
            "Handles tasks.",
            hooks: [new AgentHookDefinition("child-hook", AgentRunEventType.RunStarted, new HookAction(HookActionType.ExecuteTool, "noop"))]);
        var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", delegationTargets: [child.Id]);
        var registry = new InMemoryAgentRegistry();
        registry.Register(parent);
        registry.Register(child);

        var delegation = new ChatMessage(ChatRole.Assistant, (string?)null);
        delegation.Contents.Add(new FunctionCallContent("call_1", "delegate_to_specialist", new Dictionary<string, object?> { ["task"] = "Do it." }));
        var client = new Mock<IChatClient>();
        client
            .SetupSequence(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Stream(new ChatResponse(delegation) { FinishReason = ChatFinishReason.ToolCalls }))
            .Returns(Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Child done."))))
            .Returns(Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "All done."))));
        var bus = new InMemoryRunEventBus();
        using var observation = Observe(bus);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runEventBus: bus,
            hookService: new DefaultHookService(new RecordingExecutor()));

        var yielded = await runtime.RunAsync(new AgentRunRequest(parent.Id, "go") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var rootId = yielded[0].RunId;
        var childId = yielded.Single(e => e.Type == AgentRunEventType.RunStarted && e.RunId != rootId).RunId;
        var all = await observation.AllAsync(expectedHookEvents: 4);

        // Native: on the child's own stream.
        var native = all.Where(e => e.RunId == childId && e.Type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted).ToArray();
        Assert.Equal([AgentRunEventType.HookStarted, AgentRunEventType.HookCompleted], native.Select(e => e.Type));
        // Projected: on the root's stream, with the child as the source, on the root's own sequence.
        var projected = all.Where(e => e.RunId == rootId && e.Type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted).ToArray();
        Assert.Equal([AgentRunEventType.HookStarted, AgentRunEventType.HookCompleted], projected.Select(e => e.Type));
        Assert.All(projected, e =>
        {
            Assert.Equal(childId, e.SourceRunId);
            Assert.Equal(rootId, e.RootRunId);
            Assert.Equal("Specialist", e.AgentName);
        });
        Assert.DoesNotContain(native, e => projected.Any(p => p.EventId == e.EventId));
        var rootEvents = all.Where(e => e.RunId == rootId).ToArray();
        Assert.Equal(rootEvents.Length, rootEvents.Select(e => e.Sequence).Distinct().Count());
    }

    private static IChatClient Replies(string text)
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))));
        return client.Object;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }

    private static BusObservation Observe(InMemoryRunEventBus bus) => new(bus);

    /// <summary>Records every event published on the bus (all runs), including the hook events that the run's own stream does not yield.</summary>
    private sealed class BusObservation : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly ConcurrentQueue<AgentRunEvent> _seen = new();
        private readonly Task _observer;

        public BusObservation(InMemoryRunEventBus bus)
        {
            _observer = Task.Run(async () =>
            {
                try
                {
                    await foreach (var runEvent in bus.SubscribeAsync(AgentRunId.Empty, cancellationToken: _cancellation.Token))
                    {
                        _seen.Enqueue(runEvent);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopped by the test.
                }
            });
        }

        public async Task<IReadOnlyList<AgentRunEvent>> AllAsync(int expectedHookEvents)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                var snapshot = _seen.ToArray();
                if (snapshot.Count(e => e.Type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted or AgentRunEventType.HookFailed) >= expectedHookEvents)
                {
                    return snapshot;
                }

                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            return _seen.ToArray();
        }

        public async Task<IReadOnlyList<AgentRunEvent>> EventsOfAsync(AgentRunId runId, int expectedHookEvents)
            => (await AllAsync(expectedHookEvents)).Where(e => e.RunId == runId).ToArray();

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                _observer.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // Stopped by the test.
            }

            _cancellation.Dispose();
        }
    }

    private sealed class RecordingExecutor : IHookExecutor
    {
        private readonly List<string> _targets = [];

        public IReadOnlyList<string> Targets
        {
            get
            {
                lock (_targets)
                {
                    return _targets.ToArray();
                }
            }
        }

        public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        {
            lock (_targets)
            {
                _targets.Add(action.Target);
            }

            return action.Target == "boom"
                ? Task.FromException(new InvalidOperationException("refused"))
                : Task.CompletedTask;
        }
    }
}
