using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// PostgreSQL <see cref="ITenantMembershipStore"/> in <c>lari_tenant_memberships</c> (primary key <c>(user_id, tenant_id)</c>, an <c>is_active</c> column
/// and the membership as JSONB). User, tenant and profile ids are trimmed and lower-cased on every call; a blank id throws <see cref="ArgumentException"/>.
/// </summary>
public sealed class PostgresTenantMembershipStore : PostgresStoreBase, ITenantMembershipStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_tenant_memberships (
            user_id TEXT NOT NULL,
            tenant_id TEXT NOT NULL,
            is_active BOOLEAN NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (user_id, tenant_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_tenant_memberships_tenant
            ON lari_tenant_memberships (tenant_id);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_tenant_memberships</c> table and its tenant index are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresTenantMembershipStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask<TenantMembership?> GetAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
        => await QuerySingleAsync(
            "SELECT data FROM lari_tenant_memberships WHERE user_id = $1 AND tenant_id = $2",
            [NormalizePart(userId, nameof(userId)), NormalizePart(tenantId, nameof(tenantId))],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Ordered by tenant id; inactive memberships are included only when <paramref name="includeInactive"/> is <c>true</c>.</remarks>
    public async ValueTask<IReadOnlyList<TenantMembership>> ListByUserAsync(string userId, bool includeInactive = false, CancellationToken cancellationToken = default)
        => await ListAsync(
            "SELECT data FROM lari_tenant_memberships WHERE user_id = $1" + (includeInactive ? "" : " AND is_active = TRUE") + " ORDER BY tenant_id",
            [NormalizePart(userId, nameof(userId))],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Ordered by user id; inactive memberships are included only when <paramref name="includeInactive"/> is <c>true</c>.</remarks>
    public async ValueTask<IReadOnlyList<TenantMembership>> ListByTenantAsync(string tenantId, bool includeInactive = false, CancellationToken cancellationToken = default)
        => await ListAsync(
            "SELECT data FROM lari_tenant_memberships WHERE tenant_id = $1" + (includeInactive ? "" : " AND is_active = TRUE") + " ORDER BY user_id",
            [NormalizePart(tenantId, nameof(tenantId))],
            cancellationToken);

    // The filter leads with tenant_id (ix_lari_tenant_memberships_tenant); a tenant's members number in the thousands, so the jsonb
    // containment on the few rows of one tenant needs no GIN index. The JSON key is the property name (PascalCase).
    /// <inheritdoc />
    /// <remarks>Memberships of the tenant whose <c>ProfileIds</c> contain the profile, ordered by user id, at most <paramref name="take"/> (negative counts as 0); inactive ones are included by default.</remarks>
    public async ValueTask<IReadOnlyList<TenantMembership>> ListByProfileAsync(string tenantId, string profileId, int take, bool includeInactive = true, CancellationToken cancellationToken = default)
        => await ListAsync(
            "SELECT data FROM lari_tenant_memberships WHERE tenant_id = $1 AND data->'ProfileIds' @> jsonb_build_array($2::text)"
                + (includeInactive ? "" : " AND is_active = TRUE") + " ORDER BY user_id LIMIT $3",
            [NormalizePart(tenantId, nameof(tenantId)), NormalizePart(profileId, nameof(profileId)), (long)Math.Max(0, take)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Counts the memberships of the tenant that hold the profile; inactive ones are included by default.</remarks>
    public async ValueTask<int> CountByProfileAsync(string tenantId, string profileId, bool includeInactive = true, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            "SELECT COUNT(*) FROM lari_tenant_memberships WHERE tenant_id = $1 AND data->'ProfileIds' @> jsonb_build_array($2::text)"
                + (includeInactive ? "" : " AND is_active = TRUE"),
            [NormalizePart(tenantId, nameof(tenantId)), NormalizePart(profileId, nameof(profileId))]);
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    /// <inheritdoc />
    public async ValueTask<int> CountByTenantAsync(string tenantId, bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizePart(tenantId, nameof(tenantId));
        return (await CountByTenantsAsync([normalized], includeInactive, cancellationToken))[normalized];
    }

    /// <inheritdoc />
    /// <remarks>A tenant without members maps to 0; tenant ids are normalized and de-duplicated, and an empty input returns an empty map without querying.</remarks>
    public async ValueTask<IReadOnlyDictionary<string, int>> CountByTenantsAsync(IReadOnlyCollection<string> tenantIds, bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var ids = tenantIds.Select(id => NormalizePart(id, nameof(tenantIds))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var counts = ids.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        if (ids.Length == 0) return counts;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT tenant_id, COUNT(*) FROM lari_tenant_memberships WHERE tenant_id = ANY($1)" + (includeInactive ? "" : " AND is_active = TRUE") + " GROUP BY tenant_id",
            connection)
        {
            Parameters = { new() { Value = ids } }
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) counts[reader.GetString(0)] = (int)reader.GetInt64(1);
        return counts;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Normalizes the membership (ids, roles, permissions and profile ids de-duplicated) and keeps the creation time of an existing row. It is
    /// one <c>INSERT ... ON CONFLICT DO UPDATE</c> statement that copies <c>CreatedAt</c> from the stored row, so concurrent writers cannot
    /// overwrite the creation time; the returned membership is the stored one.
    /// </remarks>
    public async ValueTask<TenantMembership> UpsertAsync(TenantMembership membership, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(membership);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_tenant_memberships (user_id, tenant_id, is_active, data) VALUES ($1, $2, $3, $4) ON CONFLICT (user_id, tenant_id) DO UPDATE SET is_active = EXCLUDED.is_active, "
            + "data = jsonb_set(EXCLUDED.data, '{CreatedAt}', lari_tenant_memberships.data->'CreatedAt') RETURNING data",
            connection)
        {
            Parameters =
            {
                new() { Value = normalized.UserId },
                new() { Value = normalized.TenantId },
                new() { Value = normalized.IsActive },
                JsonbParameter(Serialize(normalized))
            }
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Deserialize<TenantMembership>(reader.GetString(0));
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_tenant_memberships WHERE user_id = $1 AND tenant_id = $2",
            connection)
        {
            Parameters =
            {
                new() { Value = NormalizePart(userId, nameof(userId)) },
                new() { Value = NormalizePart(tenantId, nameof(tenantId)) }
            }
        };
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async ValueTask<TenantMembership?> QuerySingleAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<TenantMembership>(reader.GetString(0)) : null;
    }

    private async ValueTask<IReadOnlyList<TenantMembership>> ListAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, sql, parameters);
        var result = new List<TenantMembership>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(Deserialize<TenantMembership>(reader.GetString(0)));
        return result;
    }

    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql, object[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return command;
    }

    private static TenantMembership Normalize(TenantMembership value)
        => value with
        {
            UserId = NormalizePart(value.UserId, nameof(value.UserId)),
            TenantId = NormalizePart(value.TenantId, nameof(value.TenantId)),
            Roles = NormalizeValues(value.Roles),
            Permissions = NormalizeValues(value.Permissions),
            ProfileIds = NormalizeValues(value.ProfileIds).Select(id => id.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray()
        };

    private static IReadOnlyList<string> NormalizeValues(IReadOnlyList<string>? values)
        => (values ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string NormalizePart(string value, string parameterName)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", parameterName) : value.Trim().ToLowerInvariant();
}
