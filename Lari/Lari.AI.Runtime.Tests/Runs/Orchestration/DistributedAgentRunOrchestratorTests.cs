using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Threading;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

public class DistributedAgentRunOrchestratorTests
{
    [Fact]
    public async Task ProcessRunAsync_WhenLockIsUnavailable_DoesNotExecuteRun()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var runId = AgentRunId.Create();
        lockService
            .Setup(service => service.AcquireLockAsync(
                $"run_lock:{runId.Value}",
                TimeSpan.FromMinutes(5),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IDistributedLockHandle?)null);

        var events = await CreateOrchestrator(runtime, runStore, lockService)
            .ProcessRunAsync(runId, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
        runtime.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessRunAsync_WhenLeaseAcquired_RecordsHeartbeatBeforeExecuting()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var handle = new FakeLockHandle("run_lock:x");
        var runId = AgentRunId.Create();
        SetupLock(lockService, runId, handle);
        runStore
            .Setup(store => store.GetAsync(runId, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentRun?)null);

        await CreateOrchestrator(runtime, runStore, lockService)
            .ProcessRunAsync(runId, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        runStore.Verify(
            store => store.RecordHeartbeatAsync(runId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenCancelledRightAfterTheLeaseIsTaken_ReleasesTheLease()
    {
        // The first heartbeat runs right after the lease is taken. A cancellation there must not skip the release.
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var handle = new FakeLockHandle("run_lock:x");
        var runId = AgentRunId.Create();
        SetupLock(lockService, runId, handle);
        runStore
            .Setup(store => store.RecordHeartbeatAsync(runId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await CreateOrchestrator(runtime, runStore, lockService)
                .ProcessRunAsync(runId, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(handle.IsReleased);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenRunDoesNotExist_ReleasesLockWithoutExecuting()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var handle = new FakeLockHandle("run_lock:x");
        var runId = AgentRunId.Create();
        SetupLock(lockService, runId, handle);
        runStore
            .Setup(store => store.GetAsync(runId, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentRun?)null);

        var events = await CreateOrchestrator(runtime, runStore, lockService)
            .ProcessRunAsync(runId, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
        Assert.True(handle.IsReleased);
        runtime.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(AgentRunState.Created)]
    [InlineData(AgentRunState.Queued)]
    public async Task ProcessRunAsync_ForNewRun_RebuildsRequestAndStreamsRuntimeEvents(
        AgentRunState state)
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var checkpointStore = new Mock<IRunCheckpointStore>();
        var run = CreateRun(state);
        var expectedEvent = CreateEvent(run.Id, AgentRunEventType.RunStarted) with { Sequence = 7 };
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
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
            .Returns(SingleEvent(expectedEvent));

        var events = await CreateOrchestrator(runtime, runStore, lockService, checkpointStore)
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([expectedEvent], events);
        checkpointStore.Verify(
            store => store.UpsertAsync(
                It.Is<AgentRunCheckpoint>(checkpoint =>
                    checkpoint.RunId == run.Id
                    && checkpoint.LastSequence == 0
                    && checkpoint.State == state),
                It.IsAny<CancellationToken>()),
            Times.Once);
        checkpointStore.Verify(
            store => store.UpsertAsync(
                It.Is<AgentRunCheckpoint>(checkpoint =>
                    checkpoint.RunId == run.Id
                    && checkpoint.LastSequence == 7
                    && checkpoint.State == AgentRunState.Running
                    && checkpoint.LastEventType == AgentRunEventType.RunStarted),
                It.IsAny<CancellationToken>()),
            Times.Once);
        runtime.VerifyAll();
    }

    [Fact]
    public async Task ProcessRunAsync_DuplicateDispatchOfAFinishedRun_KeepsTheCheckpointLastSequence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var checkpointStore = new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunCheckpointStore();
        var run = CreateRun(AgentRunState.Completed);
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        await checkpointStore.UpsertAsync(
            new AgentRunCheckpoint(run.Id, AgentRunState.Completed, 12, DateTimeOffset.UtcNow)
            {
                LastEventType = AgentRunEventType.RunCompleted,
                LastMessage = "done"
            },
            cancellationToken);

        var orchestrator = new DistributedAgentRunOrchestrator(
            runtime.Object,
            runStore.Object,
            lockService.Object,
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            checkpointStore: checkpointStore);
        var events = await orchestrator
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Empty(events);
        var checkpoint = await checkpointStore.GetAsync(run.Id, cancellationToken);
        Assert.Equal(12, checkpoint!.LastSequence);
        Assert.Equal(AgentRunEventType.RunCompleted, checkpoint.LastEventType);
        Assert.Equal("done", checkpoint.LastMessage);
        runtime.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(AgentRunEventType.BudgetExceeded)]
    [InlineData(AgentRunEventType.ContextLimitExceeded)]
    public async Task ProcessRunAsync_TerminalFailure_IsCheckpointedAsFailed(
        AgentRunEventType terminalEventType)
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var checkpointStore = new Mock<IRunCheckpointStore>();
        var run = CreateRun(AgentRunState.Created);
        var terminalEvent = CreateEvent(run.Id, terminalEventType) with { Sequence = 7 };
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        checkpointStore
            .Setup(store => store.UpsertAsync(It.IsAny<AgentRunCheckpoint>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(terminalEvent));

        await CreateOrchestrator(runtime, runStore, lockService, checkpointStore)
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        checkpointStore.Verify(
            store => store.UpsertAsync(
                It.Is<AgentRunCheckpoint>(checkpoint =>
                    checkpoint.State == AgentRunState.Failed
                    && checkpoint.LastEventType == terminalEventType
                    && checkpoint.LastSequence == 7),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenCancellationIsObserved_PersistsTerminalCheckpointAfterTokenCancellation()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var checkpointStore = new Mock<IRunCheckpointStore>();
        var cancellationStore = new Mock<IRunCancellationStore>();
        var run = CreateRun(AgentRunState.Created);
        var runtimeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpointTokens = new Dictionary<AgentRunEventType, CancellationToken>();
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        checkpointStore
            .Setup(store => store.UpsertAsync(It.IsAny<AgentRunCheckpoint>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunCheckpoint checkpoint, CancellationToken token) =>
            {
                if (checkpoint.LastEventType is { } eventType)
                {
                    checkpointTokens[eventType] = token;
                }

                return ValueTask.CompletedTask;
            });
        cancellationStore
            .Setup(store => store.IsCancellationRequestedAsync(run.Id, It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(runtimeStarted.Task.IsCompleted));
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) =>
                StartedThenCancelledAsync(run.Id, token, runtimeStarted));

        var events = await new DistributedAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                lockService.Object,
                NullLogger<DistributedAgentRunOrchestrator>.Instance,
                checkpointStore: checkpointStore.Object,
                cancellationStore: cancellationStore.Object,
                cancellationPollInterval: TimeSpan.FromMilliseconds(5))
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [AgentRunEventType.RunStarted, AgentRunEventType.RunCancelled],
            events.Select(runEvent => runEvent.Type));
        Assert.True(checkpointTokens.TryGetValue(AgentRunEventType.RunCancelled, out var terminalCheckpointToken));
        Assert.False(terminalCheckpointToken.IsCancellationRequested);
        Assert.False(terminalCheckpointToken.CanBeCanceled);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenWaitingForApproval_ResumesExistingRun()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(AgentRunState.WaitingForApproval);
        var expectedEvent = CreateEvent(run.Id, AgentRunEventType.AgentStarted);
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        runtime
            .Setup(service => service.ResumeAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(expectedEvent));

        var events = await CreateOrchestrator(runtime, runStore, lockService)
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([expectedEvent], events);
        runtime.Verify(
            service => service.RunAsync(
                It.IsAny<AgentRunRequest>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        runtime.VerifyAll();
    }

    [Theory]
    [InlineData(AgentRunState.Running)]
    [InlineData(AgentRunState.Completed)]
    [InlineData(AgentRunState.Failed)]
    public async Task ProcessRunAsync_ForNonActionableState_DoesNotExecuteRuntime(
        AgentRunState state)
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(state);
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var events = await CreateOrchestrator(runtime, runStore, lockService)
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
        runtime.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessRunAsync_OnCompletion_ReleasesTheLease()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(AgentRunState.Created);
        var handle = new FakeLockHandle($"run_lock:{run.Id.Value}");
        SetupLock(lockService, run.Id, handle);
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(CreateEvent(run.Id, AgentRunEventType.RunCompleted)));

        await CreateOrchestrator(runtime, runStore, lockService)
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(handle.IsReleased);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenLeaseOwnershipIsLostDuringRenewal_CancelsRuntimeExecution()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(AgentRunState.Created);
        var handle = new FakeLockHandle($"run_lock:{run.Id.Value}") { RenewalSucceeds = false };
        SetupLock(lockService, run.Id, handle);
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var cancellationObserved = new TaskCompletionSource();
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) =>
                LongRunningEventsUntilCancelledAsync(token, cancellationObserved));

        var orchestrator = CreateOrchestrator(
            runtime,
            runStore,
            lockService,
            renewalInterval: TimeSpan.FromMilliseconds(10));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => orchestrator.ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.True(await Task.WhenAny(cancellationObserved.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)) == cancellationObserved.Task);
        Assert.True(handle.IsReleased);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenTheLeaseIsLost_TheRunStateIsNotChangedByThisNode()
    {
        var token = TestContext.Current.CancellationToken;
        var harness = new Lari.AI.Runtime.Tests.Agents.Execution.Faults.FaultHarness(
            [Lari.AI.Runtime.Tests.Agents.Execution.Faults.ScriptedTurn.Hang()]);
        await harness.SeedRunAsync(AgentRunState.Created);
        var lockService = new Mock<IDistributedLockService>();
        var handle = new FakeLockHandle($"run_lock:{harness.RunId.Value}");
        SetupLock(lockService, harness.RunId, handle);
        // The lease is lost once the run is running on this node.
        _ = Task.Run(async () =>
        {
            while ((await harness.GetRunAsync())!.State != AgentRunState.Running)
            {
                await Task.Delay(2, token);
            }

            handle.RenewalSucceeds = false;
        }, token);
        var orchestrator = new DistributedAgentRunOrchestrator(
            harness.Runtime,
            harness.RunStore,
            lockService.Object,
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            TimeSpan.FromMilliseconds(10));

        try
        {
            await orchestrator.ProcessRunAsync(harness.RunId, string.Empty, token).ToListAsync(token);
        }
        catch (OperationCanceledException)
        {
            // The node stops; it must not record that as the run's outcome.
        }

        // Another node may own the run now: this one leaves its state and its terminal event alone.
        var run = await harness.GetRunAsync();
        Assert.Equal(AgentRunState.Running, run!.State);
        Assert.DoesNotContain(harness.EventBus.Published, e => e.RunId == harness.RunId
            && e.Type is AgentRunEventType.RunCancelled or AgentRunEventType.RunFailed or AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenLeaseRenewalThrows_CancelsRunAndStopsToolInvocations()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(AgentRunState.Created);
        var handle = new ThrowingRenewalLockHandle($"run_lock:{run.Id.Value}");
        SetupLock(lockService, run.Id, handle);
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var toolInvocations = 0;
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) =>
                SimulatedToolLoopAsync(run.Id, token, () => Interlocked.Increment(ref toolInvocations)));

        var orchestrator = CreateOrchestrator(
            runtime,
            runStore,
            lockService,
            renewalInterval: TimeSpan.FromMilliseconds(10));

        // A renewal exception must cancel the run (surfacing as cancellation to the caller),
        // not let the simulated tool loop run to completion.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => orchestrator.ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        var invocationsAtStop = Volatile.Read(ref toolInvocations);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        Assert.Equal(invocationsAtStop, Volatile.Read(ref toolInvocations));
        Assert.True(handle.RenewalAttempts >= 1);
        Assert.True(handle.IsReleased);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenCancellationStoreFailsOnce_DoesNotCancelTheRun()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(AgentRunState.Created);
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        var secondCancellationPollObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationStore = new FlakyCancellationStore(secondCancellationPollObserved);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) =>
                StartedThenCompletedAsync(run.Id, token, secondCancellationPollObserved.Task));

        var events = await new DistributedAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                lockService.Object,
                NullLogger<DistributedAgentRunOrchestrator>.Instance,
                TimeSpan.FromMinutes(1),
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMilliseconds(5))
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [AgentRunEventType.RunStarted, AgentRunEventType.RunCompleted],
            events.Select(evt => evt.Type));
        Assert.True(cancellationStore.Checks >= 2, "The watcher must keep polling after a transient failure.");
    }

    [Fact]
    public async Task ProcessRunAsync_WhenTheRunPausesWithACancelRequestPending_CancelsItAndClearsTheFlag()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var cancellationStore = new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunCancellationStore();
        var created = CreateRun(AgentRunState.Created);
        var waiting = created with { State = AgentRunState.WaitingForApproval };
        SetupLock(lockService, created.Id, new FakeLockHandle($"run_lock:{created.Id.Value}"));
        runStore
            .SetupSequence(store => store.GetAsync(created.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(created)
            .ReturnsAsync(waiting);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(CreateEvent(created.Id, AgentRunEventType.ApprovalRequested)));
        await cancellationStore.RequestCancellationAsync(created.Id, TestContext.Current.CancellationToken);

        await new DistributedAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                lockService.Object,
                NullLogger<DistributedAgentRunOrchestrator>.Instance,
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMilliseconds(500))
            .ProcessRunAsync(created.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        runtime.Verify(r => r.CancelWaitingRunAsync(created.Id, "tenant-1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(await cancellationStore.IsCancellationRequestedAsync(created.Id, TestContext.Current.CancellationToken));
    }

    private static async IAsyncEnumerable<AgentRunEvent> SimulatedToolLoopAsync(
        AgentRunId runId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        Action onToolInvocation)
    {
        for (var step = 0; step < 200; step++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), token);
            onToolInvocation();
            yield return CreateEvent(runId, AgentRunEventType.AgentStarted);
        }
    }

    private static async IAsyncEnumerable<AgentRunEvent> StartedThenCompletedAsync(
        AgentRunId runId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        Task secondCancellationPollObserved)
    {
        yield return CreateEvent(runId, AgentRunEventType.RunStarted);
        await secondCancellationPollObserved.WaitAsync(TimeSpan.FromSeconds(5), token);
        yield return CreateEvent(runId, AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task ProcessRunAsync_WhenACancelArrivesWhileAnEventIsBeingRecorded_StillEndsWithRunCancelled()
    {
        var runtime = new Mock<IAgentRuntime>();
        var runStore = new Mock<IRunStore>();
        var lockService = new Mock<IDistributedLockService>();
        var run = CreateRun(AgentRunState.Created);
        var cancellationStore = new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunCancellationStore();
        SetupLock(lockService, run.Id, new FakeLockHandle($"run_lock:{run.Id.Value}"));
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunRequest _, CancellationToken token) => StreamThenCancelAsync(run.Id, token, cancellationStore));

        var events = await new DistributedAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                lockService.Object,
                NullLogger<DistributedAgentRunOrchestrator>.Instance,
                checkpointStore: new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunCheckpointStore(),
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMilliseconds(5))
            .ProcessRunAsync(run.Id, "tenant-1", cancellationToken: TestContext.Current.CancellationToken)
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
        yield return CreateEvent(runId, AgentRunEventType.RunStarted);
        await cancellationStore.RequestCancellationAsync(runId, CancellationToken.None);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(2, CancellationToken.None);
        }

        // A chunk the provider had already delivered arrives after the cancel was observed.
        yield return CreateEvent(runId, AgentRunEventType.OutputDeltaProduced);
        yield return CreateEvent(runId, AgentRunEventType.RunCancelled);
    }

    private static async IAsyncEnumerable<AgentRunEvent> StartedThenCancelledAsync(
        AgentRunId runId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        TaskCompletionSource runtimeStarted)
    {
        yield return CreateEvent(runId, AgentRunEventType.RunStarted);
        runtimeStarted.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        yield return CreateEvent(runId, AgentRunEventType.RunCancelled);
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

    private static DistributedAgentRunOrchestrator CreateOrchestrator(
        Mock<IAgentRuntime> runtime,
        Mock<IRunStore> runStore,
        Mock<IDistributedLockService> lockService,
        Mock<IRunCheckpointStore>? checkpointStore = null,
        TimeSpan? renewalInterval = null)
        => new(
            runtime.Object,
            runStore.Object,
            lockService.Object,
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            renewalInterval,
            checkpointStore?.Object);

    private static AgentRun CreateRun(AgentRunState state)
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        return new AgentRun(
            AgentRunId.Create(),
            agent.Id,
            agent.VersionId,
            state,
            "input",
            "tenant-1",
            DateTimeOffset.UtcNow)
        {
            SessionId = Guid.NewGuid().ToString(),
            UserId = "user-1"
        };
    }

    private static AgentRunEvent CreateEvent(AgentRunId runId, AgentRunEventType type)
        => new(type, "event", DateTimeOffset.UtcNow) { RunId = runId };

    private static async IAsyncEnumerable<AgentRunEvent> SingleEvent(AgentRunEvent runEvent)
    {
        yield return runEvent;
        await Task.Yield();
    }

    private static void SetupLock(
        Mock<IDistributedLockService> lockService,
        AgentRunId runId,
        IDistributedLockHandle handle)
    {
        lockService
            .Setup(service => service.AcquireLockAsync(
                $"run_lock:{runId.Value}",
                TimeSpan.FromMinutes(5),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);
    }

    /// <summary>
    /// In-memory stand-in for a Redis lease: tracks release, and can simulate
    /// losing ownership (renewal returning false) so tests do not depend on a
    /// real Redis instance.
    /// </summary>
    /// <summary>
    /// Lease whose renewal fails with an exception (e.g. the Redis connection drops),
    /// which the orchestrator must treat the same as lost ownership.
    /// </summary>
    private sealed class ThrowingRenewalLockHandle(string resourceKey) : IDistributedLockHandle
    {
        private int _renewalAttempts;

        public string ResourceKey { get; } = resourceKey;
        public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
        public TimeSpan Expiry { get; } = TimeSpan.FromMinutes(5);
        public bool IsReleased { get; private set; }
        public int RenewalAttempts => Volatile.Read(ref _renewalAttempts);

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _renewalAttempts);
            throw new InvalidOperationException("Redis connection lost during lease renewal.");
        }

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            IsReleased = true;
            return Task.CompletedTask;
        }

        public void Dispose() => IsReleased = true;

        public ValueTask DisposeAsync()
        {
            IsReleased = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Cancellation store whose first poll fails with a transient error and whose
    /// later polls report that no cancellation was requested.
    /// </summary>
    internal sealed class FlakyCancellationStore : IRunCancellationStore
    {
        private readonly TaskCompletionSource? _secondCheckObserved;
        private int _checks;

        public FlakyCancellationStore(TaskCompletionSource? secondCheckObserved = null)
        {
            _secondCheckObserved = secondCheckObserved;
        }

        public int Checks => Volatile.Read(ref _checks);

        public ValueTask RequestCancellationAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public async ValueTask<bool> IsCancellationRequestedAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        {
            var check = Interlocked.Increment(ref _checks);
            if (check == 1)
            {
                throw new InvalidOperationException("Transient cancellation store failure.");
            }

            if (check == 2)
            {
                _secondCheckObserved?.TrySetResult();
            }

            await Task.Yield();
            return false;
        }

        public ValueTask ClearAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class FakeLockHandle(string resourceKey) : IDistributedLockHandle
    {
        public string ResourceKey { get; } = resourceKey;
        public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
        public TimeSpan Expiry { get; } = TimeSpan.FromMinutes(5);
        public bool IsReleased { get; private set; }
        public bool RenewalSucceeds { get; set; } = true;
        public int RenewalCount { get; private set; }

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default)
        {
            RenewalCount++;
            return Task.FromResult(RenewalSucceeds);
        }

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            IsReleased = true;
            return Task.CompletedTask;
        }

        public void Dispose() => IsReleased = true;

        public ValueTask DisposeAsync()
        {
            IsReleased = true;
            return ValueTask.CompletedTask;
        }
    }
}
