using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>Durable <see cref="ISecurityAuditStore"/>: an append-only trail, listed newest first.</summary>
public sealed class PostgresSecurityAuditStore : PostgresStoreBase, ISecurityAuditStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_security_audit_log (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NULL,
            recorded_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_security_audit_tenant ON lari_security_audit_log (tenant_id, recorded_at DESC);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_security_audit_log</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresSecurityAuditStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_security_audit_log (id, tenant_id, user_id, recorded_at, data) VALUES (@id, @tenant, @user, @at, @data)", connection);
        command.Parameters.AddWithValue("id", entry.Id);
        command.Parameters.AddWithValue("tenant", entry.TenantId);
        command.Parameters.AddWithValue("user", (object?)entry.UserId ?? DBNull.Value);
        command.Parameters.AddWithValue("at", entry.Timestamp.UtcDateTime);
        var data = JsonbParameter(Serialize(entry));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Newest first by recorded time; a blank <paramref name="userId"/> means all users of the tenant and <paramref name="limit"/> is raised to at least 1.</remarks>
    public async ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_security_audit_log WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user::text) "
            + "ORDER BY recorded_at DESC LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", string.IsNullOrWhiteSpace(userId) ? DBNull.Value : userId);
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        var entries = new List<SecurityAuditEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) entries.Add(Deserialize<SecurityAuditEntry>(reader.GetString(0)));
        return entries;
    }
}

/// <summary>Durable <see cref="ISecretStore"/>: values arrive already encrypted; one record per (tenant, key).</summary>
public sealed class PostgresSecretStore : PostgresStoreBase, ISecretStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_secrets (
            tenant_id TEXT NOT NULL,
            secret_key TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, secret_key)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_secrets</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresSecretStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_secrets WHERE tenant_id = @tenant AND secret_key = @key", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<SecretRecord>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by secret key.</remarks>
    public async ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_secrets WHERE tenant_id = @tenant ORDER BY secret_key", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        var secrets = new List<SecretRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) secrets.Add(Deserialize<SecretRecord>(reader.GetString(0)));
        return secrets;
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (tenant_id, secret_key) DO UPDATE</c> that stores the record as given (already encrypted).</remarks>
    public async ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_secrets (tenant_id, secret_key, data) VALUES (@tenant, @key, @data) "
            + "ON CONFLICT (tenant_id, secret_key) DO UPDATE SET data = EXCLUDED.data",
            connection);
        command.Parameters.AddWithValue("tenant", secret.TenantId);
        command.Parameters.AddWithValue("key", secret.Key);
        var data = JsonbParameter(Serialize(secret));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_secrets WHERE tenant_id = @tenant AND secret_key = @key", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}
