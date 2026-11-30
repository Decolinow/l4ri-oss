using System.Collections.Concurrent;
using Lari.AI.Social.Meta.Ports;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Process-local <see cref="IInstagramContainerStore"/>. Replace it with a shared store when more than one replica
/// publishes, or a retry that lands on another replica creates a second container.
/// </summary>
public sealed class InMemoryInstagramContainerStore(TimeProvider? timeProvider = null) : IInstagramContainerStore
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Tenant, string Key), (string ContainerId, DateTimeOffset ExpiresAt)> _entries = new();

    /// <inheritdoc/>
    /// <remarks>An expired entry is removed and reported as absent.</remarks>
    public ValueTask<string?> GetAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue((tenantId, idempotencyKey), out var entry))
        {
            return ValueTask.FromResult<string?>(null);
        }

        if (entry.ExpiresAt <= _time.GetUtcNow())
        {
            _entries.TryRemove(new KeyValuePair<(string, string), (string, DateTimeOffset)>((tenantId, idempotencyKey), entry));
            return ValueTask.FromResult<string?>(null);
        }

        return ValueTask.FromResult<string?>(entry.ContainerId);
    }

    /// <inheritdoc/>
    public ValueTask SetAsync(
        string tenantId, string idempotencyKey, string containerId, DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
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
