using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// MongoDB <see cref="IIntegrationCatalogStore"/> over the <c>api_tools</c> and <c>mcp_servers</c> collections. Every lookup,
/// listing and upsert is tenant-scoped (the tenant is part of each filter). The store only holds the collection handles, so one
/// instance is safe to share across threads. It also implements <see cref="IMongoCollectionMigration"/> to create its indexes at host startup.
/// </summary>
public sealed class MongoIntegrationCatalogStore : IIntegrationCatalogStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<ApiToolRecord> _apiTools;
    private readonly IMongoCollection<McpServerRecord> _mcpServers;

    /// <summary>Binds the <c>api_tools</c> and <c>mcp_servers</c> collections of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the integration catalog collections.</param>
    public MongoIntegrationCatalogStore(IMongoDatabase database)
    {
        _apiTools = database.GetCollection<ApiToolRecord>("api_tools");
        _mcpServers = database.GetCollection<McpServerRecord>("mcp_servers");
    }

    /// <summary>The unique index on the exposed name alone that earlier versions created; it blocked two tenants from exposing the same name.</summary>
    private const string LegacyExposedNameIndex = "ExposedName_1";

    /// <summary>
    /// Drops the legacy global unique <c>ExposedName_1</c> index on <c>api_tools</c> (ignored when the index or collection does not
    /// exist), then creates the indexes: <c>(TenantId, Name)</c> and unique <c>(TenantId, ExposedName)</c> on API tools;
    /// <c>(TenantId, Name)</c> and a multikey index on <c>Tools.ExposedName</c> on MCP servers.
    /// </summary>
    /// <param name="cancellationToken">Cancels the index calls.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await DropLegacyExposedNameIndexAsync(cancellationToken);
        await _apiTools.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<ApiToolRecord>(
                    Builders<ApiToolRecord>.IndexKeys
                        .Ascending(tool => tool.TenantId)
                        .Ascending(tool => tool.Name)),
                // Every lookup is tenant-scoped, so an exposed name is unique per tenant, not globally.
                new CreateIndexModel<ApiToolRecord>(
                    Builders<ApiToolRecord>.IndexKeys
                        .Ascending(tool => tool.TenantId)
                        .Ascending(tool => tool.ExposedName),
                    new CreateIndexOptions { Unique = true })
            ],
            cancellationToken);
        await _mcpServers.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<McpServerRecord>(
                    Builders<McpServerRecord>.IndexKeys
                        .Ascending(server => server.TenantId)
                        .Ascending(server => server.Name)),
                // FindMcpServerByToolNameAsync queried
                // the nested array field Tools.ExposedName with no supporting index
                // — a guaranteed collection scan on every tool-name lookup. Mongo
                // automatically builds this as a multikey index over the array.
                new CreateIndexModel<McpServerRecord>(
                    Builders<McpServerRecord>.IndexKeys
                        .Ascending("Tools.ExposedName"))
            ],
            cancellationToken);
    }

    private async Task DropLegacyExposedNameIndexAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _apiTools.Indexes.DropOneAsync(LegacyExposedNameIndex, cancellationToken);
        }
        catch (MongoCommandException exception) when (exception.CodeName is "IndexNotFound" or "NamespaceNotFound")
        {
            // A new database, or one that never had the old index.
        }
    }

    /// <inheritdoc />
    public async ValueTask<ApiToolRecord?> GetApiToolAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _apiTools.Find(tool =>
                tool.Id == id && tool.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Backed by the unique <c>(TenantId, ExposedName)</c> index.</remarks>
    public async ValueTask<ApiToolRecord?> FindApiToolByExposedNameAsync(
        string exposedName,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _apiTools.Find(tool =>
                tool.ExposedName == exposedName && tool.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Tools are returned sorted by <see cref="ApiToolRecord.Name"/>.</remarks>
    public async ValueTask<IReadOnlyList<ApiToolRecord>> ListApiToolsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _apiTools.Find(tool => tool.TenantId == tenantId)
            .SortBy(tool => tool.Name)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>A replace-with-upsert keyed on id and tenant; a record with the same id under another tenant does not match, so an insert is attempted instead.</remarks>
public async ValueTask UpsertApiToolAsync(
        ApiToolRecord tool,
        CancellationToken cancellationToken = default)
        => await _apiTools.ReplaceOneAsync(
            current =>
                current.Id == tool.Id
                && current.TenantId == tool.TenantId,
            tool,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> DeleteApiToolAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => (await _apiTools.DeleteOneAsync(
            tool => tool.Id == id && tool.TenantId == tenantId,
            cancellationToken)).DeletedCount > 0;

    /// <inheritdoc />
    public async ValueTask<McpServerRecord?> GetMcpServerAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _mcpServers.Find(server =>
                server.Id == id && server.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Matches any tool of the server's <c>Tools</c> array (the multikey <c>Tools.ExposedName</c> index serves it); when several servers match, the first one the query returns wins.</remarks>
    public async ValueTask<McpServerRecord?> FindMcpServerByToolNameAsync(
        string exposedToolName,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _mcpServers.Find(server =>
                server.TenantId == tenantId
                && server.Tools.Any(tool =>
                    tool.ExposedName == exposedToolName))
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Servers are returned sorted by <see cref="McpServerRecord.Name"/>.</remarks>
    public async ValueTask<IReadOnlyList<McpServerRecord>> ListMcpServersAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _mcpServers.Find(server => server.TenantId == tenantId)
            .SortBy(server => server.Name)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>A replace-with-upsert keyed on id and tenant; a record with the same id under another tenant does not match, so an insert is attempted instead.</remarks>
public async ValueTask UpsertMcpServerAsync(
        McpServerRecord server,
        CancellationToken cancellationToken = default)
        => await _mcpServers.ReplaceOneAsync(
            current =>
                current.Id == server.Id
                && current.TenantId == server.TenantId,
            server,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> DeleteMcpServerAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => (await _mcpServers.DeleteOneAsync(
            server => server.Id == id && server.TenantId == tenantId,
            cancellationToken)).DeletedCount > 0;
}
