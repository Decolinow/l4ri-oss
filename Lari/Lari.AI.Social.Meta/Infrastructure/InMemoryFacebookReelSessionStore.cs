using System.Collections.Concurrent;
using Lari.AI.Social.Meta.Ports;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Process-local <see cref="IFacebookReelSessionStore"/>. Replace it with a shared store when more than one replica
/// publishes, or a retry that lands on another replica opens a second upload session.
/// </summary>
public sealed class InMemoryFacebookReelSessionStore(TimeProvider? timeProvider = null) : IFacebookReelSessionStore
{
    private readonly object _reserveLock = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Tenant, string Key), (FacebookReelSession Session, DateTimeOffset ExpiresAt)> _entries = new();

    /// <inheritdoc/>
    /// <remarks>An expired entry is removed and reported as absent.</remarks>
    public ValueTask<FacebookReelSession?> GetAsync(
        string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue((tenantId, idempotencyKey), out var entry))
        {
            return ValueTask.FromResult<FacebookReelSession?>(null);
        }

        if (entry.ExpiresAt <= _time.GetUtcNow())
        {
            _entries.TryRemove(
                new KeyValuePair<(string, string), (FacebookReelSession, DateTimeOffset)>((tenantId, idempotencyKey), entry));
            return ValueTask.FromResult<FacebookReelSession?>(null);
        }

        return ValueTask.FromResult<FacebookReelSession?>(entry.Session);
    }

    /// <inheritdoc/>
    /// <remarks>Atomic within the process: reservations, <see cref="SetAsync"/> and <see cref="RemoveAsync"/> share one lock; an expired entry counts as free.</remarks>
    public ValueTask<FacebookReelReservation> TryReserveAsync(
        string tenantId,
        string idempotencyKey,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        var key = (tenantId, idempotencyKey);
        lock (_reserveLock)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAt > _time.GetUtcNow())
            {
                return ValueTask.FromResult(new FacebookReelReservation(false, entry.Session));
            }

            _entries[key] = (FacebookReelSession.Reservation, expiresAt);
            return ValueTask.FromResult(new FacebookReelReservation(true, FacebookReelSession.Reservation));
        }
    }

    /// <inheritdoc/>
    public ValueTask SetAsync(
        string tenantId,
        string idempotencyKey,
        FacebookReelSession session,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        lock (_reserveLock)
        {
            _entries[(tenantId, idempotencyKey)] = (session, expiresAt);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RemoveAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        lock (_reserveLock)
        {
            _entries.TryRemove((tenantId, idempotencyKey), out _);
        }

        return ValueTask.CompletedTask;
    }
}
