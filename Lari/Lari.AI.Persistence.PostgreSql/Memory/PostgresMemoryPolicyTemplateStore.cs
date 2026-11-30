using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// PostgreSQL-backed <see cref="IMemoryPolicyTemplateStore"/> (table
/// <c>lari_memory_policy_templates</c>). <c>tenant_id</c> holds the normalized
/// tenant (<c>Trim().ToLowerInvariant()</c>); the original tenant id stays
/// inside the JSONB data. The same policy id under two tenants is two rows.
/// </summary>
public sealed class PostgresMemoryPolicyTemplateStore : PostgresStoreBase, IMemoryPolicyTemplateStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_memory_policy_templates (
            tenant_id TEXT NOT NULL,
            policy_id UUID NOT NULL,
            name TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, policy_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_memory_policy_templates_tenant_name
            ON lari_memory_policy_templates (tenant_id, name);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_memory_policy_templates</c> table and its index is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMemoryPolicyTemplateStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<MemoryPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_memory_policy_templates WHERE tenant_id = $1 AND policy_id = $2",
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) }, new() { Value = id } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Deserialize<MemoryPolicy>(reader.GetString(0))
            : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by name with the <c>C</c> collation, then by policy id.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<IReadOnlyList<MemoryPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_memory_policy_templates
            WHERE tenant_id = $1
            ORDER BY name COLLATE "C", policy_id
            """,
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) } }
        };

        var results = new List<MemoryPolicy>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<MemoryPolicy>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, policy_id)</c>.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id or the name of <paramref name="policy"/> is null or blank.</exception>
    public async ValueTask UpsertAsync(
        MemoryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Name);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_memory_policy_templates (tenant_id, policy_id, name, data)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (tenant_id, policy_id)
            DO UPDATE SET name = EXCLUDED.name, data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = NormalizeTenant(policy.TenantId) },
                new() { Value = policy.Id },
                new() { Value = policy.Name },
                JsonbParameter(Serialize(policy))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_memory_policy_templates WHERE tenant_id = $1 AND policy_id = $2",
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) }, new() { Value = id } }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();
}
