using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Agents;

/// <summary>
/// MongoDB-backed <see cref="IMutableAgentRegistry"/>. Every registered version is one document in <c>agentVersions</c>
/// (storage id <c>{agentId:N}:{versionId:N}</c>), so several versions of an agent coexist. Reads fall back to the legacy
/// <c>agents</c> collection, where older installations stored the <see cref="AgentDefinition"/> directly, and a tenant sees
/// its own agents plus system-shared ones (empty tenant id).
/// </summary>
public sealed class MongoAgentRegistry : IMutableAgentRegistry, IAgentVersionHistory, IMongoCollectionMigration
{
    private readonly IMongoCollection<AgentDefinition> _legacyAgents;
    private readonly IMongoCollection<MongoAgentVersion> _agentVersions;

    /// <summary>Binds the store to the <c>agentVersions</c> collection and the read-only legacy <c>agents</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoAgentRegistry(IMongoDatabase database)
    {
        // Existing installations stored AgentDefinition directly. MongoDB's Id
        // convention mapped AgentDefinition.Id to _id, which prevented a second
        // version of the same agent from being inserted. Keep that collection
        // readable while all new versions use a storage-specific document.
        _legacyAgents = database.GetCollection<AgentDefinition>("agents");
        _agentVersions = database.GetCollection<MongoAgentVersion>("agentVersions");
    }

    /// <inheritdoc/>
    /// <remarks>Creates non-unique indexes on <c>agentVersions</c>: (agent id, creation time descending) and (tenant id, agent id).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var latestVersionIndex = Builders<MongoAgentVersion>.IndexKeys
            .Ascending(document => document.Agent.Id)
            .Descending(document => document.Agent.CreatedAt);
        var tenantIndex = Builders<MongoAgentVersion>.IndexKeys
            .Ascending(document => document.Agent.TenantId)
            .Ascending(document => document.Agent.Id);

        await _agentVersions.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<MongoAgentVersion>(latestVersionIndex),
                new CreateIndexModel<MongoAgentVersion>(tenantIndex)
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns the newest matching version (by <c>CreatedAt</c>) from <c>agentVersions</c>, or from the legacy collection when none exists there. Agents of other tenants are filtered in the query.</remarks>
    public async ValueTask<AgentDefinition?> GetAsync(
        AgentId agentId,
        string tenantId,
        AgentVersionId? versionId = null,
        CancellationToken cancellationToken = default)
    {
        // Visible to the caller's tenant: owned by it, or system-shared (empty TenantId). Other tenants' agents are
        // filtered in the query, so they are never read.
        var versionFilter = Builders<MongoAgentVersion>.Filter.And(
            Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.Id, agentId),
            Builders<MongoAgentVersion>.Filter.Or(
                Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.TenantId, tenantId),
                Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.TenantId, string.Empty)));
        if (versionId is not null)
        {
            versionFilter &= Builders<MongoAgentVersion>.Filter.Eq(
                document => document.Agent.VersionId,
                versionId);
        }

        var current = await _agentVersions
            .Find(versionFilter)
            .SortByDescending(document => document.Agent.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (current is not null)
        {
            return current.Agent;
        }

        var legacyFilter = Builders<AgentDefinition>.Filter.And(
            Builders<AgentDefinition>.Filter.Eq(agent => agent.Id, agentId),
            Builders<AgentDefinition>.Filter.Or(
                Builders<AgentDefinition>.Filter.Eq(agent => agent.TenantId, tenantId),
                Builders<AgentDefinition>.Filter.Eq(agent => agent.TenantId, string.Empty)));
        if (versionId is not null)
        {
            legacyFilter &= Builders<AgentDefinition>.Filter.Eq(
                agent => agent.VersionId,
                versionId);
        }

        return await _legacyAgents
            .Find(legacyFilter)
            .SortByDescending(agent => agent.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Merges both collections and returns only the newest version of each agent, ordered newest first.</remarks>
    public async ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var versionFilter = Builders<MongoAgentVersion>.Filter.Or(
            Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.TenantId, tenantId),
            Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.TenantId, string.Empty));
        // The server keeps one document per agent, so older versions never cross the wire. The sort follows the
        // (agent id, creation time) index.
        var versionDocuments = await _agentVersions
            .Aggregate(new AggregateOptions { AllowDiskUse = true })
            .Match(versionFilter)
            .Sort(Builders<MongoAgentVersion>.Sort
                .Ascending(document => document.Agent.Id)
                .Descending(document => document.Agent.CreatedAt))
            .Group(document => document.Agent.Id, group => new { Latest = group.First() })
            .ToListAsync(cancellationToken);

        var legacyFilter = Builders<AgentDefinition>.Filter.Or(
            Builders<AgentDefinition>.Filter.Eq(agent => agent.TenantId, tenantId),
            Builders<AgentDefinition>.Filter.Eq(agent => agent.TenantId, string.Empty));
        var legacyAgents = await _legacyAgents
            .Find(legacyFilter)
            .ToListAsync(cancellationToken);

        return versionDocuments
            .Select(document => document.Latest.Agent)
            .Concat(legacyAgents)
            .OrderByDescending(agent => agent.CreatedAt)
            .GroupBy(agent => agent.Id.Value)
            .Select(group => group.First())
            .ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<MongoAgentVersion>.Filter.And(
            Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.Id, agentId),
            Builders<MongoAgentVersion>.Filter.Or(
                Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.TenantId, tenantId),
                Builders<MongoAgentVersion>.Filter.Eq(document => document.Agent.TenantId, string.Empty)));
        var versions = await _agentVersions
            .Find(filter)
            .SortByDescending(document => document.Agent.CreatedAt)
            .ToListAsync(cancellationToken);
        var legacy = await _legacyAgents
            .Find(agent => agent.Id == agentId && (agent.TenantId == tenantId || agent.TenantId == string.Empty))
            .ToListAsync(cancellationToken);
        return versions.Select(document => document.Agent)
            .Concat(legacy)
            .GroupBy(agent => agent.VersionId.Value)
            .Select(group => group.First())
            .OrderByDescending(agent => agent.CreatedAt)
            .ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Upserts the version document keyed by agent id and version id, so registering the same version again replaces it.</remarks>
    public async ValueTask RegisterAsync(
        AgentDefinition agent,
        CancellationToken cancellationToken = default)
    {
        var document = MongoAgentVersion.FromAgent(agent);
        await _agentVersions.ReplaceOneAsync(
            candidate => candidate.StorageId == document.StorageId,
            document,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes every version of the agent that belongs to exactly <paramref name="tenantId"/> in both collections; system-shared agents are not touched.</remarks>
    public async ValueTask<bool> DeleteAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var versionsResult = await _agentVersions.DeleteManyAsync(
            document =>
                document.Agent.Id == agentId
                && document.Agent.TenantId == tenantId,
            cancellationToken);
        var legacyResult = await _legacyAgents.DeleteManyAsync(
            agent => agent.Id == agentId && agent.TenantId == tenantId,
            cancellationToken);

        return versionsResult.DeletedCount + legacyResult.DeletedCount > 0;
    }

    private sealed record MongoAgentVersion
    {
        [BsonId]
        public required string StorageId { get; init; }

        public required AgentDefinition Agent { get; init; }

        public static MongoAgentVersion FromAgent(AgentDefinition agent) =>
            new()
            {
                StorageId = $"{agent.Id.Value:N}:{agent.VersionId.Value:N}",
                Agent = agent
            };
    }
}
