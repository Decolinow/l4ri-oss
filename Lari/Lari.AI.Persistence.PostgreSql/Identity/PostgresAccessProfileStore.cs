using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// PostgreSQL <see cref="IAccessProfileStore"/> (table <c>lari_access_profiles</c>). The primary key <c>(tenant_id, id)</c> arbitrates ids,
/// the unique constraint <c>(tenant_id, name_key)</c> arbitrates names, every filter leads with <c>tenant_id</c>, and a replace is
/// <c>UPDATE ... WHERE tenant_id = $1 AND id = $2 AND version = $3</c>.
/// </summary>
public sealed class PostgresAccessProfileStore : PostgresStoreBase, IAccessProfileStore
{
    private const string UniqueViolation = "23505";
    internal const string NameConstraint = "uq_lari_access_profiles_tenant_name";

    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_access_profiles (
            tenant_id TEXT NOT NULL,
            id TEXT NOT NULL,
            name_key TEXT NOT NULL,
            version BIGINT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, id),
            CONSTRAINT uq_lari_access_profiles_tenant_name UNIQUE (tenant_id, name_key)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_access_profiles</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresAccessProfileStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>The tenant id is trimmed and lower-cased; profiles are ordered by name key and id with the <c>C</c> collation. A blank tenant id throws <see cref="ArgumentException"/>.</remarks>
    public async ValueTask<IReadOnlyList<AccessProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_access_profiles WHERE tenant_id = $1 ORDER BY name_key COLLATE \"C\", id COLLATE \"C\"",
            connection)
        {
            Parameters = { new() { Value = Tenant(tenantId) } }
        };
        var result = new List<AccessProfile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(Deserialize<AccessProfile>(reader.GetString(0)));
        return result;
    }

    /// <inheritdoc />
    /// <remarks>The tenant id and profile id are normalized first; a blank tenant id throws <see cref="ArgumentException"/>.</remarks>
    public async ValueTask<AccessProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadAsync(connection, Tenant(tenantId), AccessProfileRules.NormalizeId(id), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The profile is normalized (ids, name key, permissions, <c>BuiltIn</c> cleared) and stored with <c>Version</c> 1. A unique violation maps to
    /// <c>NameTaken</c> (the <c>(tenant_id, name_key)</c> constraint) or <c>IdTaken</c> (the primary key) instead of throwing.
    /// </remarks>
    public async ValueTask<AccessProfileWriteResult> CreateAsync(AccessProfile profile, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(profile) with { Version = 1 };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_access_profiles (tenant_id, id, name_key, version, data) VALUES ($1, $2, $3, $4, $5)",
            connection)
        {
            Parameters =
            {
                new() { Value = normalized.TenantId },
                new() { Value = normalized.Id },
                new() { Value = normalized.NameKey },
                new() { Value = normalized.Version },
                JsonbParameter(Serialize(normalized))
            }
        };
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new AccessProfileWriteResult(AccessProfileWriteStatus.Created, normalized);
        }
        catch (PostgresException exception) when (exception.SqlState == UniqueViolation)
        {
            return new AccessProfileWriteResult(
                exception.ConstraintName == NameConstraint ? AccessProfileWriteStatus.NameTaken : AccessProfileWriteStatus.IdTaken,
                null);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the current profile first (<c>NotFound</c>, or <c>VersionConflict</c> with the current profile when <paramref name="expectedVersion"/> differs), then
    /// updates with <c>version = expectedVersion</c> in the <c>WHERE</c>; creation time and author are kept from the stored profile and the new version is
    /// <c>expectedVersion + 1</c>. Losing the race to another writer is reported as <c>NotFound</c> or <c>VersionConflict</c>; a name collision as <c>NameTaken</c>.
    /// </remarks>
    public async ValueTask<AccessProfileWriteResult> ReplaceAsync(
        AccessProfile profile,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(profile);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var current = await ReadAsync(connection, normalized.TenantId, normalized.Id, cancellationToken);
        if (current is null)
        {
            return new AccessProfileWriteResult(AccessProfileWriteStatus.NotFound, null);
        }

        if (current.Version != expectedVersion)
        {
            return new AccessProfileWriteResult(AccessProfileWriteStatus.VersionConflict, current);
        }

        var saved = normalized with
        {
            Version = expectedVersion + 1,
            CreatedAt = current.CreatedAt,
            CreatedBy = current.CreatedBy
        };
        await using var command = new NpgsqlCommand(
            "UPDATE lari_access_profiles SET name_key = $4, version = $5, data = $6 WHERE tenant_id = $1 AND id = $2 AND version = $3",
            connection)
        {
            Parameters =
            {
                new() { Value = saved.TenantId },
                new() { Value = saved.Id },
                new() { Value = expectedVersion },
                new() { Value = saved.NameKey },
                new() { Value = saved.Version },
                JsonbParameter(Serialize(saved))
            }
        };
        try
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
            {
                return new AccessProfileWriteResult(AccessProfileWriteStatus.Replaced, saved);
            }
        }
        catch (PostgresException exception) when (exception.SqlState == UniqueViolation)
        {
            return new AccessProfileWriteResult(AccessProfileWriteStatus.NameTaken, null);
        }

        // Lost the race: somebody replaced or deleted the profile between the read and the write.
        var latest = await ReadAsync(connection, normalized.TenantId, normalized.Id, cancellationToken);
        return latest is null
            ? new AccessProfileWriteResult(AccessProfileWriteStatus.NotFound, null)
            : new AccessProfileWriteResult(AccessProfileWriteStatus.VersionConflict, latest);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_access_profiles WHERE tenant_id = $1 AND id = $2",
            connection)
        {
            Parameters =
            {
                new() { Value = Tenant(tenantId) },
                new() { Value = AccessProfileRules.NormalizeId(id) }
            }
        };
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM lari_access_profiles WHERE tenant_id = $1", connection)
        {
            Parameters = { new() { Value = Tenant(tenantId) } }
        };
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async ValueTask<AccessProfile?> ReadAsync(NpgsqlConnection connection, string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT data FROM lari_access_profiles WHERE tenant_id = $1 AND id = $2", connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = id } }
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AccessProfile>(reader.GetString(0)) : null;
    }

    private static AccessProfile Normalize(AccessProfile profile)
        => profile with
        {
            Id = AccessProfileRules.NormalizeId(profile.Id),
            TenantId = Tenant(profile.TenantId),
            NameKey = AccessProfileRules.NameKey(profile.Name),
            Permissions = AccessProfileRules.NormalizePermissions(profile.Permissions),
            BuiltIn = false
        };

    private static string Tenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}
