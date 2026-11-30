using Lari.AI.Core.Shared.Concurrency;

namespace Lari.Samples.Common;

/// <summary>
/// A functional, process-local <see cref="IDistributedLockService"/> with lease expiry, for offline runs that
/// simulate two nodes inside one process. Unlike the library's no-op lock it really refuses a second owner until the
/// lease is released or expires. Time comes from a <see cref="TimeProvider"/>, so pass a
/// <see cref="ManualTimeProvider"/> to expire a lease on demand. Every acquisition of a resource gets a fencing token one
/// higher than the previous acquisition of that resource (<see cref="IDistributedLockHandle.FencingToken"/>), kept after the
/// lease ends. Not a production lock: it does not cross processes.
/// </summary>
public sealed class InMemoryDistributedLockService : IDistributedLockService
{
    private static readonly TimeSpan DefaultExpiry = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _epochs = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private int _ownerCounter;

    /// <summary>Creates the lock service on <paramref name="clock"/> (default the system clock).</summary>
    public InMemoryDistributedLockService(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Returns the owner token currently holding <paramref name="resourceKey"/>, or null when it is free or expired.</summary>
    public string? CurrentOwner(string resourceKey)
    {
        lock (_gate)
        {
            return _leases.TryGetValue(resourceKey, out var lease) && lease.ExpiresAt > _clock.GetUtcNow()
                ? lease.Owner
                : null;
        }
    }

    /// <inheritdoc />
    public Task<IDistributedLockHandle?> AcquireLockAsync(
        string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        cancellationToken.ThrowIfCancellationRequested();
        var lifetime = expiry ?? DefaultExpiry;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_leases.TryGetValue(resourceKey, out var existing) && existing.ExpiresAt > now)
            {
                return Task.FromResult<IDistributedLockHandle?>(null);
            }

            var owner = $"owner-{++_ownerCounter:D4}";
            var epoch = (_epochs.TryGetValue(resourceKey, out var previous) ? previous : 0) + 1;
            _epochs[resourceKey] = epoch;
            _leases[resourceKey] = new Lease(owner, now + lifetime);
            return Task.FromResult<IDistributedLockHandle?>(new Handle(this, resourceKey, owner, lifetime, epoch));
        }
    }

    private bool Renew(string resourceKey, string owner, TimeSpan lifetime)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (!_leases.TryGetValue(resourceKey, out var lease) || lease.Owner != owner || lease.ExpiresAt <= now)
            {
                return false;
            }

            _leases[resourceKey] = lease with { ExpiresAt = now + lifetime };
            return true;
        }
    }

    private void Release(string resourceKey, string owner)
    {
        lock (_gate)
        {
            if (_leases.TryGetValue(resourceKey, out var lease) && lease.Owner == owner)
            {
                _leases.Remove(resourceKey);
            }
        }
    }

    private sealed record Lease(string Owner, DateTimeOffset ExpiresAt);

    private sealed class Handle(InMemoryDistributedLockService owner, string resourceKey, string ownerToken, TimeSpan expiry, long fencingToken)
        : IDistributedLockHandle
    {
        public long FencingToken { get; } = fencingToken;

        public string ResourceKey { get; } = resourceKey;

        public string OwnerToken { get; } = ownerToken;

        public TimeSpan Expiry { get; } = expiry;

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(owner.Renew(ResourceKey, OwnerToken, Expiry));

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            owner.Release(ResourceKey, OwnerToken);
            return Task.CompletedTask;
        }

        public void Dispose() => owner.Release(ResourceKey, OwnerToken);

        public ValueTask DisposeAsync()
        {
            owner.Release(ResourceKey, OwnerToken);
            return ValueTask.CompletedTask;
        }
    }
}
