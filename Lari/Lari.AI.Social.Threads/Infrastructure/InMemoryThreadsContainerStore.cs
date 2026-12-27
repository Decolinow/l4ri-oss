using System.Collections.Concurrent;
using Lari.AI.Social.Threads.Ports;

namespace Lari.AI.Social.Threads.Infrastructure;

/// <summary>Process-local <see cref="IThreadsContainerStore"/>. Replace it with a shared store when more than one replica publishes.</summary>
public sealed class InMemoryThreadsContainerStore(TimeProvider? timeProvider = null) : IThreadsContainerStore
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Tenant, string Key), (string Id, DateTimeOffset ExpiresAt)> _entries = new();

    /// <inheritdoc/>
    public ValueTask<string?> GetAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(
            _entries.TryGetValue((tenantId, idempotencyKey), out var entry) && entry.ExpiresAt > _time.GetUtcNow() ? entry.Id : null);

    /// <inheritdoc/>
    public ValueTask SetAsync(string tenantId, string idempotencyKey, string containerId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        _entries[(tenantId, idempotencyKey)] = (containerId, expiresAt);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RemoveAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        _entries.TryRemove((tenantId, idempotencyKey), out _);
        return ValueTask.CompletedTask;
    }
}
