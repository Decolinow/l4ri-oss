using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Runtime.Identity.Caching;
using StackExchange.Redis;

namespace Lari.AI.Benchmarks;

/// <summary>
/// What the access profile cache costs per permission check with the in-process layer only (<c>Lari:Access:Cache:Mode=process</c>):
/// a hit, a miss and an invalidation. The store behind the cache answers from memory, so a miss is the overhead of the cache and not the
/// cost of the database reads it saves. Short run: <c>dotnet run -c Release -- --filter *AccessCacheMemory* --job short</c>.
/// </summary>
[MemoryDiagnoser]
public class AccessCacheMemoryBenchmarks
{
    private const string Tenant = "tenant-1";
    private const string User = "user-1";

    private readonly StaticAccessResolver _store = new();
    private AccessCacheCoordinator _cache = null!;
    private CachingEffectiveAccessResolver _resolver = null!;
    private CachingAccessInvalidator _invalidator = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var options = new AccessCacheOptions { L1TtlSeconds = 30 };
        _cache = new AccessCacheCoordinator(
            options, AccessCacheMode.Process, new ProcessAccessCacheBackend(), new AccessCacheValueCodec(new byte[32]));
        _resolver = new CachingEffectiveAccessResolver(_store, _cache);
        _invalidator = new CachingAccessInvalidator(_cache);
        await _resolver.ResolveAsync(Tenant, User);
    }

    [GlobalCleanup]
    public void Cleanup() => _cache.Dispose();

    /// <summary>No cache: the in-memory store alone, the floor of every other figure.</summary>
    [Benchmark(Baseline = true)]
    public ValueTask<EffectiveAccess?> Uncached() => _store.ResolveAsync(Tenant, User);

    /// <summary>A read served by the in-process layer (after 30 s without a write the entry is computed again, once).</summary>
    [Benchmark]
    public ValueTask<EffectiveAccess?> ReadHit() => _resolver.ResolveAsync(Tenant, User);

    /// <summary>A read whose entry was dropped in this process: the epoch is read, the store answers and the entry is stored again.</summary>
    [Benchmark]
    public ValueTask<EffectiveAccess?> ReadMiss()
    {
        _cache.InvalidateLocal(Tenant);
        return _resolver.ResolveAsync(Tenant, User);
    }

    /// <summary>The invalidation a write of a membership, account or profile pays.</summary>
    [Benchmark]
    public ValueTask Invalidate() => _invalidator.InvalidateTenantAsync(Tenant, "benchmark");
}

/// <summary>
/// The same operations on the Redis layer (needs Docker). The in-process layer is off, so every read goes to Redis; compare with
/// <see cref="AccessCacheMemoryBenchmarks"/> for what that layer saves.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class AccessCacheRedisBenchmarks : IAsyncDisposable
{
    private const string User = "user-1";

    // A tenant per run: a reused server holds no value of an earlier one.
    private readonly string _tenant = "bench-" + Guid.NewGuid().ToString("N");
    private ContainerFixture _fixture = null!;
    private IConnectionMultiplexer _redis = null!;
    private AccessCacheCoordinator _cache = null!;
    private CachingEffectiveAccessResolver _resolver = null!;
    private CachingAccessInvalidator _invalidator = null!;
    private int _user;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartRedisAsync();
        _redis = _fixture.GetRedisMultiplexer();
        var options = new AccessCacheOptions { L1TtlSeconds = 0, L2TtlSeconds = 300, RedisTimeoutMilliseconds = 2000 };
        _cache = new AccessCacheCoordinator(
            options,
            AccessCacheMode.Redis,
            new RedisAccessCacheBackend(() => _redis, options),
            new AccessCacheValueCodec(new byte[32]));
        _resolver = new CachingEffectiveAccessResolver(new StaticAccessResolver(), _cache);
        _invalidator = new CachingAccessInvalidator(_cache);
        await _resolver.ResolveAsync(_tenant, User);
    }

    /// <summary>A read served by Redis: one round trip, the integrity check and the deserialisation.</summary>
    [Benchmark(Baseline = true)]
    public ValueTask<EffectiveAccess?> ReadHit() => _resolver.ResolveAsync(_tenant, User);

    /// <summary>A read of a user with no stored value: the Redis read, the store and the Redis write.</summary>
    [Benchmark]
    public ValueTask<EffectiveAccess?> ReadMiss()
        => _resolver.ResolveAsync(_tenant, "miss-" + Interlocked.Increment(ref _user));

    /// <summary>The invalidation: the tenant's epoch is raised and announced.</summary>
    [Benchmark]
    public ValueTask Invalidate() => _invalidator.InvalidateTenantAsync(_tenant, "benchmark");

    [GlobalCleanup]
    public async Task Cleanup()
    {
        // An open circuit means Redis failed and the figures are of the fallback, not of the cache.
        var failed = _cache.Circuit.IsOpen;
        await DisposeAsync();
        if (failed)
        {
            throw new InvalidOperationException("The access cache circuit opened during the run: discard the figures.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cache?.Dispose();
        _redis?.Dispose();
        await _fixture.DisposeAsync();
    }
}

/// <summary>A store that answers every user with the same shape of access, without I/O.</summary>
internal sealed class StaticAccessResolver : IEffectiveAccessResolver
{
    private static readonly string[] Permissions =
        Enumerable.Range(1, 40).Select(number => "area" + number + ".read").ToArray();

    public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(
            userId,
            tenantId,
            "user@example.test",
            "Benchmark User",
            "benchmark",
            ["profile-user"],
            [new AccessProfileReference("profile-user", "User", true)],
            ["User"],
            Permissions));
}
