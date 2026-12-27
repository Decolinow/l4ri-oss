using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public class AbandonedRunRecoveryServiceTests
{
    [Fact]
    public async Task RecoverAbandonedRunsAsync_FreshRunningRun_IsNeverLockedBySweep()
    {
        var store = new InMemoryRunStore();
        var run = await CreateRunningRunAsync(store, heartbeatAt: DateTimeOffset.UtcNow);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Empty(locks.AcquiredResources);
        Assert.Equal(AgentRunState.Running, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        eventBus.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_StaleRunningRun_IsRecoveredAsFailed()
    {
        var store = new InMemoryRunStore();
        var run = await CreateRunningRunAsync(store, heartbeatAt: DateTimeOffset.UtcNow.AddMinutes(-10));
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Failed, stored!.State);
        Assert.Equal(new[] { $"run_lock:{run.Id.Value}" }, locks.AcquiredResources);
        Assert.Equal(1, locks.ReleasedCount);
        eventBus.Verify(
            bus => bus.PublishAsync(
                It.Is<AgentRunEvent>(evt =>
                    evt.Type == AgentRunEventType.RunFailed
                    && evt.RunId == run.Id
                    && evt.TenantId == run.TenantId
                    && evt.Message.Contains("interrupted", StringComparison.Ordinal)
                    && evt.Message.Contains("again", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_StaleDelegatedRun_IsProtectedByFreshRootHeartbeat()
    {
        var store = new InMemoryRunStore();
        var root = await CreateRunningRunAsync(store, heartbeatAt: DateTimeOffset.UtcNow);
        var child = NewRun(DateTimeOffset.UtcNow.AddMinutes(-10)) with
        {
            ParentRunId = root.Id,
            RootRunId = root.Id,
            DelegationDepth = 1
        };
        await store.CreateAsync(child, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(child.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(child.Id, AgentRunState.Running, TestContext.Current.CancellationToken);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Running, (await store.GetAsync(child.Id, child.TenantId, TestContext.Current.CancellationToken))!.State);
        Assert.Empty(locks.AcquiredResources);
        eventBus.Verify(bus => bus.PublishAsync(It.IsAny<AgentRunEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_StaleQueuedRun_IsRecoveredAsFailed()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(createdAt: DateTimeOffset.UtcNow.AddHours(-1));
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Failed, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        eventBus.Verify(
            bus => bus.PublishAsync(
                It.Is<AgentRunEvent>(evt => evt.Type == AgentRunEventType.RunFailed && evt.RunId == run.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_StaleCreatedRun_IsRecoveredAsFailed()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(createdAt: DateTimeOffset.UtcNow.AddHours(-1));
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Failed, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        eventBus.Verify(
            bus => bus.PublishAsync(
                It.Is<AgentRunEvent>(evt => evt.Type == AgentRunEventType.RunFailed && evt.RunId == run.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_FreshCreatedRun_IsLeftAlone()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(createdAt: DateTimeOffset.UtcNow);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Created, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        Assert.Empty(locks.AcquiredResources);
        eventBus.Verify(bus => bus.PublishAsync(It.IsAny<AgentRunEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_UsesOneInjectedTimestampForRunAndEvent()
    {
        var now = new DateTimeOffset(2026, 11, 10, 13, 0, 0, TimeSpan.Zero);
        var store = new InMemoryRunStore();
        var run = await CreateRunningRunAsync(store, heartbeatAt: now.AddMinutes(-10));
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus, timeProvider: new FixedTimeProvider(now))
            .RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(now, stored!.CompletedAt);
        eventBus.Verify(
            bus => bus.PublishAsync(
                It.Is<AgentRunEvent>(evt =>
                    evt.Type == AgentRunEventType.RunFailed
                    && evt.RunId == run.Id
                    && evt.Timestamp == now),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_RunWithoutHeartbeat_IsStaleWhenCreatedLongAgo()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(createdAt: DateTimeOffset.UtcNow.AddHours(-1));
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        await CreateService(store, locks, eventBus).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Failed, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_PagesThroughEveryStaleCandidate()
    {
        var store = new InMemoryRunStore();
        var stale = new List<AgentRun>();
        for (var index = 0; index < 5; index++)
        {
            stale.Add(await CreateRunningRunAsync(store, heartbeatAt: DateTimeOffset.UtcNow.AddMinutes(-10)));
        }

        var fresh = await CreateRunningRunAsync(store, heartbeatAt: DateTimeOffset.UtcNow);
        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();

        // Page size 2 forces three pages for five candidates, so the cursor must advance across pages.
        await CreateService(store, locks, eventBus, pageSize: 2).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        foreach (var run in stale)
        {
            Assert.Equal(AgentRunState.Failed, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        }

        Assert.Equal(AgentRunState.Running, (await store.GetAsync(fresh.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        Assert.Equal(5, locks.AcquiredResources.Count);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_WhenLeaseIsStillHeld_LeavesRunUntouchedAndTerminates()
    {
        var store = new InMemoryRunStore();
        var run = await CreateRunningRunAsync(store, heartbeatAt: DateTimeOffset.UtcNow.AddMinutes(-10));
        var locks = new RecordingLockService { HeldResources = { $"run_lock:{run.Id.Value}" } };
        var eventBus = new Mock<IRunEventBus>();

        // A held lease keeps the run a candidate, so the sweep must still advance past it instead of looping on it.
        await CreateService(store, locks, eventBus, pageSize: 1).RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Running, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        eventBus.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_WhenRunCompletedBeforeLeaseWasClaimed_ReleasesLeaseWithoutOverwritingState()
    {
        var run = NewRun(createdAt: DateTimeOffset.UtcNow.AddHours(-1));
        var completedRun = run with { State = AgentRunState.Completed };
        var runStore = new Mock<IRunStore>();
        // Only Running candidates exist; the sweep also asks for Queued and Created ones.
        runStore
            .Setup(store => store.ListStaleByStateAsync(
                It.IsAny<AgentRunState>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<AgentRunId?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AgentRun>)[]);
        runStore
            .Setup(store => store.ListStaleByStateAsync(
                AgentRunState.Running,
                It.IsAny<DateTimeOffset>(),
                It.IsAny<AgentRunId?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AgentRun>)[run]);
        runStore
            .Setup(store => store.GetAsync(run.Id, "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(completedRun);
        var lockService = new Mock<IDistributedLockService>();
        var handle = new FakeLockHandle($"run_lock:{run.Id.Value}");
        lockService
            .Setup(service => service.AcquireLockAsync(
                $"run_lock:{run.Id.Value}",
                It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle);
        var eventBus = new Mock<IRunEventBus>();

        await new AbandonedRunRecoveryService(
            runStore.Object,
            lockService.Object,
            eventBus.Object,
            NullLogger<AbandonedRunRecoveryService>.Instance,
            pollInterval: TimeSpan.FromMilliseconds(10))
            .RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        runStore.Verify(
            store => store.CompleteAsync(It.IsAny<RunCompletion>(), It.IsAny<CancellationToken>()),
            Times.Never);
        eventBus.Verify(
            bus => bus.PublishAsync(It.IsAny<AgentRunEvent>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.True(handle.IsReleased);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_WhenRunCompletesAfterRead_ContinuesWithRemainingCandidates()
    {
        var firstRun = NewRun(DateTimeOffset.UtcNow.AddHours(-1)) with { State = AgentRunState.Running };
        var completedFirstRun = firstRun with { State = AgentRunState.Completed };
        var secondRun = NewRun(DateTimeOffset.UtcNow.AddHours(-1)) with { State = AgentRunState.Running };
        var runStore = new Mock<IRunStore>();
        // Only Running candidates exist; the sweep also asks for Queued and Created ones.
        runStore
            .Setup(store => store.ListStaleByStateAsync(
                It.IsAny<AgentRunState>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<AgentRunId?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AgentRun>)[]);
        runStore
            .Setup(store => store.ListStaleByStateAsync(
                AgentRunState.Running,
                It.IsAny<DateTimeOffset>(),
                It.IsAny<AgentRunId?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AgentRun>)[firstRun, secondRun]);
        runStore
            .SetupSequence(store => store.GetAsync(firstRun.Id, firstRun.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstRun)
            .ReturnsAsync(completedFirstRun);
        runStore
            .Setup(store => store.GetAsync(secondRun.Id, secondRun.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(secondRun);
        runStore
            .Setup(store => store.CompleteAsync(
                It.Is<RunCompletion>(completion => completion.RunId == firstRun.Id),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromException(new InvalidOperationException("The run completed concurrently.")));
        runStore
            .Setup(store => store.CompleteAsync(
                It.Is<RunCompletion>(completion => completion.RunId == secondRun.Id),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);

        var locks = new RecordingLockService();
        var eventBus = new Mock<IRunEventBus>();
        await CreateService(runStore.Object, locks, eventBus)
            .RecoverAbandonedRunsAsync(TestContext.Current.CancellationToken);

        runStore.Verify(
            store => store.CompleteAsync(
                It.Is<RunCompletion>(completion => completion.RunId == firstRun.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
        runStore.Verify(
            store => store.CompleteAsync(
                It.Is<RunCompletion>(completion => completion.RunId == secondRun.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
        eventBus.Verify(
            bus => bus.PublishAsync(
                It.Is<AgentRunEvent>(evt => evt.Type == AgentRunEventType.RunFailed && evt.RunId == firstRun.Id),
                It.IsAny<CancellationToken>()),
            Times.Never);
        eventBus.Verify(
            bus => bus.PublishAsync(
                It.Is<AgentRunEvent>(evt => evt.Type == AgentRunEventType.RunFailed && evt.RunId == secondRun.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal(2, locks.ReleasedCount);
    }

    [Fact]
    public void Constructor_RejectsNonPositivePageSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateService(
            new InMemoryRunStore(),
            new RecordingLockService(),
            new Mock<IRunEventBus>(),
            pageSize: 0));
    }

    private static AbandonedRunRecoveryService CreateService(
        IRunStore store,
        IDistributedLockService locks,
        Mock<IRunEventBus> eventBus,
        int? pageSize = null,
        TimeProvider? timeProvider = null)
        => new(
            store,
            locks,
            eventBus.Object,
            NullLogger<AbandonedRunRecoveryService>.Instance,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pageSize: pageSize,
            timeProvider: timeProvider);

    private static async Task<AgentRun> CreateRunningRunAsync(InMemoryRunStore store, DateTimeOffset heartbeatAt)
    {
        var run = NewRun(createdAt: heartbeatAt.AddMinutes(-1));
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken);
        await store.RecordHeartbeatAsync(run.Id, heartbeatAt, TestContext.Current.CancellationToken);
        return run;
    }

    private static AgentRun NewRun(DateTimeOffset createdAt)
    {
        var agent = new AgentId(Guid.NewGuid());
        return new AgentRun(
            AgentRunId.Create(),
            agent,
            new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Created,
            "input",
            "tenant-1",
            createdAt)
        {
            UserId = "user-1"
        };
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>Grants every lock except resources listed in <see cref="HeldResources"/>, and records each attempt.</summary>
    private sealed class RecordingLockService : IDistributedLockService
    {
        public List<string> AcquiredResources { get; } = new();
        public HashSet<string> HeldResources { get; } = new();
        public int ReleasedCount { get; private set; }

        public Task<IDistributedLockHandle?> AcquireLockAsync(
            string resourceKey,
            TimeSpan? expiry = null,
            CancellationToken cancellationToken = default)
        {
            AcquiredResources.Add(resourceKey);
            if (HeldResources.Contains(resourceKey))
            {
                return Task.FromResult<IDistributedLockHandle?>(null);
            }

            return Task.FromResult<IDistributedLockHandle?>(new FakeLockHandle(resourceKey, () => ReleasedCount++));
        }
    }

    private sealed class FakeLockHandle : IDistributedLockHandle
    {
        private readonly Action? _onRelease;

        public FakeLockHandle(string resourceKey, Action? onRelease = null)
        {
            ResourceKey = resourceKey;
            _onRelease = onRelease;
        }

        public string ResourceKey { get; }
        public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
        public TimeSpan Expiry { get; } = TimeSpan.FromSeconds(30);
        public bool IsReleased { get; private set; }

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            Release();
            return Task.CompletedTask;
        }

        public void Dispose() => Release();

        public ValueTask DisposeAsync()
        {
            Release();
            return ValueTask.CompletedTask;
        }

        private void Release()
        {
            if (IsReleased)
            {
                return;
            }

            IsReleased = true;
            _onRelease?.Invoke();
        }
    }
}
