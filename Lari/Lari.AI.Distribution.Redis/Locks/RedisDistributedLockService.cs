using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Locks;

/// <summary>
/// Redis-backed exclusive lease. Acquisition uses <c>SET key value NX PX ttl</c>
/// so only one caller can ever create the key; renewal and release use Lua
/// scripts that first compare the stored value against the owner token, so a
/// handle can never renew or delete a lease it no longer owns (e.g. after it
/// expired and another node acquired it).
/// <para>
/// Acquisition also issues the fencing token (<see cref="IDistributedLockHandle.FencingToken"/>): in the same Lua script
/// that creates the lease, the counter key (<c>lari:lock:epoch:{resourceKey}</c>) yields a number higher than that of every
/// earlier acquisition of the resource. A counter that is missing (it expired, or Redis restarted without persistence) is
/// seeded from the Redis clock in microseconds (<c>TIME</c>, about 1.7e15, below 2^53), otherwise it is incremented; either way
/// it gets a TTL (<see cref="RedisEventBusOptions.FenceRetention"/>). A counter that lapsed therefore restarts above every earlier
/// token (earlier tokens are small increments or older time seeds), so a store that already holds a token never refuses a later
/// holder as stale, and the keys of runs that are long finished disappear by themselves.
/// </para>
/// </summary>
public sealed class RedisDistributedLockService : IDistributedLockService
{
    private const string KeyPrefix = "lari:lock:";

    private const string EpochKeyPrefix = "lari:lock:epoch:";

    // KEYS[1] lease key, KEYS[2] epoch counter; ARGV[1] owner token, ARGV[2] ttl in ms, ARGV[3] epoch ttl in seconds. Returns the
    // new epoch, or 0 when the lease is held. One script, so the lease and its token are created together or not at all.
    internal const string AcquireScript = """
        if redis.call('set', KEYS[1], ARGV[1], 'NX', 'PX', ARGV[2]) then
            local epoch
            if redis.call('exists', KEYS[2]) == 1 then
                epoch = redis.call('incr', KEYS[2])
            else
                local t = redis.call('time')
                epoch = tonumber(t[1]) * 1000000 + tonumber(t[2])
                redis.call('set', KEYS[2], string.format('%.0f', epoch))
            end
            redis.call('expire', KEYS[2], ARGV[3])
            return epoch
        end
        return 0
        """;

    private const string RenewScript = """
        if redis.call('get', KEYS[1]) == ARGV[1] then
            return redis.call('pexpire', KEYS[1], ARGV[2])
        end
        return 0
        """;

    private const string ReleaseScript = """
        if redis.call('get', KEYS[1]) == ARGV[1] then
            return redis.call('del', KEYS[1])
        end
        return 0
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly long _epochTtlSeconds;

    /// <summary>Creates the lock service.</summary>
    /// <param name="redis">The Redis connection the leases are taken on.</param>
    /// <param name="options">Supplies <see cref="RedisEventBusOptions.FenceRetention"/>, the lifetime of the fencing counter key; the defaults when <see langword="null"/>.</param>
    public RedisDistributedLockService(IConnectionMultiplexer redis, IOptions<RedisEventBusOptions>? options = null)
    {
        _redis = redis;
        _epochTtlSeconds = (long)(options?.Value.FenceRetention ?? new RedisEventBusOptions().FenceRetention).TotalSeconds;
    }

    /// <inheritdoc/>
    /// <remarks>One atomic script creates the lease (<c>lari:lock:{resourceKey}</c>, <c>SET NX PX</c>) and draws the fencing token; the default lease is 5 minutes. Returns <see langword="null"/> when the lease is held by someone else. A <see cref="RedisException"/> is counted and rethrown, so a lock fails closed.</remarks>
    public async Task<IDistributedLockHandle?> AcquireLockAsync(
        string resourceKey,
        TimeSpan? expiry = null,
        CancellationToken cancellationToken = default)
    {
        var ttl = expiry ?? TimeSpan.FromMinutes(5);
        var key = $"{KeyPrefix}{resourceKey}";
        var ownerToken = Guid.NewGuid().ToString("N");

        var db = _redis.GetDatabase();
        long epoch;
        try
        {
            epoch = (long)await db.ScriptEvaluateAsync(
                AcquireScript,
                [(RedisKey)key, (RedisKey)$"{EpochKeyPrefix}{resourceKey}"],
                [(RedisValue)ownerToken, (RedisValue)(long)ttl.TotalMilliseconds, (RedisValue)_epochTtlSeconds]);
        }
        catch (RedisException)
        {
            // A lock fails closed: the caller sees the exception and does not proceed as the holder.
            RedisDiagnostics.LockFailures.Add(1);
            throw;
        }

        if (epoch == 0)
        {
            return null;
        }

        return new RedisLockHandle(db, resourceKey, key, ownerToken, ttl, epoch);
    }

    private sealed class RedisLockHandle : IDistributedLockHandle
    {
        private readonly IDatabase _db;
        private readonly string _key;
        private int _released;

        public RedisLockHandle(IDatabase db, string resourceKey, string key, string ownerToken, TimeSpan expiry, long fencingToken)
        {
            FencingToken = fencingToken;
            _db = db;
            _key = key;
            ResourceKey = resourceKey;
            OwnerToken = ownerToken;
            Expiry = expiry;
        }

        public string ResourceKey { get; }
        public string OwnerToken { get; }
        public TimeSpan Expiry { get; }
        public long FencingToken { get; }

        public async Task<bool> RenewAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _released) == 1)
            {
                return false;
            }

            var result = await _db.ScriptEvaluateAsync(
                RenewScript,
                [(RedisKey)_key],
                [(RedisValue)OwnerToken, (RedisValue)(long)Expiry.TotalMilliseconds]);
            return (long)result == 1;
        }

        public async Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _released, 1) == 1)
            {
                return;
            }

            await _db.ScriptEvaluateAsync(
                ReleaseScript,
                [(RedisKey)_key],
                [(RedisValue)OwnerToken]);
        }

        public void Dispose() => ReleaseAsync().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync() => await ReleaseAsync();
    }
}
