using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

public class SingleNodeAgentRunOrchestratorTests
{
    [Fact]
    public async Task ProcessRunAsync_WhenRunDoesNotExist_YieldsNoEvents()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var runId = AgentRunId.Create();
        runStore
            .Setup(store => store.GetAsync(runId, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentRun?)null);

        var events = await new SingleNodeAgentRunOrchestrator(runtime.Object, runStore.Object)
            .ProcessRunAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
        runtime.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessRunAsync_ForNewRun_RebuildsRequestAndStreamsRuntimeEvents()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var checkpointStore = new Mock<IRunCheckpointStore>();
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        var run = new AgentRun(
            AgentRunId.Create(),
            agent.Id,
            agent.VersionId,
            AgentRunState.Created,
            "input",
            "tenant-1",
            DateTimeOffset.UtcNow)
        {
            SessionId = Guid.NewGuid().ToString(),
            UserId = "user-1"
        };
        var expectedEvent = new AgentRunEvent(AgentRunEventType.RunStarted, "event", DateTimeOffset.UtcNow)
        {
            RunId = run.Id
        };
        var sequencedEvent = expectedEvent with { Sequence = 5 };
        runStore
            .Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        checkpointStore
            .Setup(store => store.UpsertAsync(It.IsAny<AgentRunCheckpoint>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        runtime
            .Setup(service => service.RunAsync(
                It.Is<AgentRunRequest>(request =>
                    request.AgentId == run.AgentId
                    && request.RunId == run.Id.Value
                    && request.Input == run.Input
                    && request.SessionId == run.SessionId
                    && request.TenantId == run.TenantId
                    && request.UserId == run.UserId),
                It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(sequencedEvent));

        var events = await new SingleNodeAgentRunOrchestrator(runtime.Object, runStore.Object, checkpointStore: checkpointStore.Object)
            .ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([sequencedEvent], events);
        checkpointStore.Verify(
            store => store.UpsertAsync(
                It.Is<AgentRunCheckpoint>(checkpoint =>
                    checkpoint.RunId == run.Id
                    && checkpoint.LastSequence == 0
                    && checkpoint.State == AgentRunState.Created),
                It.IsAny<CancellationToken>()),
            Times.Once);
        checkpointStore.Verify(
            store => store.UpsertAsync(
                It.Is<AgentRunCheckpoint>(checkpoint =>
                    checkpoint.RunId == run.Id
                    && checkpoint.LastSequence == 5
                    && checkpoint.State == AgentRunState.Running
                    && checkpoint.LastEventType == AgentRunEventType.RunStarted),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenAlreadyProcessingTheSameRun_SecondCallYieldsNoEventsWithoutTouchingRuntime()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        var run = new AgentRun(
            AgentRunId.Create(),
            agent.Id,
            agent.VersionId,
            AgentRunState.Created,
            "input",
            "tenant-1",
            DateTimeOffset.UtcNow);

        // Block the first call inside GetAsync (after it has already claimed
        // the in-process guard) so a second concurrent call for the same run
        // can be attempted while the first is still "in flight" â€” simulating
        // a double-clicked resume or a retried HTTP request.
        var gate = new TaskCompletionSource();
        var getCount = 0;
        runStore
            .Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref getCount) == 1)
                {
                    await gate.Task;
                }
                return run;
            });
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(new AgentRunEvent(AgentRunEventType.RunStarted, "event", DateTimeOffset.UtcNow) { RunId = run.Id }));

        var orchestrator = new SingleNodeAgentRunOrchestrator(runtime.Object, runStore.Object);

