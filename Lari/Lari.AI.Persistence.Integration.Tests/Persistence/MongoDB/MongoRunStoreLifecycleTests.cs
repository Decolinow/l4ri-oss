using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="MongoRunStore"/> lifecycle enforcement, heartbeat storage, keyset paging
/// and the abandoned-run sweep against the live MongoDB test instance.
/// </summary>
public sealed class MongoRunStoreLifecycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UpdateStateAsync_InvalidTransition_ThrowsAndLeavesStoredStateUnchanged()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var run = NewRun(AgentRunState.Created);
            await store.CreateAsync(run, cancellationToken);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.UpdateStateAsync(run.Id, AgentRunState.Running, cancellationToken).AsTask());

            Assert.Equal(AgentRunState.Created, (await store.GetAsync(run.Id, "tenant-1", cancellationToken))!.State);
        });
    }

    [Fact]
    public async Task CompleteAsync_TerminalRunCannotBeReopened()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var run = await CreateRunningAsync(store, cancellationToken);
            await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), cancellationToken);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.UpdateStateAsync(run.Id, AgentRunState.Running, cancellationToken).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now, "late"), cancellationToken).AsTask());

            var stored = await store.GetAsync(run.Id, "tenant-1", cancellationToken);
            Assert.Equal(AgentRunState.Completed, stored!.State);
            Assert.Null(stored.ErrorMessage);
        });
    }

    [Fact]
    public async Task CompleteAsync_ConcurrentWriters_OnlyOneTerminalTransitionWins()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var run = await CreateRunningAsync(store, cancellationToken);

            var outcomes = await Task.WhenAll(
                AttemptAsync(store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), cancellationToken)),
                AttemptAsync(store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Cancelled, Now), cancellationToken)));

            Assert.Equal(1, outcomes.Count(succeeded => succeeded));
            var stored = await store.GetAsync(run.Id, "tenant-1", cancellationToken);
            Assert.Contains(stored!.State, new[] { AgentRunState.Completed, AgentRunState.Cancelled });
        });
    }

    [Fact]
    public async Task CompleteAsync_ReapplyingSameFinalState_KeepsOriginalCompletion()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var run = await CreateRunningAsync(store, cancellationToken);
            await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now, "first"), cancellationToken);

            await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now.AddMinutes(1), "second"), cancellationToken);

            var stored = await store.GetAsync(run.Id, "tenant-1", cancellationToken);
            Assert.Equal("first", stored!.ErrorMessage);
        });
    }

    [Fact]
    public async Task RecordHeartbeatAsync_RoundTripsTimestamp()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var run = await CreateRunningAsync(store, cancellationToken);

            await store.RecordHeartbeatAsync(run.Id, Now, cancellationToken);

            var stored = await store.GetAsync(run.Id, "tenant-1", cancellationToken);
            Assert.Equal(Now, stored!.LastHeartbeatAt);
            Assert.Equal(AgentRunState.Running, stored.State);
        });
    }

    [Fact]
    public async Task ListStaleByStateAsync_PagesByIdAndSkipsFreshRuns()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var stale = new List<AgentRun>();
            for (var index = 0; index < 5; index++)
            {
                var run = await CreateRunningAsync(store, cancellationToken);
                await store.RecordHeartbeatAsync(run.Id, Now.AddMinutes(-10), cancellationToken);
                stale.Add(run);
            }

            var fresh = await CreateRunningAsync(store, cancellationToken);
            await store.RecordHeartbeatAsync(fresh.Id, Now, cancellationToken);

            var collected = new List<AgentRun>();
            AgentRunId? cursor = null;
            while (true)
            {
                var page = await store.ListStaleByStateAsync(
                    AgentRunState.Running, Now.AddMinutes(-5), cursor, limit: 2, cancellationToken);
                if (page.Count == 0)
                {
                    break;
                }

                collected.AddRange(page);
                cursor = page[^1].Id;
            }

            Assert.Equal(
                stale.Select(run => run.Id.Value).Order(),
                collected.Select(run => run.Id.Value).Order());
            Assert.DoesNotContain(collected, run => run.Id == fresh.Id);
        });
    }

    [Fact]
    public async Task ListStaleByStateAsync_RunWithoutHeartbeat_IsStaleWhenCreatedBeforeCutoff()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var old = NewRun(AgentRunState.Running, createdAt: Now.AddHours(-1));
            await store.CreateAsync(old, cancellationToken);

            var candidates = await store.ListStaleByStateAsync(
                AgentRunState.Running, Now.AddMinutes(-5), afterRunId: null, limit: 10, cancellationToken);

            Assert.Contains(candidates, run => run.Id == old.Id);
        });
    }

    [Fact]
    public async Task AbandonedRunRecoveryService_OverMongo_LeavesFreshRunUnlockedAndRecoversStaleRun()
    {
        await WithStoreAsync(async (store, cancellationToken) =>
        {
            var fresh = await CreateRunningAsync(store, cancellationToken);
            await store.RecordHeartbeatAsync(fresh.Id, DateTimeOffset.UtcNow, cancellationToken);
            var stale = await CreateRunningAsync(store, cancellationToken);
            await store.RecordHeartbeatAsync(stale.Id, DateTimeOffset.UtcNow.AddMinutes(-10), cancellationToken);
            var locks = new CountingLockService();

            await new AbandonedRunRecoveryService(
                store,
                locks,
                new InMemoryRunEventBus(),
                NullLogger<AbandonedRunRecoveryService>.Instance)
                .RecoverAbandonedRunsAsync(cancellationToken);

            Assert.DoesNotContain($"run_lock:{fresh.Id.Value}", locks.Requested);
            Assert.Equal(AgentRunState.Running, (await store.GetAsync(fresh.Id, "tenant-1", cancellationToken))!.State);
            Assert.Equal(AgentRunState.Failed, (await store.GetAsync(stale.Id, "tenant-1", cancellationToken))!.State);
        });
    }

    [Fact]
    public async Task MigrateAsync_CreatesStaleLookupIndex()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_run_lifecycle"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoRunStore(database);
            if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => store.MigrateAsync(TestContext.Current.CancellationToken)))
            {
                Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
            }

            var indexes = await (await database.GetCollection<MongoAgentRun>("agent_runs")
                .Indexes.ListAsync(TestContext.Current.CancellationToken))
                .ToListAsync(TestContext.Current.CancellationToken);

            Assert.Contains(indexes, index =>
                index["key"].AsBsonDocument.Names.SequenceEqual(["State", "LastHeartbeatAt"]));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(
                database,
                TestContext.Current.CancellationToken);
        }
    }

    private static async Task<bool> AttemptAsync(ValueTask operation)
    {
        try
        {
            await operation;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<AgentRun> CreateRunningAsync(MongoRunStore store, CancellationToken cancellationToken)
    {
        var run = NewRun(AgentRunState.Created);
        await store.CreateAsync(run, cancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, cancellationToken);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, cancellationToken);
        return run;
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

    private static async Task WithStoreAsync(Func<MongoRunStore, CancellationToken, Task> test)
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_run_lifecycle"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoRunStore(database);
            if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => store.MigrateAsync(TestContext.Current.CancellationToken)))
            {
                Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
            }

            await test(store, TestContext.Current.CancellationToken);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(
                database,
                TestContext.Current.CancellationToken);
        }
    }

    private sealed class CountingLockService : IDistributedLockService
    {
        private readonly NoOpDistributedLockService _inner = new();

        public List<string> Requested { get; } = new();

        public Task<IDistributedLockHandle?> AcquireLockAsync(
            string resourceKey,
            TimeSpan? expiry = null,
            CancellationToken cancellationToken = default)
        {
            Requested.Add(resourceKey);
            return _inner.AcquireLockAsync(resourceKey, expiry, cancellationToken);
        }
    }
}
