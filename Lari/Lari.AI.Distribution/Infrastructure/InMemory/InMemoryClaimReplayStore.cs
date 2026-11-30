using System.Collections.Concurrent;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.AI.Distribution.Infrastructure.InMemory;

/// <summary>
/// Process-local <see cref="IClaimReplayStore"/> (the default). It cannot fail,
/// but a second replica or a restarted process starts empty, so it only
/// protects against replay within one process lifetime. Use a shared store
/// (for example Redis) when claims must be one-time across replicas.
/// </summary>
public sealed class InMemoryClaimReplayStore(TimeProvider? timeProvider = null) : IClaimReplayStore
{
    private readonly ConcurrentDictionary<(string Scope, string Nonce), DateTimeOffset> _seen = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc/>
    /// <remarks>Drops entries whose retention has passed, then records the (scope, nonce) pair; returns <see langword="false"/> when the pair is already recorded. Never throws for store reasons; throws <see cref="ArgumentException"/> when scope or nonce is blank.</remarks>
    public ValueTask<bool> TryRegisterAsync(
        string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);

        var now = _timeProvider.GetUtcNow();
        foreach (var (key, retainUntil) in _seen)
        {
            if (retainUntil <= now)
            {
                _seen.TryRemove(key, out _);
            }
        }

        return ValueTask.FromResult(_seen.TryAdd((scope, nonce), expiresAt));
    }
}