        await using var firstEnumerator = orchestrator.ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken).GetAsyncEnumerator(cancellationToken: TestContext.Current.CancellationToken);
        var firstMoveNext = firstEnumerator.MoveNextAsync().AsTask();

        var secondCallEvents = await orchestrator.ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(secondCallEvents);
        runtime.VerifyNoOtherCalls();

        gate.SetResult();
        Assert.True(await firstMoveNext);
        Assert.Equal(AgentRunEventType.RunStarted, firstEnumerator.Current.Type);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenCancellationRequestedBeforeStart_CancelsRuntimeExecution()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var cancellationStore = new InMemoryRunCancellationStore();
        var run = CreateRun();
        await cancellationStore.RequestCancellationAsync(run.Id, cancellationToken: TestContext.Current.CancellationToken);
        runStore
            .Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var cancellationObserved = new TaskCompletionSource();
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) =>
                LongRunningEventsUntilCancelledAsync(token, cancellationObserved));

        var orchestrator = new SingleNodeAgentRunOrchestrator(
            runtime.Object,
            runStore.Object,
            cancellationStore: cancellationStore,
            cancellationPollInterval: TimeSpan.FromMilliseconds(10));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => orchestrator.ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.True(await Task.WhenAny(cancellationObserved.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)) == cancellationObserved.Task);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenCancellationStoreFailsOnce_DoesNotCancelTheRun()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var run = CreateRun();
        runStore
            .Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        var cancellationStore = new DistributedAgentRunOrchestratorTests.FlakyCancellationStore();
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) => StartedThenCompletedAsync(run.Id, token));

        var events = await new SingleNodeAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMilliseconds(5))
            .ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [AgentRunEventType.RunStarted, AgentRunEventType.RunCompleted],
            events.Select(evt => evt.Type));
        Assert.True(cancellationStore.Checks >= 2, "The watcher must keep polling after a transient failure.");
    }

    private static async IAsyncEnumerable<AgentRunEvent> StartedThenCompletedAsync(
        AgentRunId runId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        yield return new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow) { RunId = runId };
        await Task.Delay(TimeSpan.FromMilliseconds(150), token);
        yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "completed", DateTimeOffset.UtcNow) { RunId = runId };
    }

    [Theory]
    [InlineData(AgentRunEventType.RunCompleted)]
    [InlineData(AgentRunEventType.BudgetExceeded)]
    [InlineData(AgentRunEventType.ContextLimitExceeded)]
    public async Task ProcessRunAsync_OnTerminalEvent_ClearsAnyCancellationFlag(
        AgentRunEventType terminalEventType)
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var cancellationStore = new Mock<IRunCancellationStore>();
        var run = CreateRun();
        runStore
            .Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        cancellationStore
            .Setup(store => store.IsCancellationRequestedAsync(run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(new AgentRunEvent(terminalEventType, "done", DateTimeOffset.UtcNow) { RunId = run.Id }));

        await new SingleNodeAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                cancellationStore: cancellationStore.Object,
                cancellationPollInterval: TimeSpan.FromMilliseconds(10))
            .ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        cancellationStore.Verify(
            store => store.ClearAsync(run.Id, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenTheRunPausesWithACancelRequestPending_CancelsItAndClearsTheFlag()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var cancellationStore = new InMemoryRunCancellationStore();
        var created = CreateRun();
        var waiting = created with { State = AgentRunState.WaitingForApproval };
        runStore
            .SetupSequence(store => store.GetAsync(created.Id, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(created)
            .ReturnsAsync(waiting);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(new AgentRunEvent(AgentRunEventType.ApprovalRequested, "paused", DateTimeOffset.UtcNow) { RunId = created.Id }));
        await cancellationStore.RequestCancellationAsync(created.Id, TestContext.Current.CancellationToken);

        await new SingleNodeAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMilliseconds(500))
            .ProcessRunAsync(created.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        runtime.Verify(r => r.CancelWaitingRunAsync(created.Id, string.Empty, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(await cancellationStore.IsCancellationRequestedAsync(created.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProcessRunAsync_DuplicateDispatchOfAFinishedRun_KeepsTheCheckpointLastSequence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var checkpointStore = new InMemoryRunCheckpointStore();
        var run = CreateRun() with { State = AgentRunState.Completed };
        runStore
            .Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        await checkpointStore.UpsertAsync(
            new AgentRunCheckpoint(run.Id, AgentRunState.Completed, 12, DateTimeOffset.UtcNow)
            {
                LastEventType = AgentRunEventType.RunCompleted,
                LastMessage = "done"
            },
            cancellationToken);

        var events = await new SingleNodeAgentRunOrchestrator(runtime.Object, runStore.Object, checkpointStore: checkpointStore)
            .ProcessRunAsync(run.Id, string.Empty, cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Empty(events);
        var checkpoint = await checkpointStore.GetAsync(run.Id, cancellationToken);
        Assert.Equal(12, checkpoint!.LastSequence);
        Assert.Equal(AgentRunEventType.RunCompleted, checkpoint.LastEventType);
        Assert.Equal("done", checkpoint.LastMessage);
        runtime.VerifyNoOtherCalls();
    }

    private static AgentRun CreateRun()
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        return new AgentRun(
            AgentRunId.Create(),
            agent.Id,
            agent.VersionId,
            AgentRunState.Created,
            "input",
            "tenant-1",
            DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenACancelArrivesWhileAnEventIsBeingRecorded_StillEndsWithRunCancelled()
    {
        // The model streams text: a person cancels between two events. The checkpoint of the next progress event must not be
        // written with the cancelled processing token, or the orchestrator throws and the caller ends the run as RunFailed.
        var runtime = new Mock<IAgentRuntime>();
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        var run = new AgentRun(AgentRunId.Create(), agent.Id, agent.VersionId, AgentRunState.Created, "input", "tenant-1", DateTimeOffset.UtcNow);
        var runStore = new Mock<IRunStore>();
        runStore.Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        var cancellationStore = new InMemoryRunCancellationStore();
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) => StreamThenCancelAsync(run.Id, token, cancellationStore));

        var events = await new SingleNodeAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                checkpointStore: new InMemoryRunCheckpointStore(),
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMilliseconds(5))
            .ProcessRunAsync(run.Id, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [AgentRunEventType.RunStarted, AgentRunEventType.OutputDeltaProduced, AgentRunEventType.RunCancelled],
            events.Select(runEvent => runEvent.Type));
    }

    private static async IAsyncEnumerable<AgentRunEvent> StreamThenCancelAsync(
        AgentRunId runId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        IRunCancellationStore cancellationStore)
    {
        yield return new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 1 };
        await cancellationStore.RequestCancellationAsync(runId, CancellationToken.None);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(2, CancellationToken.None);
        }

        // A chunk the provider had already delivered arrives after the cancel was observed.
        yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "chunk", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 2 };
        yield return new AgentRunEvent(AgentRunEventType.RunCancelled, "Run cancelled.", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 3 };
    }

    private static async IAsyncEnumerable<AgentRunEvent> LongRunningEventsUntilCancelledAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        TaskCompletionSource cancellationObserved)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        finally
        {
            cancellationObserved.TrySetResult();
        }

        yield break;
    }

    private static async IAsyncEnumerable<AgentRunEvent> SingleEvent(AgentRunEvent runEvent)
    {
        yield return runEvent;
        await Task.Yield();
    }
}
