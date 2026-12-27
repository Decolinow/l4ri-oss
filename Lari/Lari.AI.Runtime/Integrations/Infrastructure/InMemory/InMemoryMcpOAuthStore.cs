using Lari.AI.Core.Integrations.OAuth;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Integrations.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IMcpOAuthStore"/>. Single-node only: a callback that lands on another replica cannot find the attempt,
/// so a host that runs several replicas must register a durable store (MongoDB or PostgreSQL).
/// </summary>
public sealed class InMemoryMcpOAuthStore : IMcpOAuthStore
{
    private readonly ConcurrentDictionary<(string Tenant, Guid Server, string Subject), McpOAuthConnection> _connections = [];
    private readonly ConcurrentDictionary<(string Tenant, string StateHash), McpOAuthAttempt> _attempts = [];

    private readonly Dictionary<(string Tenant, Guid Server), DateTimeOffset> _registrations = [];

    /// <inheritdoc />
    public ValueTask<bool> TryClaimRegistrationAsync(
        string tenantId, Guid serverId, DateTimeOffset now, TimeSpan spacing, CancellationToken cancellationToken = default)
    {
        lock (_registrations)
        {
            if (_registrations.TryGetValue((tenantId, serverId), out var until) && until > now)
            {
                return ValueTask.FromResult(false);
            }

            _registrations[(tenantId, serverId)] = now + spacing;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<McpOAuthConnection?> GetConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_connections.TryGetValue((tenantId, serverId, subject), out var connection) ? connection : null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<McpOAuthConnection>> ListConnectionsAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<McpOAuthConnection>>(
            _connections.Values.Where(connection => connection.TenantId == tenantId).OrderBy(connection => connection.ServerId).ToArray());

    /// <inheritdoc />
    public ValueTask UpsertConnectionAsync(McpOAuthConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connections[(connection.TenantId, connection.ServerId, connection.Subject)] = connection;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_connections.TryRemove((tenantId, serverId, subject), out _));

    /// <inheritdoc />
    public ValueTask<int> DeleteForServerAsync(string tenantId, Guid serverId, CancellationToken cancellationToken = default)
    {
        var removed = 0;
        foreach (var key in _connections.Keys.Where(key => key.Tenant == tenantId && key.Server == serverId).ToArray())
        {
            if (_connections.TryRemove(key, out _))
            {
                removed++;
            }
        }

        foreach (var pair in _attempts.Where(pair => pair.Key.Tenant == tenantId && pair.Value.ServerId == serverId).ToArray())
        {
            _attempts.TryRemove(pair.Key, out _);
        }

        return ValueTask.FromResult(removed);
    }

    /// <inheritdoc />
    public ValueTask SaveAttemptAsync(McpOAuthAttempt attempt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        foreach (var pair in _attempts.Where(pair => pair.Key.Tenant == attempt.TenantId && pair.Value.ServerId == attempt.ServerId
            && pair.Value.Subject == attempt.Subject).ToArray())
        {
            _attempts.TryRemove(pair.Key, out _);
        }

        _attempts[(attempt.TenantId, attempt.StateHash)] = attempt;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<McpOAuthAttempt?> TakeAttemptAsync(string tenantId, string stateHash, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_attempts.TryRemove((tenantId, stateHash), out var attempt) ? attempt : null);

    /// <inheritdoc />
    public ValueTask<int> DeleteExpiredAttemptsAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_registrations)
        {
            foreach (var key in _registrations.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            {
                _registrations.Remove(key);
            }
        }

        var removed = 0;
        foreach (var pair in _attempts.Where(pair => pair.Value.ExpiresAt <= now).ToArray())
        {
            if (_attempts.TryRemove(pair.Key, out _))
            {
                removed++;
            }
        }

        return ValueTask.FromResult(removed);
    }
}
