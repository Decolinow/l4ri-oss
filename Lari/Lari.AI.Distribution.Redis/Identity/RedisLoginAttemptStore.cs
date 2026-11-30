using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using StackExchange.Redis;
using System.Text.Json;

namespace Lari.AI.Distribution.Redis.Identity;

/// <summary>
/// The failed-login counter on Redis. An entry lives <c>entryLifetime</c> (one hour by default) after its last write, or
/// until the lockout it carries ends when that is later; the key carries the matching TTL so Redis removes it by itself,
/// and the logical expiry is also kept in the value so the entry lifetime can be tested with a manual clock.
/// </summary>
public sealed class RedisLoginAttemptStore : ILoginAttemptStore
{
    /// <summary>The default entry lifetime of an idle counter.</summary>
    public static readonly TimeSpan DefaultEntryLifetime = TimeSpan.FromHours(1);

    private readonly IConnectionMultiplexer _redis;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _entryLifetime;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection.</param>
    /// <param name="clock">Time source for the logical expiry; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    /// <param name="entryLifetime">Lifetime of an entry after its last write; <see cref="DefaultEntryLifetime"/> when <see langword="null"/>.</param>
    public RedisLoginAttemptStore(IConnectionMultiplexer redis, TimeProvider? clock = null, TimeSpan? entryLifetime = null)
    {
        _redis = redis;
        _clock = clock ?? TimeProvider.System;
        _entryLifetime = entryLifetime ?? DefaultEntryLifetime;
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see langword="null"/> for a missing key or an entry past its logical expiry.</remarks>
    public async ValueTask<LoginAttemptState?> GetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = await _redis.GetDatabase().StringGetAsync(AttemptKey(key));
        if (value.IsNullOrEmpty)
        {
            return null;
        }

        var entry = JsonSerializer.Deserialize<Entry>(value.ToString());
        return entry is null || entry.ExpiresAt <= _clock.GetUtcNow()
            ? null
            : new LoginAttemptState(entry.FailureCount, entry.LockedUntil);
    }

    /// <inheritdoc/>
    /// <remarks>Stores the entry as JSON under <c>lari:auth:login-attempts:{key}</c> (escaped) with a TTL equal to its lifetime (or the end of the lockout when later), at least 1 millisecond.</remarks>
    public async ValueTask SetAsync(
        string key,
        LoginAttemptState state,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        var expiresAt = now.Add(_entryLifetime);
        if (state.LockedUntil is { } lockedUntil && lockedUntil > expiresAt)
        {
            expiresAt = lockedUntil;
        }

        // The TTL follows the real clock of Redis; it is only a cleanup, the logical expiry decides what a read returns.
        var ttl = expiresAt - now;
        await _redis.GetDatabase().StringSetAsync(
            AttemptKey(key),
            JsonSerializer.Serialize(new Entry(state.FailureCount, state.LockedUntil, expiresAt)),
            ttl <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : ttl);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the key.</remarks>
    public async ValueTask ResetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _redis.GetDatabase().KeyDeleteAsync(AttemptKey(key));
    }

    private static string AttemptKey(string key)
        => $"lari:auth:login-attempts:{Uri.EscapeDataString(key)}";

    private sealed record Entry(int FailureCount, DateTimeOffset? LockedUntil, DateTimeOffset ExpiresAt);
}
