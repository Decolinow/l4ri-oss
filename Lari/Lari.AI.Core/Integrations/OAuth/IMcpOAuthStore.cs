namespace Lari.AI.Core.Integrations.OAuth;

/// <summary>
/// Durable state of the OAuth sign-in of remote MCP servers: one connection per tenant, server and subject, and the pending
/// authorization attempts. Every lookup is tenant-scoped. A store holds no token.
/// </summary>
public interface IMcpOAuthStore
{
    /// <summary>Returns the connection of the server for the subject, or <c>null</c>.</summary>
    ValueTask<McpOAuthConnection?> GetConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default);

    /// <summary>Lists the OAuth connections of the tenant.</summary>
    ValueTask<IReadOnlyList<McpOAuthConnection>> ListConnectionsAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a connection.</summary>
    ValueTask UpsertConnectionAsync(McpOAuthConnection connection, CancellationToken cancellationToken = default);

    /// <summary>Deletes the connection; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default);

    /// <summary>Deletes every connection and pending attempt of a server (server deleted or reconfigured). Returns the number of connections removed.</summary>
    ValueTask<int> DeleteForServerAsync(string tenantId, Guid serverId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores an attempt. An earlier attempt of the same tenant, server and <see cref="McpOAuthAttempt.Subject"/> is replaced: a
    /// second start wins, and the sign-ins of different users do not replace each other.
    /// </summary>
    ValueTask SaveAttemptAsync(McpOAuthAttempt attempt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the attempt with this state hash and deletes it in one atomic step, so a callback works once even when two
    /// replicas receive it at the same moment. <c>null</c> when there is none. The caller checks expiry and ownership; an
    /// expired attempt is returned (and removed) so the caller can say so.
    /// </summary>
    ValueTask<McpOAuthAttempt?> TakeAttemptAsync(string tenantId, string stateHash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims the right to register a client for the server: <c>true</c> when nobody claimed it in the last
    /// <paramref name="spacing"/>, and then nobody else can until <c>now + spacing</c>. It is one atomic step, so replicas that
    /// share the store share the limit. The default implementation always answers <c>true</c>: the host then limits only per process.
    /// </summary>
    ValueTask<bool> TryClaimRegistrationAsync(
        string tenantId, Guid serverId, DateTimeOffset now, TimeSpan spacing, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    /// <summary>Removes attempts that expired before <paramref name="now"/>. Returns how many.</summary>
    ValueTask<int> DeleteExpiredAttemptsAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}
