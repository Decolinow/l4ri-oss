using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// PostgreSQL <see cref="IMemoryPolicyStore"/> over <c>lari_memory_governance_policies</c>: one row per tenant policy
/// (<c>agent_id</c> is null) and one per agent-scoped policy, each unique through a partial index. An agent without a policy of
/// its own receives the tenant policy, and a tenant without one receives <see cref="MemoryGovernancePolicy.CreateDefault"/>
/// (not written on read). <c>retention_seconds</c> is set only when the policy has a retention period, so the retention sweep
/// lists its policies with one filter.
/// </summary>
public sealed class PostgresMemoryPolicyStore : PostgresStoreBase, IMemoryPolicyStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_memory_governance_policies (
            tenant_id TEXT NOT NULL,
            agent_id UUID NULL,
            retention_seconds BIGINT NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_mem_gov_tenant ON lari_memory_governance_policies (tenant_id) WHERE agent_id IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_mem_gov_agent ON lari_memory_governance_policies (tenant_id, agent_id) WHERE agent_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_lari_mem_gov_retention ON lari_memory_governance_policies (updated_at) WHERE retention_seconds IS NOT NULL;
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_memory_governance_policies</c> table and its indexes is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMemoryPolicyStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>Returns the tenant-wide policy.</remarks>
    public ValueTask<MemoryGovernancePolicy> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => GetAsync(tenantId, agentId: null, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Returns the policy of the agent when one is stored, else the tenant policy, else <see cref="MemoryGovernancePolicy.CreateDefault"/>.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId, AgentId? agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        if (agentId is not null)
        {
            var scoped = await ReadAsync(connection, tenantId, agentId, cancellationToken);
            if (scoped is not null)
            {
                return scoped;
            }
        }

        return await ReadAsync(connection, tenantId, null, cancellationToken)
            ?? MemoryGovernancePolicy.CreateDefault(tenantId);
    }

    /// <inheritdoc />
    /// <remarks>An upsert through the partial unique index of the tenant policy or of the agent policy; the tenant id is stored as given.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id of <paramref name="policy"/> is null or blank.</exception>
    public async ValueTask UpsertAsync(MemoryGovernancePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        // Two partial unique indexes, so the conflict target differs by case.
        var conflict = policy.AgentId is null
            ? "ON CONFLICT (tenant_id) WHERE agent_id IS NULL"
            : "ON CONFLICT (tenant_id, agent_id) WHERE agent_id IS NOT NULL";
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO lari_memory_governance_policies (tenant_id, agent_id, retention_seconds, updated_at, data)
            VALUES (@tenant, @agent, @retention, @updated, @data)
            {conflict} DO UPDATE SET
                retention_seconds = EXCLUDED.retention_seconds, updated_at = EXCLUDED.updated_at, data = EXCLUDED.data
            """,
            connection);
        command.Parameters.AddWithValue("tenant", policy.TenantId);
        command.Parameters.Add(PostgresSql.Param("agent", NpgsqlDbType.Uuid, policy.AgentId?.Value));
        command.Parameters.Add(PostgresSql.Param(
            "retention", NpgsqlDbType.Bigint, policy.RetentionPeriod is { } period ? (long)period.TotalSeconds : null));
        command.Parameters.Add(PostgresSql.Timestamp("updated", policy.UpdatedAt));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(policy)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Tenant and agent policies that have a retention period, across all tenants.</remarks>
    public async ValueTask<IReadOnlyList<MemoryGovernancePolicy>> ListWithRetentionAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_memory_governance_policies WHERE retention_seconds IS NOT NULL", connection);
        var result = new List<MemoryGovernancePolicy>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Deserialize<MemoryGovernancePolicy>(reader.GetString(0)));
        }

        return result;
    }

    private static async Task<MemoryGovernancePolicy?> ReadAsync(
        NpgsqlConnection connection, string tenantId, AgentId? agentId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            agentId is null
                ? "SELECT data FROM lari_memory_governance_policies WHERE tenant_id = @tenant AND agent_id IS NULL"
                : "SELECT data FROM lari_memory_governance_policies WHERE tenant_id = @tenant AND agent_id = @agent",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        if (agentId is not null)
        {
            command.Parameters.AddWithValue("agent", agentId.Value);
        }

        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? Deserialize<MemoryGovernancePolicy>(json)
            : null;
    }
}
