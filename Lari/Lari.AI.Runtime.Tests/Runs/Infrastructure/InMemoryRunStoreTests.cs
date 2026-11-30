using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Infrastructure;

public class InMemoryRunStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UpdateStateAsync_AcceptsLegalLifecycle()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.WaitingForApproval, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken);
        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Completed, stored!.State);
    }

    [Fact]
    public async Task UpdateStateAsync_RejectsSkippingQueued()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(AgentRunState.Created, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task UpdateStateAsync_RejectsAnyTransitionOutOfTerminalState()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Running);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken).AsTask());

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Completed, stored!.State);
    }

    [Fact]
    public async Task UpdateStateAsync_ExpectedFromMismatch_IsRefusedAndLeavesStateUnchanged()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);

        // The run is Queued, so a caller that expects Created must not move it to Failed.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateStateAsync(
                run.Id,
                AgentRunState.Failed,
                TestContext.Current.CancellationToken,
                expectedFrom: AgentRunState.Created).AsTask());

        Assert.Equal(AgentRunState.Queued, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task UpdateStateAsync_ExpectedFromMatch_Applies()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);

        await store.UpdateStateAsync(
            run.Id,
            AgentRunState.Running,
            TestContext.Current.CancellationToken,
            expectedFrom: AgentRunState.Queued);

        Assert.Equal(AgentRunState.Running, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task CompleteAsync_RejectsCompletingRunThatNeverStarted()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task CompleteAsync_AcceptsCancellingAQueuedRun()
    {
        // A run that is cancelled between the Queued and Running writes must still be ended.
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);

        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Cancelled, Now, "stop"), TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Cancelled, stored!.State);
    }

    [Fact]
    public async Task CompleteAsync_AcceptsFailingRunThatNeverQueued()
    {
        // A run can fail before it is queued (for example a rejected request during setup).
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now, "boom"), TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Failed, stored!.State);
        Assert.Equal("boom", stored.ErrorMessage);
    }

    [Fact]
    public async Task UpdateStateAsync_RejectsRunningAfterCompleted()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, TestContext.Current.CancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken);
        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task CompleteAsync_RejectsNonTerminalFinalState()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Running);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        // Running -> WaitingForApproval is a legal edge, but a RunCompletion must carry a terminal state,
        // so the non-terminal completion is rejected at construction and never reaches the store.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RunCompletion(run.Id, AgentRunState.WaitingForApproval, Now));

        Assert.Equal(AgentRunState.Running, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task CompleteAsync_ReapplyingSameFinalState_KeepsOriginalCompletion()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Running);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now, "first"), TestContext.Current.CancellationToken);

        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now.AddMinutes(1), "second"), TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal("first", stored!.ErrorMessage);
        Assert.Equal(Now, stored.CompletedAt);
    }

    [Fact]
    public async Task UpdateStateAsync_ReapplyingCurrentState_IsNoOp()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Running);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        await store.UpdateStateAsync(run.Id, AgentRunState.Running, TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Running, (await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task UpdateStateAsync_MissingRun_IsIgnored()
    {
        var store = new InMemoryRunStore();

        await store.UpdateStateAsync(AgentRunId.Create(), AgentRunState.Running, TestContext.Current.CancellationToken);
        await store.CompleteAsync(new RunCompletion(AgentRunId.Create(), AgentRunState.Failed, Now), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CompleteAsync_EvictsOldestTerminalRunsAboveCap_AndKeepsActiveRuns()
    {
        var store = new InMemoryRunStore(new InMemoryRunStoreOptions { MaxTerminalRuns = 3 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var activeA = NewRun(AgentRunState.Running, Now.AddDays(-30));
        var activeB = NewRun(AgentRunState.WaitingForApproval, Now.AddDays(-30));
        await store.CreateAsync(activeA, cancellationToken);
        await store.CreateAsync(activeB, cancellationToken);

        var terminal = new List<AgentRun>();
        for (var index = 0; index < 5; index++)
        {
            var run = NewRun(AgentRunState.Running, Now.AddMinutes(index));
            terminal.Add(run);
            await store.CreateAsync(run, cancellationToken);
            await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now.AddMinutes(index)), cancellationToken);
        }

        // Two oldest terminal runs are evicted; the newest three remain.
        Assert.Null(await store.GetAsync(terminal[0].Id, "tenant-1", cancellationToken));
        Assert.Null(await store.GetAsync(terminal[1].Id, "tenant-1", cancellationToken));
        Assert.NotNull(await store.GetAsync(terminal[2].Id, "tenant-1", cancellationToken));
        Assert.NotNull(await store.GetAsync(terminal[3].Id, "tenant-1", cancellationToken));
        Assert.NotNull(await store.GetAsync(terminal[4].Id, "tenant-1", cancellationToken));

        // Active runs are never evicted, even when they are older than every terminal run.
        Assert.Equal(AgentRunState.Running, (await store.GetAsync(activeA.Id, "tenant-1", cancellationToken))!.State);
        Assert.Equal(AgentRunState.WaitingForApproval, (await store.GetAsync(activeB.Id, "tenant-1", cancellationToken))!.State);
        Assert.Equal(5, store.RunCountForTests);
    }

    [Fact]
    public async Task ZeroCap_EvictsEveryTerminalRunButNeverAnActiveRun()
    {
        var store = new InMemoryRunStore(new InMemoryRunStoreOptions { MaxTerminalRuns = 0 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var active = NewRun(AgentRunState.Running);
        var finished = NewRun(AgentRunState.Running);
        await store.CreateAsync(active, cancellationToken);
        await store.CreateAsync(finished, cancellationToken);

        await store.CompleteAsync(new RunCompletion(finished.Id, AgentRunState.Completed, Now), cancellationToken);

        Assert.Null(await store.GetAsync(finished.Id, "tenant-1", cancellationToken));
        Assert.NotNull(await store.GetAsync(active.Id, "tenant-1", cancellationToken));
    }

    [Fact]
    public void Constructor_RejectsNegativeTerminalRunCap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new InMemoryRunStore(new InMemoryRunStoreOptions { MaxTerminalRuns = -1 }));
    }

    [Fact]
    public async Task ListStaleByStateAsync_ReturnsOnlyStaleRunningRunsInIdOrder()
    {
        var store = new InMemoryRunStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        var cutoff = Now;
        var stale = Enumerable.Range(0, 5)
            .Select(_ => NewRun(AgentRunState.Running, cutoff.AddHours(-1)))
            .ToArray();
        var fresh = NewRun(AgentRunState.Running, cutoff.AddHours(-1));
        var queuedStale = NewRun(AgentRunState.Queued, cutoff.AddHours(-1));
        foreach (var run in stale.Append(fresh).Append(queuedStale))
        {
            await store.CreateAsync(run, cancellationToken);
        }

        await store.RecordHeartbeatAsync(fresh.Id, cutoff.AddMinutes(1), cancellationToken);

        var collected = await CollectAllAsync(store, cutoff, pageSize: 2, cancellationToken);

        Assert.Equal(
            stale.Select(run => run.Id.Value).Order(),
            collected.Select(run => run.Id.Value));
        Assert.DoesNotContain(collected, run => run.Id == fresh.Id);
        Assert.DoesNotContain(collected, run => run.Id == queuedStale.Id);
    }

    [Fact]
    public async Task ListStaleByStateAsync_FreshHeartbeat_IsNotACandidate()
    {
        var store = new InMemoryRunStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        var run = NewRun(AgentRunState.Running, Now.AddHours(-1));
        await store.CreateAsync(run, cancellationToken);

        await store.RecordHeartbeatAsync(run.Id, Now.AddSeconds(-10), cancellationToken);

        var candidates = await store.ListStaleByStateAsync(
            AgentRunState.Running, Now.AddMinutes(-5), afterRunId: null, limit: 10, cancellationToken);
        Assert.Empty(candidates);
    }

    [Fact]
    public async Task ListStaleByStateAsync_RejectsNonPositiveLimit()
    {
        var store = new InMemoryRunStore();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListStaleByStateAsync(AgentRunState.Running, Now, afterRunId: null, limit: 0, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task RecordHeartbeatAsync_PersistsTimestampWithoutChangingState()
    {
        var store = new InMemoryRunStore();
        var run = NewRun(AgentRunState.Running);
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        await store.RecordHeartbeatAsync(run.Id, Now, TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(Now, stored!.LastHeartbeatAt);
        Assert.Equal(AgentRunState.Running, stored.State);
    }

    private static AgentRun NewRun(AgentRunState state, DateTimeOffset? createdAt = null)
        => new(
            AgentRunId.Create(),
            new AgentId(Guid.NewGuid()),
            new AgentVersionId(Guid.NewGuid()),
            state,
            "input",
            "tenant-1",
            createdAt ?? Now);

    internal static async Task<List<AgentRun>> CollectAllAsync(
        IRunStore store,
        DateTimeOffset heartbeatBefore,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var collected = new List<AgentRun>();
        AgentRunId? cursor = null;
        while (true)
        {
            var page = await store.ListStaleByStateAsync(
                AgentRunState.Running, heartbeatBefore, cursor, pageSize, cancellationToken);
            if (page.Count == 0)
            {
                return collected;
            }

            collected.AddRange(page);
            cursor = page[^1].Id;
        }
    }
}
