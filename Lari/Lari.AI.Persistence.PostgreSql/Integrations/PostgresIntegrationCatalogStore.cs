using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Integrations;

/// <summary>
/// PostgreSQL <see cref="IIntegrationCatalogStore"/> over <c>lari_api_tools</c>, <c>lari_mcp_servers</c> and
/// <c>lari_mcp_server_tools</c>. A tool or server is a JSONB document under the lookup columns. An exposed tool name is unique
/// per tenant (two tenants may expose the same name); the rows of <c>lari_mcp_server_tools</c> map a server's exposed tool names
/// to the server, so <see cref="FindMcpServerByToolNameAsync"/> is one indexed join. A record id belongs to one tenant: an upsert
/// that finds the id under another tenant throws <see cref="UnauthorizedAccessException"/>.
/// </summary>
public sealed class PostgresIntegrationCatalogStore : PostgresStoreBase, IIntegrationCatalogStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_api_tools (
            tool_id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            name TEXT NOT NULL,
            exposed_name TEXT NOT NULL,
            data JSONB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_api_tools_tenant_exposed ON lari_api_tools (tenant_id, exposed_name);
        CREATE INDEX IF NOT EXISTS ix_lari_api_tools_tenant_name ON lari_api_tools (tenant_id, name);
        CREATE TABLE IF NOT EXISTS lari_mcp_servers (
            server_id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            name TEXT NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_mcp_servers_tenant_name ON lari_mcp_servers (tenant_id, name);
        CREATE TABLE IF NOT EXISTS lari_mcp_server_tools (
            tenant_id TEXT NOT NULL,
            exposed_name TEXT NOT NULL,
            server_id UUID NOT NULL REFERENCES lari_mcp_servers (server_id) ON DELETE CASCADE,
            PRIMARY KEY (tenant_id, exposed_name)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_mcp_server_tools_server ON lari_mcp_server_tools (server_id);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_api_tools</c>, <c>lari_mcp_servers</c> and <c>lari_mcp_server_tools</c> tables and their indexes are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresIntegrationCatalogStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public async ValueTask<ApiToolRecord?> GetApiToolAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
        => await ReadOneAsync<ApiToolRecord>(
            "SELECT data FROM lari_api_tools WHERE tool_id = @id AND tenant_id = @tenant",
            [("id", id), ("tenant", tenantId)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Served by the unique <c>(tenant_id, exposed_name)</c> index.</remarks>
    public async ValueTask<ApiToolRecord?> FindApiToolByExposedNameAsync(
        string exposedName, string tenantId, CancellationToken cancellationToken = default)
        => await ReadOneAsync<ApiToolRecord>(
            "SELECT data FROM lari_api_tools WHERE exposed_name = @name AND tenant_id = @tenant",
            [("name", exposedName), ("tenant", tenantId)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Ordered by name with the <c>C</c> collation, then by id.</remarks>
    public async ValueTask<IReadOnlyList<ApiToolRecord>> ListApiToolsAsync(
        string tenantId, CancellationToken cancellationToken = default)
        => await ReadManyAsync<ApiToolRecord>(
            "SELECT data FROM lari_api_tools WHERE tenant_id = @tenant ORDER BY name COLLATE \"C\", tool_id",
            [("tenant", tenantId)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>An upsert on the tool id that only applies when the stored row has the same tenant.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="tool"/> is <c>null</c>.</exception>
    /// <exception cref="UnauthorizedAccessException">A tool with the same id belongs to another tenant.</exception>
    public async ValueTask UpsertApiToolAsync(ApiToolRecord tool, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_api_tools (tool_id, tenant_id, name, exposed_name, data)
            VALUES (@id, @tenant, @name, @exposed, @data)
            ON CONFLICT (tool_id) DO UPDATE
            SET name = EXCLUDED.name, exposed_name = EXCLUDED.exposed_name, data = EXCLUDED.data
            WHERE lari_api_tools.tenant_id = EXCLUDED.tenant_id
            """,
            connection);
        command.Parameters.AddWithValue("id", tool.Id);
        command.Parameters.AddWithValue("tenant", tool.TenantId);
        command.Parameters.AddWithValue("name", tool.Name);
        command.Parameters.AddWithValue("exposed", tool.ExposedName);
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(tool)));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new UnauthorizedAccessException("The tool belongs to another tenant and cannot be overwritten.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteApiToolAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
        => await ExecuteAsync(
            "DELETE FROM lari_api_tools WHERE tool_id = @id AND tenant_id = @tenant",
            [("id", id), ("tenant", tenantId)],
            cancellationToken) > 0;

    /// <inheritdoc />
    public async ValueTask<McpServerRecord?> GetMcpServerAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
        => await ReadOneAsync<McpServerRecord>(
            "SELECT data FROM lari_mcp_servers WHERE server_id = @id AND tenant_id = @tenant",
            [("id", id), ("tenant", tenantId)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>One join of <c>lari_mcp_server_tools</c> (tenant, exposed name) to <c>lari_mcp_servers</c>.</remarks>
    public async ValueTask<McpServerRecord?> FindMcpServerByToolNameAsync(
        string exposedToolName, string tenantId, CancellationToken cancellationToken = default)
        => await ReadOneAsync<McpServerRecord>(
            """
            SELECT s.data FROM lari_mcp_server_tools t
            JOIN lari_mcp_servers s ON s.server_id = t.server_id
            WHERE t.tenant_id = @tenant AND t.exposed_name = @name
            """,
            [("tenant", tenantId), ("name", exposedToolName)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Ordered by name with the <c>C</c> collation, then by id.</remarks>
    public async ValueTask<IReadOnlyList<McpServerRecord>> ListMcpServersAsync(
        string tenantId, CancellationToken cancellationToken = default)
        => await ReadManyAsync<McpServerRecord>(
            "SELECT data FROM lari_mcp_servers WHERE tenant_id = @tenant ORDER BY name COLLATE \"C\", server_id",
            [("tenant", tenantId)],
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// One transaction: upserts the server (only when the stored row has the same tenant), clears the server's rows in <c>lari_mcp_server_tools</c> and
    /// re-inserts one row per distinct exposed tool name. A name that another server of the tenant already maps keeps pointing at that server.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="server"/> is <c>null</c>.</exception>
    /// <exception cref="UnauthorizedAccessException">A server with the same id belongs to another tenant.</exception>
    public async ValueTask UpsertMcpServerAsync(McpServerRecord server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var upsert = new NpgsqlCommand(
            """
            INSERT INTO lari_mcp_servers (server_id, tenant_id, name, data)
            VALUES (@id, @tenant, @name, @data)
            ON CONFLICT (server_id) DO UPDATE SET name = EXCLUDED.name, data = EXCLUDED.data
            WHERE lari_mcp_servers.tenant_id = EXCLUDED.tenant_id
            """,
            connection, transaction))
        {
            upsert.Parameters.AddWithValue("id", server.Id);
            upsert.Parameters.AddWithValue("tenant", server.TenantId);
            upsert.Parameters.AddWithValue("name", server.Name);
            upsert.Parameters.Add(PostgresSql.Jsonb("data", Serialize(server)));
            if (await upsert.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                throw new UnauthorizedAccessException("The server belongs to another tenant and cannot be overwritten.");
            }
        }

        await using (var clear = new NpgsqlCommand(
            "DELETE FROM lari_mcp_server_tools WHERE server_id = @id", connection, transaction))
        {
            clear.Parameters.AddWithValue("id", server.Id);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        // A name that another server of the tenant already exposes keeps pointing at that server (the MongoDB store also
        // returned the first match); a name repeated inside this server is stored once.
        foreach (var exposedName in server.Tools.Select(tool => tool.ExposedName).Distinct(StringComparer.Ordinal))
        {
            await using var map = new NpgsqlCommand(
                """
                INSERT INTO lari_mcp_server_tools (tenant_id, exposed_name, server_id) VALUES (@tenant, @name, @id)
                ON CONFLICT (tenant_id, exposed_name) DO NOTHING
                """,
                connection, transaction);
            map.Parameters.AddWithValue("tenant", server.TenantId);
            map.Parameters.AddWithValue("name", exposedName);
            map.Parameters.AddWithValue("id", server.Id);
            await map.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The server's tool-name rows are removed with it by <c>ON DELETE CASCADE</c>.</remarks>
    public async ValueTask<bool> DeleteMcpServerAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
        // The tool-name rows go with the server (ON DELETE CASCADE).
        => await ExecuteAsync(
            "DELETE FROM lari_mcp_servers WHERE server_id = @id AND tenant_id = @tenant",
            [("id", id), ("tenant", tenantId)],
            cancellationToken) > 0;

    private async ValueTask<T?> ReadOneAsync<T>(
        string sql, (string Name, object Value)[] parameters, CancellationToken cancellationToken)
        where T : class
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync(cancellationToken) is string json ? Deserialize<T>(json) : null;
    }

    private async ValueTask<IReadOnlyList<T>> ReadManyAsync<T>(
        string sql, (string Name, object Value)[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Deserialize<T>(reader.GetString(0)));
        }

        return result;
    }

    private async ValueTask<int> ExecuteAsync(
        string sql, (string Name, object Value)[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
