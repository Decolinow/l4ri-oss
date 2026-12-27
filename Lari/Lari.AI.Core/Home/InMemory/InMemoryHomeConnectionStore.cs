using System.Collections.Concurrent;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;

namespace Lari.AI.Core.Home.InMemory;

/// <summary><see cref="IHomeConnectionStore"/> held in memory.</summary>
public sealed class InMemoryHomeConnectionStore : IHomeConnectionStore
{
    private readonly ConcurrentDictionary<string, HomeConnection> _connections = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<HomeConnection?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_connections.GetValueOrDefault(tenantId));

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<HomeConnection>> ListAllAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<HomeConnection>>(
            [.. _connections.Values.OrderBy(value => value.TenantId, StringComparer.Ordinal)]);

    /// <inheritdoc />
    public ValueTask UpsertAsync(HomeConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connections[connection.TenantId] = connection;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SetHealthAsync(string tenantId, HomeHealth health, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(health);
        while (_connections.TryGetValue(tenantId, out var current))
        {
            var updated = current with { Status = health.Status, LastSeenAt = health.LastSeenAt ?? current.LastSeenAt };
            if (_connections.TryUpdate(tenantId, updated, current)) break;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_connections.TryRemove(tenantId, out _));
}
