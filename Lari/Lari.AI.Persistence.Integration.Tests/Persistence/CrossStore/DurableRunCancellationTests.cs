using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Cancelling a run that no worker executes, against a real Redis (lease, bus, cancellation flag) and a real MongoDB (run store): a queued
/// run, or one whose worker is gone, ends as cancelled at once; a run whose lease is held is left to its worker; and a request recorded
/// while the run waited for a worker is honoured before the run starts, however long it waited.
/// </summary>
public sealed class DurableRunCancellationTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IConnectionMultiplexer? _redis;
    private IMongoDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_run_cancel"));
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }

        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task TryCancel_OfAQueuedRunWithNoWorker_EndsItAsCancelled_AndPublishesTheEvent()
    {
        var (redis, runStore) = await RequireAsync();
        var bus = new RedisRunEventBus(redis);
        var run = await CreateRunAsync(runStore, AgentRunState.Queued);

        var ended = await UnownedRunCancellation.TryCancelAsync(
            run, runStore, bus, new RedisDistributedLockService(redis), cancellationToken: Ct);

        Assert.True(ended);
        Assert.Equal(AgentRunState.Cancelled, (await runStore.GetAsync(run.Id, run.TenantId, Ct))!.State);
        Assert.Equal(1, await bus.GetLastSequenceAsync(run.Id, Ct));
    }

    [Fact]
    public async Task TryCancel_OfARunWhoseLeaseIsHeld_LeavesItToItsWorker()
    {
        var (redis, runStore) = await RequireAsync();
        var locks = new RedisDistributedLockService(redis);
        var run = await CreateRunAsync(runStore, AgentRunState.Running);
        await using var workerLease = await locks.AcquireLockAsync($"run_lock:{run.Id.Value}", TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(workerLease);

        var ended = await UnownedRunCancellation.TryCancelAsync(run, runStore, new RedisRunEventBus(redis), locks, cancellationToken: Ct);

        Assert.False(ended);
        Assert.Equal(AgentRunState.Running, (await runStore.GetAsync(run.Id, run.TenantId, Ct))!.State);
    }

    [Fact]
    public async Task ARequestThatWasRecordedBeforeAWorkerTookTheRun_IsHonouredBeforeTheRunStarts()
    {
        var (redis, runStore) = await RequireAsync();
        var run = await CreateRunAsync(runStore, AgentRunState.Queued);
        var cancellations = new RedisRunCancellationStore(redis);
        await cancellations.RequestCancellationAsync(run.Id, Ct);

        // The runtime must not be called: the run is ended before it starts.
        var runtime = new Mock<IAgentRuntime>(MockBehavior.Strict);
        var orchestrator = new DistributedAgentRunOrchestrator(
            runtime.Object,
            runStore,
            new RedisDistributedLockService(redis),
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            cancellationStore: cancellations,
            eventBus: new RedisRunEventBus(redis));

        var events = await orchestrator.ProcessRunAsync(run.Id, run.TenantId, Ct).ToListAsync(Ct);

        Assert.Empty(events);
        Assert.Equal(AgentRunState.Cancelled, (await runStore.GetAsync(run.Id, run.TenantId, Ct))!.State);
        Assert.False(await cancellations.IsCancellationRequestedAsync(run.Id, Ct));
    }

    [Fact]
    public async Task TheCancellationFlag_SurvivesLongerThanTenMinutes()
    {
        var (redis, _) = await RequireAsync();
        var runId = AgentRunId.Create();
        await new RedisRunCancellationStore(redis).RequestCancellationAsync(runId, Ct);

        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync($"lari:run:cancel:{runId.Value}");
        await new RedisRunCancellationStore(redis).ClearAsync(runId, Ct);

        Assert.NotNull(ttl);
        Assert.True(ttl > TimeSpan.FromHours(1));
    }

    private async Task<(IConnectionMultiplexer Redis, MongoRunStore RunStore)> RequireAsync()
    {
        if (_redis is null || _database is null)
        {
            Assert.Skip(
                $"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} and/or MongoDB at " +
                $"{IntegrationInfrastructure.MongoEndpointForDiagnostics} are not reachable.");
        }

        var runStore = new MongoRunStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => runStore.MigrateAsync(Ct)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

        return (_redis, runStore);
    }

    private static async Task<AgentRun> CreateRunAsync(MongoRunStore runStore, AgentRunState state)
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        var run = new AgentRun(AgentRunId.Create(), agent.Id, agent.VersionId, AgentRunState.Created, "input", "tenant-it", DateTimeOffset.UtcNow)
        {
            UserId = "user-it"
        };
        await runStore.CreateAsync(run, Ct);
        if (state != AgentRunState.Created)
        {
            await runStore.UpdateStateAsync(run.Id, AgentRunState.Queued, Ct);
        }

        if (state == AgentRunState.Running)
        {
            await runStore.UpdateStateAsync(run.Id, AgentRunState.Running, Ct);
        }

        return run with { State = state };
    }
}
