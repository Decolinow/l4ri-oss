using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// Durable <see cref="IExternalSignInCodeStore"/>. A code is single use: redemption is one atomic
/// <c>DELETE ... RETURNING</c>, so concurrent redeemers cannot both win; expired rows are never returned and are purged on write.
/// </summary>
public sealed class PostgresExternalSignInCodeStore : PostgresStoreBase, IExternalSignInCodeStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_external_sign_in_codes (
            code_hash TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_external_sign_in_codes_expiry ON lari_external_sign_in_codes (expires_at);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_external_sign_in_codes</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresExternalSignInCodeStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>First deletes every expired code (by the database clock), then upserts the code by its hash.</remarks>
    public async ValueTask SetAsync(ExternalSignInCode code, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_external_sign_in_codes WHERE expires_at <= now(); "
            + "INSERT INTO lari_external_sign_in_codes (code_hash, tenant_id, user_id, expires_at) VALUES (@hash, @tenant, @user, @exp) "
            + "ON CONFLICT (code_hash) DO UPDATE SET tenant_id = EXCLUDED.tenant_id, user_id = EXCLUDED.user_id, expires_at = EXCLUDED.expires_at",
            connection);
        command.Parameters.AddWithValue("hash", code.CodeHash);
        command.Parameters.AddWithValue("tenant", code.TenantId);
        command.Parameters.AddWithValue("user", code.UserId);
        command.Parameters.AddWithValue("exp", code.ExpiresAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A single <c>DELETE ... RETURNING</c> restricted to unexpired codes (by the database clock), so a code can be redeemed once.</remarks>
    public async ValueTask<ExternalSignInCode?> RedeemAsync(string codeHash, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_external_sign_in_codes WHERE code_hash = @hash AND expires_at > now() RETURNING code_hash, tenant_id, user_id, expires_at",
            connection);
        command.Parameters.AddWithValue("hash", codeHash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new ExternalSignInCode(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
    }
}

/// <summary>Durable <see cref="IAuthenticationSessionStore"/>: only unexpired sessions are visible; expired rows are purged on write.</summary>
public sealed class PostgresAuthenticationSessionStore : PostgresStoreBase, IAuthenticationSessionStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_authentication_sessions (
            token_hash TEXT PRIMARY KEY,
            user_id TEXT NOT NULL,
            tenant_id TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL
        );
        ALTER TABLE lari_authentication_sessions ADD COLUMN IF NOT EXISTS user_agent TEXT;
        ALTER TABLE lari_authentication_sessions ADD COLUMN IF NOT EXISTS network TEXT;
        ALTER TABLE lari_authentication_sessions ADD COLUMN IF NOT EXISTS last_seen_at TIMESTAMPTZ;
        CREATE INDEX IF NOT EXISTS ix_lari_authentication_sessions_user ON lari_authentication_sessions (tenant_id, user_id);
        CREATE INDEX IF NOT EXISTS ix_lari_authentication_sessions_expiry ON lari_authentication_sessions (expires_at);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_authentication_sessions</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresAuthenticationSessionStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>First deletes every expired session (by the database clock), then upserts the session by its token hash.</remarks>
    public async ValueTask SetAsync(AuthenticationSession session, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_authentication_sessions WHERE expires_at <= now(); "
            + "INSERT INTO lari_authentication_sessions (token_hash, user_id, tenant_id, created_at, expires_at, user_agent, network, last_seen_at) "
            + "VALUES (@hash, @user, @tenant, @created, @exp, @agent, @network, @seen) "
            + "ON CONFLICT (token_hash) DO UPDATE SET user_id = EXCLUDED.user_id, tenant_id = EXCLUDED.tenant_id, "
            + "created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at, "
            + "user_agent = EXCLUDED.user_agent, network = EXCLUDED.network, last_seen_at = EXCLUDED.last_seen_at",
            connection);
        command.Parameters.AddWithValue("hash", session.TokenHash);
        command.Parameters.AddWithValue("user", session.UserId);
        command.Parameters.AddWithValue("tenant", session.TenantId);
        command.Parameters.AddWithValue("created", session.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("exp", session.ExpiresAt.UtcDateTime);
        command.Parameters.AddWithValue("agent", (object?)session.UserAgent ?? DBNull.Value);
        command.Parameters.AddWithValue("network", (object?)session.Network ?? DBNull.Value);
        command.Parameters.AddWithValue("seen", (object?)session.LastSeenAt?.UtcDateTime ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Returns only a session that has not expired according to the database clock.</remarks>
    public async ValueTask<AuthenticationSession?> GetAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            SelectSessionSql + " WHERE token_hash = @hash AND expires_at > now()",
            connection);
        command.Parameters.AddWithValue("hash", tokenHash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSession(reader) : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AuthenticationSession>?> ListForUserTenantAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            SelectSessionSql + " WHERE user_id = @user AND tenant_id = @tenant AND expires_at > now()", connection);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sessions = new List<AuthenticationSession>();
        while (await reader.ReadAsync(cancellationToken)) sessions.Add(ReadSession(reader));
        return sessions;
    }

    /// <inheritdoc />
    public async ValueTask DescribeAsync(string tokenHash, string? userAgent, string? network, DateTimeOffset seenAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_authentication_sessions SET user_agent = @agent, network = @network, last_seen_at = @seen WHERE token_hash = @hash", connection);
        command.Parameters.AddWithValue("hash", tokenHash);
        command.Parameters.AddWithValue("agent", (object?)userAgent ?? DBNull.Value);
        command.Parameters.AddWithValue("network", (object?)network ?? DBNull.Value);
        command.Parameters.AddWithValue("seen", seenAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string SelectSessionSql =
        "SELECT token_hash, user_id, tenant_id, created_at, expires_at, user_agent, network, last_seen_at FROM lari_authentication_sessions";

    private static AuthenticationSession ReadSession(NpgsqlDataReader reader)
        => new(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)))
        {
            UserAgent = reader.IsDBNull(5) ? null : reader.GetString(5),
            Network = reader.IsDBNull(6) ? null : reader.GetString(6),
            LastSeenAt = reader.IsDBNull(7) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc))
        };

    /// <inheritdoc />
    public async ValueTask TouchAsync(string tokenHash, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_authentication_sessions SET expires_at = @exp WHERE token_hash = @hash AND expires_at > now()", connection);
        command.Parameters.AddWithValue("hash", tokenHash);
        command.Parameters.AddWithValue("exp", expiresAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask RevokeAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_authentication_sessions WHERE token_hash = @hash", connection);
        command.Parameters.AddWithValue("hash", tokenHash);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Deletes every session of the user in the tenant, expired or not.</remarks>
    public async ValueTask RevokeForUserTenantAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_authentication_sessions WHERE user_id = @user AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("tenant", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
