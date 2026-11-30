using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Retrieval;

/// <summary>
/// PostgreSQL-backed <see cref="IRagPolicyStore"/> (table
/// <c>lari_rag_policies</c>). <c>tenant_id</c> holds the normalized tenant
/// (<c>Trim().ToLowerInvariant()</c>); the original tenant id stays inside the
/// JSONB data. The same policy id under two tenants is two rows.
/// </summary>
public sealed class PostgresRagPolicyStore : PostgresStoreBase, IRagPolicyStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_rag_policies (
            tenant_id TEXT NOT NULL,
            policy_id UUID NOT NULL,
            name TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, policy_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_rag_policies_tenant_name
            ON lari_rag_policies (tenant_id, name);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_rag_policies</c> table and its index are created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRagPolicyStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<RagPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_rag_policies WHERE tenant_id = $1 AND policy_id = $2",
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) }, new() { Value = id } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Deserialize<RagPolicy>(reader.GetString(0))
            : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by name with the <c>C</c> collation, then by id.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<IReadOnlyList<RagPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_rag_policies
            WHERE tenant_id = $1
            ORDER BY name COLLATE "C", policy_id
            """,
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) } }
        };

        var results = new List<RagPolicy>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<RagPolicy>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, policy_id)</c>.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id or the name of <paramref name="policy"/> is null or blank.</exception>
    public async ValueTask UpsertAsync(
        RagPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Name);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_rag_policies (tenant_id, policy_id, name, data)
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
            "DELETE FROM lari_rag_policies WHERE tenant_id = $1 AND policy_id = $2",
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) }, new() { Value = id } }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();
}
