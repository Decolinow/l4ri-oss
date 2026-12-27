using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// PostgreSQL-backed <see cref="IMemoryRankingPolicyStore"/> (table
/// <c>lari_memory_ranking_policies</c>): one row per tenant policy
/// (<c>agent_key</c> is the empty string) and one per agent override. An agent
/// without an override receives the tenant policy, and a tenant without a
/// policy receives <see cref="MemoryRankingPolicy.CreateDefault"/> (not written
/// on read).
/// </summary>
public sealed class PostgresMemoryRankingPolicyStore : PostgresStoreBase, IMemoryRankingPolicyStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_memory_ranking_policies (
            tenant_id TEXT NOT NULL,
            agent_key TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, agent_key)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_memory_ranking_policies</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMemoryRankingPolicyStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>Returns the policy of the agent when one is stored, else the tenant policy, else <see cref="MemoryRankingPolicy.CreateDefault"/>.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async Task<MemoryRankingPolicy> GetAsync(
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var tenantKey = NormalizeTenant(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        if (agentId is not null)
        {
            var scoped = await ReadAsync(connection, tenantKey, AgentKey(agentId), cancellationToken);
            if (scoped is not null)
            {
                return scoped;
            }
        }

        return await ReadAsync(connection, tenantKey, string.Empty, cancellationToken)
            ?? MemoryRankingPolicy.CreateDefault(tenantId);
    }

    /// <inheritdoc />
    /// <remarks>An upsert on the normalized tenant and the agent key (empty for the tenant policy).</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id of <paramref name="policy"/> is null or blank.</exception>
    public async Task UpsertAsync(
        MemoryRankingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_memory_ranking_policies (tenant_id, agent_key, data)
            VALUES ($1, $2, $3)
            ON CONFLICT (tenant_id, agent_key)
            DO UPDATE SET data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = NormalizeTenant(policy.TenantId) },
                new() { Value = AgentKey(policy.AgentId) },
                JsonbParameter(Serialize(policy))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string tenantId, AgentId agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_memory_ranking_policies WHERE tenant_id = $1 AND agent_key = $2",
            connection)
        {
            Parameters = { new() { Value = NormalizeTenant(tenantId) }, new() { Value = AgentKey(agentId) } }
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<MemoryRankingPolicy?> ReadAsync(
        NpgsqlConnection connection,
        string tenantKey,
        string agentKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_memory_ranking_policies WHERE tenant_id = $1 AND agent_key = $2",
            connection)
        {
            Parameters = { new() { Value = tenantKey }, new() { Value = agentKey } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Deserialize<MemoryRankingPolicy>(reader.GetString(0))
            : null;
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static string AgentKey(AgentId? agentId)
        => agentId is null ? string.Empty : agentId.Value.ToString("N");
}
