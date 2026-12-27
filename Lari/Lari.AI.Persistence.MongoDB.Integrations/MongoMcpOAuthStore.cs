using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// MongoDB <see cref="IMcpOAuthStore"/> over <c>mcp_oauth_connections</c> and <c>mcp_oauth_attempts</c>. A connection is unique per
/// tenant, server and subject; an attempt is unique per tenant and state hash and is consumed by one atomic
/// <c>FindOneAndDelete</c>, so a callback works once even when two replicas receive it. No document holds a token.
/// </summary>
public sealed class MongoMcpOAuthStore : IMcpOAuthStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<McpOAuthConnection> _connections;
    private readonly IMongoCollection<McpOAuthAttempt> _attempts;
    private readonly IMongoCollection<McpOAuthRegistrationClaim> _registrations;

    /// <summary>Binds the <c>mcp_oauth_connections</c> and <c>mcp_oauth_attempts</c> collections of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the MCP OAuth collections.</param>
    public MongoMcpOAuthStore(IMongoDatabase database)
    {
        _connections = database.GetCollection<McpOAuthConnection>("mcp_oauth_connections");
        _attempts = database.GetCollection<McpOAuthAttempt>("mcp_oauth_attempts");
        _registrations = database.GetCollection<McpOAuthRegistrationClaim>("mcp_oauth_registrations");
    }

    /// <summary>
    /// Creates the unique <c>(TenantId, ServerId, Subject)</c> index on connections, and on attempts the unique
    /// <c>(TenantId, StateHash)</c> index plus a <c>(TenantId, ServerId)</c> index.
    /// </summary>
    /// <param name="cancellationToken">Cancels the index calls.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _connections.Indexes.CreateOneAsync(
            new CreateIndexModel<McpOAuthConnection>(
                Builders<McpOAuthConnection>.IndexKeys
                    .Ascending(connection => connection.TenantId)
                    .Ascending(connection => connection.ServerId)
                    .Ascending(connection => connection.Subject),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
        await _attempts.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<McpOAuthAttempt>(
                    Builders<McpOAuthAttempt>.IndexKeys
                        .Ascending(attempt => attempt.TenantId)
                        .Ascending(attempt => attempt.StateHash),
                    new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<McpOAuthAttempt>(
                    Builders<McpOAuthAttempt>.IndexKeys
                        .Ascending(attempt => attempt.TenantId)
                        .Ascending(attempt => attempt.ServerId))
            ],
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<McpOAuthConnection?> GetConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default)
        => await _connections.Find(connection =>
                connection.TenantId == tenantId && connection.ServerId == serverId && connection.Subject == subject)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Connections are returned sorted by server id.</remarks>
    public async ValueTask<IReadOnlyList<McpOAuthConnection>> ListConnectionsAsync(string tenantId, CancellationToken cancellationToken = default)
        => await _connections.Find(connection => connection.TenantId == tenantId)
            .SortBy(connection => connection.ServerId)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <c>null</c>.</exception>
    public async ValueTask UpsertConnectionAsync(McpOAuthConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await _connections.ReplaceOneAsync(
            current => current.TenantId == connection.TenantId && current.ServerId == connection.ServerId && current.Subject == connection.Subject,
            connection,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default)
        => (await _connections.DeleteOneAsync(
            connection => connection.TenantId == tenantId && connection.ServerId == serverId && connection.Subject == subject,
            cancellationToken)).DeletedCount > 0;

    /// <inheritdoc />
    /// <remarks>The pending attempts are deleted first, then the connections, in two separate non-transactional calls.</remarks>
    public async ValueTask<int> DeleteForServerAsync(string tenantId, Guid serverId, CancellationToken cancellationToken = default)
    {
        await _attempts.DeleteManyAsync(attempt => attempt.TenantId == tenantId && attempt.ServerId == serverId, cancellationToken);
        var result = await _connections.DeleteManyAsync(
            connection => connection.TenantId == tenantId && connection.ServerId == serverId, cancellationToken);
        return (int)result.DeletedCount;
    }

    /// <inheritdoc />
    /// <remarks>Deletes the earlier attempts of the same tenant and server of the same subject, then upserts the new one by tenant and state hash; the two calls are not transactional.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="attempt"/> is <c>null</c>.</exception>
    public async ValueTask SaveAttemptAsync(McpOAuthAttempt attempt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        await _attempts.DeleteManyAsync(
            current => current.TenantId == attempt.TenantId && current.ServerId == attempt.ServerId && current.Subject == attempt.Subject,
            cancellationToken);
        await _attempts.ReplaceOneAsync(
            current => current.TenantId == attempt.TenantId && current.StateHash == attempt.StateHash,
            attempt,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A single atomic <c>FindOneAndDelete</c>.</remarks>
    public async ValueTask<McpOAuthAttempt?> TakeAttemptAsync(string tenantId, string stateHash, CancellationToken cancellationToken = default)
        => await _attempts.FindOneAndDeleteAsync(
            attempt => attempt.TenantId == tenantId && attempt.StateHash == stateHash,
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    /// <remarks>A conditional upsert on the document of the server: while its spacing has not passed the upsert collides with the existing <c>_id</c>, which means "not claimed".</remarks>
    public async ValueTask<bool> TryClaimRegistrationAsync(
        string tenantId, Guid serverId, DateTimeOffset now, TimeSpan spacing, CancellationToken cancellationToken = default)
    {
        var id = $"{serverId:N}:{tenantId}";
        var nowUtc = now.UtcDateTime;
        try
        {
            await _registrations.UpdateOneAsync(
                claim => claim.Id == id && claim.UntilUtc <= nowUtc,
                Builders<McpOAuthRegistrationClaim>.Update.Set(claim => claim.UntilUtc, (now + spacing).UtcDateTime),
                new UpdateOptions { IsUpsert = true },
                cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteExpiredAttemptsAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var nowUtc = now.UtcDateTime;
        await _registrations.DeleteManyAsync(claim => claim.UntilUtc <= nowUtc, cancellationToken);
        var result = await _attempts.DeleteManyAsync(attempt => attempt.ExpiresAt <= now, cancellationToken);
        return (int)result.DeletedCount;
    }
}

internal sealed class McpOAuthRegistrationClaim
{
    public required string Id { get; init; }

    public required DateTime UntilUtc { get; init; }
}
