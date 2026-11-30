using Lari.AI.Core.Shared.Concurrency;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Claims;

/// <summary>
/// Redis-backed <see cref="IClaimReplayStore"/>: shared one-time nonce registration
/// across replicas and restarts. Registration is a single atomic
/// <c>SET lari:claim-replay:{scope}:{nonce} 1 PX {ttl} NX</c>, so of any number of
/// concurrent presentations of the same pair exactly one succeeds, and the key
/// removes itself when the retention instant passes. Connection errors propagate to
/// the caller, which rejects the claim (fail closed).
/// </summary>
public sealed class RedisClaimReplayStore : IClaimReplayStore
{
    private const string KeyPrefix = "lari:claim-replay:";

    private readonly IConnectionMultiplexer _redis;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection.</param>
    /// <param name="timeProvider">Time source for the retention window; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public RedisClaimReplayStore(IConnectionMultiplexer redis, TimeProvider? timeProvider = null)
    {
        _redis = redis;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    /// <remarks>One atomic <c>SET ... NX</c> with a TTL of at least 1 millisecond; the scope and nonce are URI-escaped in the key. Redis failures propagate, which makes the caller fail closed. Throws <see cref="ArgumentException"/> when scope or nonce is blank.</remarks>
    public async ValueTask<bool> TryRegisterAsync(
        string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        cancellationToken.ThrowIfCancellationRequested();

        var ttl = expiresAt - _timeProvider.GetUtcNow();
        if (ttl < TimeSpan.FromMilliseconds(1))
        {
            ttl = TimeSpan.FromMilliseconds(1);
        }

        // Escaped so a scope or nonce containing ':' can never collide with another pair.
        var key = $"{KeyPrefix}{Uri.EscapeDataString(scope)}:{Uri.EscapeDataString(nonce)}";

        var db = _redis.GetDatabase();
        return await db.StringSetAsync(key, "1", ttl, When.NotExists).WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
