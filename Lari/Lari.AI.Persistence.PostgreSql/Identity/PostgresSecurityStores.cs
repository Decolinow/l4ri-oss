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

    private readonly IUserAccessStore? _users;

    /// <summary>Creates the store so that each entry also keeps the display name its user has in <paramref name="users"/>.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="users">Where the display names are read from.</param>
    public PostgresSecurityAuditStore(NpgsqlDataSource dataSource, IUserAccessStore users) : this(dataSource) => _users = users;

    /// <inheritdoc />
    public async ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_security_audit_log SET data = data - 'ActorName' "
            + "WHERE tenant_id = @tenant AND user_id = @user AND data->>'ActorName' IS NOT NULL", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
    {
        entry = await entry.WithActorNameAsync(_users, cancellationToken);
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

    /// <inheritdoc />
    public async ValueTask<long?> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM lari_security_audit_log WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user::text)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", string.IsNullOrWhiteSpace(userId) ? DBNull.Value : userId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <inheritdoc />
    /// <remarks>Keyset page ordered by <c>(recorded_at, id)</c> descending, strictly after the cursor.</remarks>
    public async ValueTask<IReadOnlyList<SecurityAuditEntry>> ListPageAsync(
        string tenantId, string? userId, Lari.AI.Core.Billing.Domain.UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var sql = new System.Text.StringBuilder(
            "SELECT data FROM lari_security_audit_log WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user::text)");
        await using var command = new NpgsqlCommand();
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", string.IsNullOrWhiteSpace(userId) ? DBNull.Value : userId);
        if (after is not null)
        {
            // The column keeps microseconds while the entry in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (recorded_at, id) < (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY recorded_at DESC, id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var entries = new List<SecurityAuditEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) entries.Add(Deserialize<SecurityAuditEntry>(reader.GetString(0)));
        return entries;
    }


    /// <inheritdoc />
    /// <remarks>The database filters the whole trail of the tenant; same order and cursor as <see cref="ListPageAsync"/>.</remarks>
    public async ValueTask<IReadOnlyList<SecurityAuditEntry>> SearchPageAsync(
        string tenantId, SecurityAuditFilter filter, Lari.AI.Core.Billing.Domain.UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        await using var command = new NpgsqlCommand();
        var sql = new System.Text.StringBuilder("SELECT data FROM lari_security_audit_log WHERE ").Append(Where(command, tenantId, filter));
        if (after is not null)
        {
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (recorded_at, id) < (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY recorded_at DESC, id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var entries = new List<SecurityAuditEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) entries.Add(Deserialize<SecurityAuditEntry>(reader.GetString(0)));
        return entries;
    }

    /// <inheritdoc />
    public async ValueTask<long?> CountMatchingAsync(string tenantId, SecurityAuditFilter filter, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand();
        command.CommandText = "SELECT count(*) FROM lari_security_audit_log WHERE " + Where(command, tenantId, filter);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>The condition of a search. Every value is a parameter; the action is stored in <c>data</c> as its number.</summary>
    private static string Where(NpgsqlCommand command, string tenantId, SecurityAuditFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var sql = new System.Text.StringBuilder("tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", tenantId);
        if (!string.IsNullOrWhiteSpace(filter.UserId))
        {
            sql.Append(" AND user_id = @user");
            command.Parameters.AddWithValue("user", filter.UserId);
        }

        if (!string.IsNullOrWhiteSpace(filter.SourceIp))
        {
            sql.Append(" AND data->>'SourceIp' = @sourceIp");
            command.Parameters.AddWithValue("sourceIp", filter.SourceIp.Trim().ToLowerInvariant());
        }

        if (filter.From is { } from)
        {
            sql.Append(" AND recorded_at >= @from");
            command.Parameters.AddWithValue("from", from.UtcDateTime);
        }

        if (filter.Before is { } before)
        {
            sql.Append(" AND recorded_at < @before");
            command.Parameters.AddWithValue("before", before.UtcDateTime);
        }

        if (filter.Action is { } action)
        {
            sql.Append(" AND (data->>'Action')::int = @action");
            command.Parameters.AddWithValue("action", (int)action);
        }
        else
        {
            if (filter.ExcludeSignIns)
            {
                sql.Append(" AND NOT ((data->>'Action')::int = ANY(@signins))");
                command.Parameters.AddWithValue("signins", SecurityAuditFilter.SignInActions.Select(value => (int)value).ToArray());
            }

            if (filter.ExcludeViews)
            {
                sql.Append(" AND NOT ((data->>'Action')::int = ANY(@views))");
                command.Parameters.AddWithValue("views", SecurityAuditFilter.ViewActions.Select(value => (int)value).ToArray());
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var text = filter.Text.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            sql.Append(" AND (data->>'Identifier' ILIKE @text OR data->>'Detail' ILIKE @text OR (data->>'Action')::int = ANY(@textActions))");
            command.Parameters.AddWithValue("text", $"%{text}%");
            command.Parameters.AddWithValue("textActions", filter.TextActions.Select(value => (int)value).ToArray());
        }

        return sql.ToString();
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
