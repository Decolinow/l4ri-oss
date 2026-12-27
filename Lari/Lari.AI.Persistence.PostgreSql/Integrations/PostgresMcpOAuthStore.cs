using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Integrations;

/// <summary>
/// PostgreSQL <see cref="IMcpOAuthStore"/> over <c>lari_mcp_oauth_connections</c> and <c>lari_mcp_oauth_attempts</c> (JSONB
/// documents under the lookup columns). An attempt is consumed by one <c>DELETE ... RETURNING</c>, so a callback works once even
/// when two replicas receive it at the same moment. No row holds a token.
/// </summary>
public sealed class PostgresMcpOAuthStore : PostgresStoreBase, IMcpOAuthStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_mcp_oauth_connections (
            tenant_id TEXT NOT NULL,
            server_id UUID NOT NULL,
            subject TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, server_id, subject)
        );
        CREATE TABLE IF NOT EXISTS lari_mcp_oauth_attempts (
            tenant_id TEXT NOT NULL,
            state_hash TEXT NOT NULL,
            server_id UUID NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, state_hash)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_mcp_oauth_attempts_server ON lari_mcp_oauth_attempts (tenant_id, server_id);
        CREATE INDEX IF NOT EXISTS ix_lari_mcp_oauth_attempts_expires ON lari_mcp_oauth_attempts (expires_at);
        CREATE TABLE IF NOT EXISTS lari_mcp_oauth_registrations (
            tenant_id TEXT NOT NULL,
            server_id UUID NOT NULL,
            until_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, server_id)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_mcp_oauth_connections</c> and <c>lari_mcp_oauth_attempts</c> tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMcpOAuthStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public async ValueTask<McpOAuthConnection?> GetConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_mcp_oauth_connections WHERE tenant_id = @tenant AND server_id = @server AND subject = @subject",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("subject", subject);
        return await command.ExecuteScalarAsync(cancellationToken) is string json ? Deserialize<McpOAuthConnection>(json) : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by server id.</remarks>
    public async ValueTask<IReadOnlyList<McpOAuthConnection>> ListConnectionsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_mcp_oauth_connections WHERE tenant_id = @tenant ORDER BY server_id", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        var result = new List<McpOAuthConnection>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Deserialize<McpOAuthConnection>(reader.GetString(0)));
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, server_id, subject)</c>.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <c>null</c>.</exception>
    public async ValueTask UpsertConnectionAsync(McpOAuthConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var database = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_mcp_oauth_connections (tenant_id, server_id, subject, data)
            VALUES (@tenant, @server, @subject, @data)
            ON CONFLICT (tenant_id, server_id, subject) DO UPDATE SET data = EXCLUDED.data
            """,
            database);
        command.Parameters.AddWithValue("tenant", connection.TenantId);
        command.Parameters.AddWithValue("server", connection.ServerId);
        command.Parameters.AddWithValue("subject", connection.Subject);
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(connection)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_mcp_oauth_connections WHERE tenant_id = @tenant AND server_id = @server AND subject = @subject", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("subject", subject);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    /// <remarks>One transaction: the pending attempts of the server are deleted first, then its connections.</remarks>
    public async ValueTask<int> DeleteForServerAsync(string tenantId, Guid serverId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var attempts = new NpgsqlCommand(
            "DELETE FROM lari_mcp_oauth_attempts WHERE tenant_id = @tenant AND server_id = @server", connection, transaction))
        {
            attempts.Parameters.AddWithValue("tenant", tenantId);
            attempts.Parameters.AddWithValue("server", serverId);
            await attempts.ExecuteNonQueryAsync(cancellationToken);
        }

        int removed;
        await using (var connections = new NpgsqlCommand(
            "DELETE FROM lari_mcp_oauth_connections WHERE tenant_id = @tenant AND server_id = @server", connection, transaction))
        {
            connections.Parameters.AddWithValue("tenant", tenantId);
            connections.Parameters.AddWithValue("server", serverId);
            removed = await connections.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    /// <inheritdoc />
    /// <remarks>One transaction: deletes the earlier attempts of the same tenant and server of the same subject, then upserts the attempt by tenant and state hash.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="attempt"/> is <c>null</c>.</exception>
    public async ValueTask SaveAttemptAsync(McpOAuthAttempt attempt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var clear = new NpgsqlCommand(
            "DELETE FROM lari_mcp_oauth_attempts WHERE tenant_id = @tenant AND server_id = @server AND COALESCE(data->>'Subject', '') = @subject",
            connection, transaction))
        {
            clear.Parameters.AddWithValue("tenant", attempt.TenantId);
            clear.Parameters.AddWithValue("server", attempt.ServerId);
            clear.Parameters.AddWithValue("subject", attempt.Subject ?? string.Empty);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO lari_mcp_oauth_attempts (tenant_id, state_hash, server_id, expires_at, data)
            VALUES (@tenant, @hash, @server, @expires, @data)
            ON CONFLICT (tenant_id, state_hash) DO UPDATE
            SET server_id = EXCLUDED.server_id, expires_at = EXCLUDED.expires_at, data = EXCLUDED.data
            """,
            connection, transaction))
        {
            insert.Parameters.AddWithValue("tenant", attempt.TenantId);
            insert.Parameters.AddWithValue("hash", attempt.StateHash);
            insert.Parameters.AddWithValue("server", attempt.ServerId);
            insert.Parameters.Add(PostgresSql.Timestamp("expires", attempt.ExpiresAt));
            insert.Parameters.Add(PostgresSql.Jsonb("data", Serialize(attempt)));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A single <c>DELETE ... RETURNING</c>; an expired attempt is returned as well, so the caller can report the expiry.</remarks>
    public async ValueTask<McpOAuthAttempt?> TakeAttemptAsync(string tenantId, string stateHash, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_mcp_oauth_attempts WHERE tenant_id = @tenant AND state_hash = @hash RETURNING data", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("hash", stateHash);
        return await command.ExecuteScalarAsync(cancellationToken) is string json ? Deserialize<McpOAuthAttempt>(json) : null;
    }

    /// <inheritdoc />
    /// <remarks>One conditional upsert: a row whose spacing has not passed makes the statement return no row.</remarks>
    public async ValueTask<bool> TryClaimRegistrationAsync(
        string tenantId, Guid serverId, DateTimeOffset now, TimeSpan spacing, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_mcp_oauth_registrations (tenant_id, server_id, until_at) VALUES (@tenant, @server, @until)
            ON CONFLICT (tenant_id, server_id) DO UPDATE SET until_at = EXCLUDED.until_at
            WHERE lari_mcp_oauth_registrations.until_at <= @now
            RETURNING 1
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.Add(PostgresSql.Timestamp("until", now + spacing));
        command.Parameters.Add(PostgresSql.Timestamp("now", now));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc />
    /// <remarks>Deletes attempts whose expiry is not after <paramref name="now"/> in every tenant.</remarks>
    public async ValueTask<int> DeleteExpiredAttemptsAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using (var claims = new NpgsqlCommand("DELETE FROM lari_mcp_oauth_registrations WHERE until_at <= @now", connection))
        {
            claims.Parameters.Add(PostgresSql.Timestamp("now", now));
            await claims.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand("DELETE FROM lari_mcp_oauth_attempts WHERE expires_at <= @now", connection);
        command.Parameters.Add(PostgresSql.Timestamp("now", now));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
