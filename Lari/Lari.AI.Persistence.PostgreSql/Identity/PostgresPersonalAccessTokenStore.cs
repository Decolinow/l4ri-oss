using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// PostgreSQL <see cref="IPersonalAccessTokenStore"/> (table <c>lari_personal_access_tokens</c>). A token is a JSONB document under the
/// columns the queries use; the revocation and last-use columns are authoritative and overlaid on the document when it is read. The hash
/// is unique, every other filter leads with <c>tenant_id</c>, and a revoke is one conditional <c>UPDATE</c> so two callers cannot both win.
/// </summary>
public sealed class PostgresPersonalAccessTokenStore : PostgresStoreBase, IPersonalAccessTokenStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_personal_access_tokens (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            secret_hash TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            revoked_at TIMESTAMPTZ NULL,
            revoked_by TEXT NULL,
            last_used_at TIMESTAMPTZ NULL,
            data JSONB NOT NULL,
            CONSTRAINT uq_lari_personal_access_tokens_hash UNIQUE (secret_hash)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_personal_access_tokens_tenant ON lari_personal_access_tokens (tenant_id, created_at DESC);
        """;

    private const string Columns = "data, revoked_at, revoked_by, last_used_at";

    /// <summary>Creates the store over the given data source; the <c>lari_personal_access_tokens</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresPersonalAccessTokenStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask CreateAsync(PersonalAccessToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        var value = token with { TenantId = Normalize(token.TenantId) };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_personal_access_tokens (id, tenant_id, user_id, secret_hash, created_at, revoked_at, revoked_by, last_used_at, data)
            VALUES (@id, @tenant, @user, @hash, @created, @revokedAt, @revokedBy, @lastUsed, @data)
            ON CONFLICT (id) DO UPDATE SET data = EXCLUDED.data, revoked_at = EXCLUDED.revoked_at,
                revoked_by = EXCLUDED.revoked_by, last_used_at = EXCLUDED.last_used_at
            WHERE lari_personal_access_tokens.tenant_id = EXCLUDED.tenant_id
            """,
            connection);
        command.Parameters.AddWithValue("id", value.Id);
        command.Parameters.AddWithValue("tenant", value.TenantId);
        command.Parameters.AddWithValue("user", value.UserId);
        command.Parameters.AddWithValue("hash", value.SecretHash);
        command.Parameters.Add(PostgresSql.Timestamp("created", value.CreatedAt));
        command.Parameters.Add(PostgresSql.Timestamp("revokedAt", value.RevokedAt));
        command.Parameters.Add(PostgresSql.Param("revokedBy", NpgsqlTypes.NpgsqlDbType.Text, value.RevokedBy));
        command.Parameters.Add(PostgresSql.Timestamp("lastUsed", value.LastUsedAt));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(value)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<PersonalAccessToken?> GetByHashAsync(string secretHash, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM lari_personal_access_tokens WHERE secret_hash = @hash", connection);
        command.Parameters.AddWithValue("hash", secretHash ?? string.Empty);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc />
    public async ValueTask<PersonalAccessToken?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM lari_personal_access_tokens WHERE tenant_id = @tenant AND id = @id", connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc />
    /// <remarks>Newest first; a blank <paramref name="userId"/> means every user of the tenant.</remarks>
    public async ValueTask<IReadOnlyList<PersonalAccessToken>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_personal_access_tokens WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user::text) ORDER BY created_at DESC, id",
            connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("user", string.IsNullOrWhiteSpace(userId) ? DBNull.Value : userId);
        var result = new List<PersonalAccessToken>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(Read(reader));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RevokeAsync(string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_personal_access_tokens SET revoked_at = @at, revoked_by = @by WHERE tenant_id = @tenant AND id = @id AND revoked_at IS NULL",
            connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(PostgresSql.Timestamp("at", at));
        command.Parameters.AddWithValue("by", revokedBy ?? string.Empty);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async ValueTask TouchAsync(string tenantId, Guid id, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_personal_access_tokens SET last_used_at = @at WHERE tenant_id = @tenant AND id = @id",
            connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(PostgresSql.Timestamp("at", at));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PersonalAccessToken Read(NpgsqlDataReader reader)
        => Deserialize<PersonalAccessToken>(reader.GetString(0)) with
        {
            RevokedAt = PostgresSql.ReadNullableTimestamp(reader, 1),
            RevokedBy = PostgresSql.ReadNullableString(reader, 2),
            LastUsedAt = PostgresSql.ReadNullableTimestamp(reader, 3)
        };

    private static string Normalize(string tenantId) => (tenantId ?? string.Empty).Trim().ToLowerInvariant();
}
