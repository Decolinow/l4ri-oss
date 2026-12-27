using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Agents;

/// <summary>
/// Durable <see cref="IMutableAgentRegistry"/>. Every registered version is a row keyed by (agent, version); reads resolve the
/// newest version visible to the tenant (its own or system-shared, empty tenant) and never touch another tenant's agents.
/// </summary>
public sealed class PostgresAgentRegistry : PostgresStoreBase, IMutableAgentRegistry, IAgentVersionHistory
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_agent_versions (
            agent_id UUID NOT NULL,
            version_id UUID NOT NULL,
            tenant_id TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (agent_id, version_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_agent_versions_tenant ON lari_agent_versions (tenant_id, agent_id, created_at DESC);
        """;

    /// <summary>Creates the registry over the given data source; the <c>lari_agent_versions</c> table and its tenant index are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the registry opens its connections from.</param>
    public PostgresAgentRegistry(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>
    /// Considers the rows of the agent that belong to <paramref name="tenantId"/> or to the system (empty tenant id), optionally limited to
    /// one version, and returns the one created last.
    /// </remarks>
    public async ValueTask<AgentDefinition?> GetAsync(
        AgentId agentId, string tenantId, AgentVersionId? versionId = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_agent_versions
            WHERE agent_id = @agent AND (tenant_id = @tenant OR tenant_id = '')
              AND (@version::uuid IS NULL OR version_id = @version::uuid)
            ORDER BY created_at DESC LIMIT 1
            """,
            connection);
        command.Parameters.AddWithValue("agent", agentId.Value);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("version", (object?)versionId?.Value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AgentDefinition>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Returns the newest version of each agent visible to the tenant (its own or system-shared), ordered by creation time descending.</remarks>
    public async ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT ON (agent_id) data FROM lari_agent_versions
            WHERE tenant_id = @tenant OR tenant_id = ''
            ORDER BY agent_id, created_at DESC
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        var agents = new List<AgentDefinition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) agents.Add(Deserialize<AgentDefinition>(reader.GetString(0)));
        return agents.OrderByDescending(agent => agent.CreatedAt).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(
        AgentId agentId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_agent_versions WHERE agent_id = @agent AND (tenant_id = @tenant OR tenant_id = '') ORDER BY created_at DESC",
            connection);
        command.Parameters.AddWithValue("agent", agentId.Value);
        command.Parameters.AddWithValue("tenant", tenantId);
        var versions = new List<AgentDefinition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) versions.Add(Deserialize<AgentDefinition>(reader.GetString(0)));
        return versions;
    }

    /// <inheritdoc />
    /// <remarks>Keyed by <c>(agent_id, version_id)</c>: registering the same version again overwrites its tenant, creation time and definition.</remarks>
    public async ValueTask RegisterAsync(AgentDefinition agent, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_agent_versions (agent_id, version_id, tenant_id, created_at, data) VALUES (@agent, @version, @tenant, @created, @data) "
            + "ON CONFLICT (agent_id, version_id) DO UPDATE SET tenant_id = EXCLUDED.tenant_id, created_at = EXCLUDED.created_at, data = EXCLUDED.data",
            connection);
        command.Parameters.AddWithValue("agent", agent.Id.Value);
        command.Parameters.AddWithValue("version", agent.VersionId.Value);
        command.Parameters.AddWithValue("tenant", agent.TenantId);
        command.Parameters.AddWithValue("created", agent.CreatedAt.UtcDateTime);
        var data = JsonbParameter(Serialize(agent));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Deletes every version of the agent owned by exactly <paramref name="tenantId"/>; system-shared rows (empty tenant) are not touched. Returns <c>true</c> when at least one row was removed.</remarks>
    public async ValueTask<bool> DeleteAsync(AgentId agentId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_agent_versions WHERE agent_id = @agent AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("agent", agentId.Value);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}
