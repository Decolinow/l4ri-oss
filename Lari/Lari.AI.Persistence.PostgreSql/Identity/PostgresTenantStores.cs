using System.Globalization;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// PostgreSQL <see cref="ITenantStore"/> in <c>lari_tenants</c> (tenant id as primary key, the tenant as JSONB). A partial unique index on
/// <c>is_first</c> guarantees at most one first tenant. Tenant ids are trimmed and lower-cased.
/// </summary>
public sealed class PostgresTenantStore : PostgresStoreBase, ITenantStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_tenants (
            tenant_id TEXT PRIMARY KEY,
            is_first BOOLEAN NOT NULL DEFAULT FALSE,
            data JSONB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_tenants_first
            ON lari_tenants (is_first) WHERE is_first = TRUE;
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_tenants</c> table and its unique first-tenant index are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresTenantStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_tenants WHERE tenant_id = $1", connection)
        { Parameters = { new() { Value = NormalizeTenantId(tenantId) } } };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Deserialize<Tenant>(reader.GetString(0))
            : null;
    }

    /// <inheritdoc />
    /// <remarks>The first tenant comes first, then tenants by display name ignoring case; deleted tenants are left out unless <paramref name="includeDeleted"/> is <c>true</c>.</remarks>
    public async ValueTask<IReadOnlyList<Tenant>> ListAsync(bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            includeDeleted
                ? "SELECT data FROM lari_tenants ORDER BY is_first DESC, lower(data->>'DisplayName')"
                : "SELECT data FROM lari_tenants WHERE (data->>'Status') <> $1 ORDER BY is_first DESC, lower(data->>'DisplayName')",
            connection);
        if (!includeDeleted)
        {
            command.Parameters.AddWithValue(
                ((int)TenantStatus.Deleted).ToString(CultureInfo.InvariantCulture));
        }
        var result = new List<Tenant>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(Deserialize<Tenant>(reader.GetString(0)));
        return result;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The display name or the tenant id is blank.</exception>
    /// <exception cref="InvalidOperationException">The tenant id already exists, or a second tenant is marked as the first.</exception>
    public async ValueTask<Tenant> CreateAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(tenant);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_tenants (tenant_id, is_first, data) VALUES ($1, $2, $3)", connection)
        {
            Parameters =
            {
                new() { Value = normalized.Id },
                new() { Value = normalized.IsFirst },
                JsonbParameter(Serialize(normalized))
            }
        };
        try { await command.ExecuteNonQueryAsync(cancellationToken); }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        { throw new InvalidOperationException($"Tenant '{normalized.Id}' already exists or is the second first tenant.", exception); }
        return normalized;
    }

    /// <inheritdoc />
    /// <remarks>Runs in a transaction that locks the stored row (<c>FOR UPDATE</c>), validates the change against it and then overwrites the stored JSON, so the validation and the write cannot interleave with another replica's.</remarks>
    /// <exception cref="ArgumentException">The display name or the tenant id is blank.</exception>
    /// <exception cref="KeyNotFoundException">The tenant does not exist.</exception>
    /// <exception cref="InvalidOperationException">The first-tenant marker would change, or the first tenant would be set to a status other than Active.</exception>
    public async ValueTask<Tenant> UpdateAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(tenant);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await LockAsync(connection, transaction, normalized.Id, cancellationToken)
            ?? throw new KeyNotFoundException($"Tenant '{normalized.Id}' was not found.");
        if (current.IsFirst != normalized.IsFirst) throw new InvalidOperationException("The first tenant marker cannot be changed.");
        if (current.IsFirst && normalized.Status != TenantStatus.Active)
            throw new InvalidOperationException("The first tenant cannot be suspended or deleted.");
        await WriteAsync(connection, transaction, normalized, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return normalized;
    }

    private static async Task<Tenant?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT data FROM lari_tenants WHERE tenant_id = $1 FOR UPDATE", connection, transaction)
        { Parameters = { new() { Value = tenantId } } };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<Tenant>(reader.GetString(0)) : null;
    }

    private static async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Tenant tenant, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE lari_tenants SET data = $2 WHERE tenant_id = $1", connection, transaction)
        { Parameters = { new() { Value = tenant.Id }, JsonbParameter(Serialize(tenant)) } };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Sets the status to <c>Deleted</c> and the update time to now (the row is kept), in one transaction that locks the row so a concurrent update is not overwritten; returns <c>false</c> when the tenant does not exist.</remarks>
    /// <exception cref="InvalidOperationException">The tenant is the first tenant.</exception>
    public async ValueTask<bool> SoftDeleteAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var id = NormalizeTenantId(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await LockAsync(connection, transaction, id, cancellationToken);
        if (current is null) return false;
        if (current.IsFirst) throw new InvalidOperationException("The first tenant cannot be deleted.");
        await WriteAsync(connection, transaction, current with { Status = TenantStatus.Deleted, UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static Tenant Normalize(Tenant tenant)
        => string.IsNullOrWhiteSpace(tenant.DisplayName)
            ? throw new ArgumentException("Tenant display name is required.", nameof(tenant))
            : tenant with { Id = NormalizeTenantId(tenant.Id), DisplayName = tenant.DisplayName.Trim() };

    private static string NormalizeTenantId(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}

/// <summary>
/// PostgreSQL <see cref="IGlobalSystemSettingsStore"/> in <c>lari_global_system_settings</c>: a single row (the boolean primary key is constrained to <c>TRUE</c>)
/// holding the version and the settings as JSONB.
/// </summary>
public sealed class PostgresGlobalSystemSettingsStore : PostgresStoreBase, IGlobalSystemSettingsStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_global_system_settings (
            id BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (id = TRUE),
            version BIGINT NOT NULL,
            data JSONB NOT NULL
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_global_system_settings</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresGlobalSystemSettingsStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>Returns <see cref="GlobalSystemSettings.CreateDefault"/> when nothing is stored; the default is not persisted.</remarks>
    public async ValueTask<GlobalSystemSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_global_system_settings WHERE id = TRUE", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Deserialize<GlobalSystemSettings>(reader.GetString(0))
            : GlobalSystemSettings.CreateDefault();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs in a transaction. With a stored row it locks it (<c>FOR UPDATE</c>), compares <paramref name="expectedVersion"/> with the stored version and
    /// writes the version incremented; without a row (version 0) it inserts with <c>ON CONFLICT DO NOTHING</c> and refuses when another replica
    /// inserted first, so the version check and the write are one atomic step across replicas.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The stored version differs from <paramref name="expectedVersion"/>, or the first tenant id would change once settings exist.</exception>
    public async ValueTask UpsertAsync(GlobalSystemSettings settings, long expectedVersion, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        GlobalSystemSettings current;
        await using (var read = new NpgsqlCommand("SELECT data FROM lari_global_system_settings WHERE id = TRUE FOR UPDATE", connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            current = await reader.ReadAsync(cancellationToken)
                ? Deserialize<GlobalSystemSettings>(reader.GetString(0))
                : GlobalSystemSettings.CreateDefault();
        }

        if (current.Version != expectedVersion) throw new InvalidOperationException("Global system settings changed since they were read.");
        if (current.Version > 0 && !string.Equals(current.FirstTenantId, settings.FirstTenantId, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The first tenant id cannot be changed.");
        var updated = settings with { FirstTenantId = settings.FirstTenantId.Trim().ToLowerInvariant(), Version = current.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };

        // With a row the lock above makes the version check and this write one step; without one, a concurrent first insert wins the conflict.
        var sql = current.Version > 0
            ? "UPDATE lari_global_system_settings SET version = $1, data = $2 WHERE id = TRUE AND version = $3"
            : "INSERT INTO lari_global_system_settings (id, version, data) VALUES (TRUE, $1, $2) ON CONFLICT (id) DO NOTHING";
        await using var write = new NpgsqlCommand(sql, connection, transaction)
        { Parameters = { new() { Value = updated.Version }, JsonbParameter(Serialize(updated)) } };
        if (current.Version > 0) write.Parameters.Add(new NpgsqlParameter { Value = expectedVersion });
        if (await write.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Global system settings changed since they were read.");
        await transaction.CommitAsync(cancellationToken);
    }
}
