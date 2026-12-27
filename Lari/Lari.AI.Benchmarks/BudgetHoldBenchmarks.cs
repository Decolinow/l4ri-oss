using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Distribution.Redis.Billing;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Npgsql;
using StackExchange.Redis;
using Testcontainers.PostgreSql;

namespace Lari.AI.Benchmarks;

/// <summary>
/// What a budget hold costs per model call: hold plus release on the in-memory, MongoDB, PostgreSQL and Redis-fronted stores, with one or two
/// replicas (two store instances over the same server) and 16 calls in flight against one tenant budget. The <c>RedisDown</c> arm is the same
/// Redis-fronted store with a Redis that does not answer: the database serves the calls. The in-memory arm is per process and shares nothing.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 10)]
public class BudgetHoldBenchmarks
{
    private const int InFlight = 16;
    private static readonly BudgetHoldConstraint[] Constraints = [new(null, null, 1_000_000_000m)];

    private ContainerFixture _fixture = null!;
    private PostgreSqlContainer? _postgres;
    private NpgsqlDataSource? _dataSource;
    private IConnectionMultiplexer? _redis;
    private IConnectionMultiplexer? _deadRedis;
    private readonly List<BudgetHoldMirrorService> _mirrors = [];
    private readonly Fallbacks _fallbacks = new();
    private IBudgetReservationStore[] _stores = [];

    [Params("InMemory", "Mongo", "PostgreSql", "Redis", "RedisDown")]
    public string Store { get; set; } = "InMemory";

    [Params(1, 2)]
    public int Replicas { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        if (Store is "Mongo" or "Redis" or "RedisDown")
        {
            await _fixture.StartMongoAsync();
        }

        if (Store == "PostgreSql")
        {
            _postgres = new PostgreSqlBuilder("postgres:17.11-alpine3.23").Build();
            await _postgres.StartAsync();
            _dataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        }

        if (Store == "Redis")
        {
            await _fixture.StartRedisAsync();
            _redis = _fixture.GetRedisMultiplexer();
        }

        if (Store == "RedisDown")
        {
            // Nothing listens on port 1: every call fails and the breaker keeps Redis out of the path.
            _deadRedis = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=200,syncTimeout=200");
        }

        _stores = new IBudgetReservationStore[Replicas];
        for (var replica = 0; replica < Replicas; replica++)
        {
            _stores[replica] = await CreateAsync();
        }
    }

    private async Task<IBudgetReservationStore> CreateAsync()
    {
        switch (Store)
        {
            case "InMemory":
                return new InMemoryBudgetReservationStore();
            case "Mongo":
                return new MongoBudgetReservationStore(_fixture.GetMongoDatabase());
            case "PostgreSql":
                return new PostgresBudgetReservationStore(_dataSource!);
            default:
                var durable = new MongoBudgetReservationStore(_fixture.GetMongoDatabase());
                var queue = new BudgetHoldMirrorQueue(metrics: _fallbacks);
                var mirror = new BudgetHoldMirrorService(queue, durable, metrics: _fallbacks);
                await mirror.StartAsync(CancellationToken.None);
                _mirrors.Add(mirror);
                return new RedisFrontedBudgetReservationStore(_redis ?? _deadRedis!, durable, queue, metrics: _fallbacks);
        }
    }

    [Benchmark(OperationsPerInvoke = InFlight)]
    public async Task HoldAndRelease()
    {
        var calls = new Task[InFlight];
        for (var call = 0; call < InFlight; call++)
        {
            calls[call] = OneCallAsync(_stores[call % _stores.Length]);
        }

        await Task.WhenAll(calls);
    }

    private static async Task OneCallAsync(IBudgetReservationStore store)
    {
        var hold = new BudgetHold(Guid.NewGuid(), "bench", "user", "agent", BudgetHoldUnit.Tokens, string.Empty, 1_000m, DateTimeOffset.UtcNow.AddMinutes(5));
        var result = await store.TryHoldAsync(hold, Constraints, BudgetHoldMode.Exact, 0m);
        if (!result.Accepted)
        {
            throw new InvalidOperationException("The hold was refused: the benchmark would measure refusals.");
        }

        await store.ReleaseAsync(hold.TenantId, hold.Id);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        foreach (var mirror in _mirrors)
        {
            await mirror.StopAsync(CancellationToken.None);
        }

        // A Redis arm with fallbacks measured the database, not Redis: say it next to the figures.
        if (Store is "Redis" or "RedisDown")
        {
            Console.WriteLine($"// {Store}, replicas={Replicas}: {_fallbacks.Count} holds served by the database");
        }

        _redis?.Dispose();
        _deadRedis?.Dispose();
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    private sealed class Fallbacks : IBudgetHoldMetrics
    {
        private long _count;

        public long Count => Interlocked.Read(ref _count);

        public void Fallback(string to) => Interlocked.Increment(ref _count);

        public void MirrorDropped(long count)
        {
        }

        public void Reconciled(string kind, long count)
        {
        }
    }
}
