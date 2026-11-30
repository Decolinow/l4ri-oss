using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Agents;

/// <summary>
/// PostgreSQL-backed <see cref="IAgentOverrideStore"/> (table <c>lari_agent_overrides</c>): one row per tenant and host agent.
/// <c>tenant_key</c> is the normalized tenant (<c>Trim().ToLowerInvariant()</c>); the record keeps its original casing in
/// <c>data</c>. Every statement filters by the tenant key, so a tenant never reads another tenant's customization.
/// </summary>
public sealed class PostgresAgentOverrideStore : PostgresStoreBase, IAgentOverrideStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_agent_overrides (
            tenant_key TEXT NOT NULL,
            agent_id UUID NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_key, agent_id)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_agent_overrides</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresAgentOverrideStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>The tenant id is normalized (<c>Trim().ToLowerInvariant()</c>) before the lookup by <c>(tenant_key, agent_id)</c>.</remarks>
    public async ValueTask<AgentOverride?> GetAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_agent_overrides WHERE tenant_key = $1 AND agent_id = $2",
            connection)
        {
            Parameters = { new() { Value = Normalize(tenantId) }, new() { Value = agentId } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AgentOverride>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>The order of the returned overrides is not specified (no <c>ORDER BY</c>).</remarks>
    public async ValueTask<IReadOnlyList<AgentOverride>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_agent_overrides WHERE tenant_key = $1",
            connection)
        {
            Parameters = { new() { Value = Normalize(tenantId) } }
        };

        var results = new List<AgentOverride>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<AgentOverride>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (tenant_key, agent_id) DO UPDATE</c> that replaces the stored JSON.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <c>null</c>.</exception>
    public async ValueTask UpsertAsync(AgentOverride value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_agent_overrides (tenant_key, agent_id, data)
            VALUES ($1, $2, $3)
            ON CONFLICT (tenant_key, agent_id)
            DO UPDATE SET data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = Normalize(value.TenantId) },
                new() { Value = value.AgentId },
                JsonbParameter(Serialize(value))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_overrides WHERE tenant_key = $1 AND agent_id = $2",
            connection)
        {
            Parameters = { new() { Value = Normalize(tenantId) }, new() { Value = agentId } }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
