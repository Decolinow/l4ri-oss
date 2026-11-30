using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using MongoDB.Driver;
using StackExchange.Redis;

namespace Lari.Samples.ResilientRuns;

/// <summary>
/// The durable layer both nodes share: the run store, the checkpoint store, the event bus, the cancellation store, the
/// step-idempotency store and the lock. Offline these are the in-memory implementations, shared by object reference between
/// two in-process nodes, which simulates shared durable stores and proves nothing about behavior across processes. In real
/// mode they are Redis and MongoDB implementations of the same ports.
/// </summary>
public sealed class SharedLayer : IAsyncDisposable
{
    private readonly IConnectionMultiplexer? _redis;
    private readonly IMongoClient? _mongo;
    private readonly string? _databaseName;

    private SharedLayer(
        IRunStore runs, IRunCheckpointStore checkpoints, IRunEventBus bus, IRunCancellationStore cancellation,
        IRunStepIdempotencyStore steps, IDistributedLockService locks, ManualTimeProvider? clock,
        IConnectionMultiplexer? redis = null, IMongoClient? mongo = null, string? databaseName = null)
    {
        Runs = runs;
        Checkpoints = checkpoints;
        Bus = bus;
        Cancellation = cancellation;
        Steps = steps;
        Locks = locks;
        Clock = clock;
        _redis = redis;
        _mongo = mongo;
        _databaseName = databaseName;
        // Agents, tools and module enablement stay in process in both modes: the example is about run execution.
        Agents = new InMemoryAgentRegistry();
        Tools = new InMemoryToolRegistry(Agents);
        Modules = new InMemoryModuleEnablementStore();
    }

    /// <summary>The run store.</summary>
    public IRunStore Runs { get; }

    /// <summary>The checkpoint store.</summary>
    public IRunCheckpointStore Checkpoints { get; }

    /// <summary>The event bus.</summary>
    public IRunEventBus Bus { get; }

    /// <summary>The cancellation store.</summary>
    public IRunCancellationStore Cancellation { get; }

    /// <summary>The step-idempotency store.</summary>
    public IRunStepIdempotencyStore Steps { get; }

    /// <summary>The lock service (one instance for both nodes).</summary>
    public IDistributedLockService Locks { get; }

    /// <summary>The clock of the lock and of the recovery sweep; <c>null</c> in real mode (real time passes there).</summary>
    public ManualTimeProvider? Clock { get; }

    /// <summary>True when the stores are Redis and MongoDB.</summary>
    public bool IsReal => _redis is not null;

    /// <summary>The agent registry both nodes read, so an agent has the same id on both.</summary>
    public InMemoryAgentRegistry Agents { get; }

    /// <summary>The tool registry both nodes read.</summary>
    public InMemoryToolRegistry Tools { get; }

    /// <summary>The module enablement both nodes read.</summary>
    public IModuleEnablementStore Modules { get; }

    /// <summary>
    /// The in-memory layer. The clock starts at the current time, not at a fixed date, because the orchestrator stamps run
    /// heartbeats with the system clock while the lock and the recovery sweep read the injected one: advancing a clock that
    /// started in the past would never make a heartbeat look stale.
    /// </summary>
    public static SharedLayer InMemory()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        return new SharedLayer(
            new InMemoryRunStore(), new InMemoryRunCheckpointStore(), new InMemoryRunEventBus(), new InMemoryRunCancellationStore(),
            new InMemoryRunStepIdempotencyStore(), new InMemoryDistributedLockService(clock), clock);
    }

    /// <summary>
    /// Redis for the lease, the events, the cancellation flag and the step idempotency, and MongoDB for the runs and the
    /// checkpoints, in a database created for this run and dropped by <see cref="DisposeAsync"/>. The connection strings are
    /// the caller's: nothing here has a default endpoint.
    /// </summary>
    public static async Task<SharedLayer> RealAsync(string redisConnection, string mongoConnection, CancellationToken cancellationToken)
    {
        var redis = await ConnectionMultiplexer.ConnectAsync(redisConnection).ConfigureAwait(false);
        Lari.AI.Persistence.MongoDB.Serialization.LariMongoSerialization.Configure();
        var mongo = new MongoClient(mongoConnection);
        var databaseName = "lari_sample_runs_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var database = mongo.GetDatabase(databaseName);
        var runs = new MongoRunStore(database);
        var checkpoints = new MongoRunCheckpointStore(database);
        await runs.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await checkpoints.MigrateAsync(cancellationToken).ConfigureAwait(false);
        return new SharedLayer(
            runs, checkpoints, new RedisRunEventBus(redis), new RedisRunCancellationStore(redis),
            new RedisRunStepIdempotencyStore(redis), new RedisDistributedLockService(redis), clock: null, redis, mongo, databaseName);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_mongo is not null && _databaseName is not null)
        {
            // Only the database this run created is dropped.
            await _mongo.DropDatabaseAsync(_databaseName).ConfigureAwait(false);
        }

        if (_redis is not null)
        {
            await _redis.DisposeAsync().ConfigureAwait(false);
        }
    }
}
