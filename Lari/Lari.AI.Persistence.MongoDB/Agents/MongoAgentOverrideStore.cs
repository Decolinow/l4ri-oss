using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Agents;

/// <summary>
/// MongoDB-backed <see cref="IAgentOverrideStore"/> (collection <c>agent_overrides</c>): one document per tenant and host
/// agent. The tenant is normalized with <c>Trim().ToLowerInvariant()</c> in the key, so spellings that differ only by case
/// address one tenant; every query filters by that key, so a tenant never reads another tenant's customization.
/// </summary>
public sealed class MongoAgentOverrideStore : IAgentOverrideStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<AgentOverrideDocument> _overrides;

    /// <summary>Binds the store to the <c>agent_overrides</c> collection of <paramref name="database"/>; no I/O happens until a member is called.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoAgentOverrideStore(IMongoDatabase database)
    {
        _overrides = database.GetCollection<AgentOverrideDocument>("agent_overrides");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique compound index <c>tenant_agent</c> on (<c>TenantKey</c>, <c>AgentKey</c>).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _overrides.Indexes.CreateOneAsync(
            new CreateIndexModel<AgentOverrideDocument>(
                Builders<AgentOverrideDocument>.IndexKeys
                    .Ascending(document => document.TenantKey)
                    .Ascending(document => document.AgentKey),
                new CreateIndexOptions { Unique = true, Name = "tenant_agent" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<AgentOverride?> GetAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default)
    {
        var key = BuildKey(TenantKeyOf(tenantId), AgentKeyOf(agentId));
        var document = await _overrides.Find(value => value.Id == key).FirstOrDefaultAsync(cancellationToken);
        return document?.ToRecord();
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<AgentOverride>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenantKey = TenantKeyOf(tenantId);
        var documents = await _overrides.Find(value => value.TenantKey == tenantKey).ToListAsync(cancellationToken);
        return documents.Select(document => document.ToRecord()).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the whole document for the (tenant, agent) key, inserting it when absent; the stored value is a copy of <c>Fields</c>.</remarks>
    public async ValueTask UpsertAsync(AgentOverride value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var tenantKey = TenantKeyOf(value.TenantId);
        var agentKey = AgentKeyOf(value.AgentId);
        var key = BuildKey(tenantKey, agentKey);
        await _overrides.ReplaceOneAsync(
            document => document.Id == key,
            new AgentOverrideDocument
            {
                Id = key,
                TenantKey = tenantKey,
                AgentKey = agentKey,
                TenantId = value.TenantId,
                Fields = new Dictionary<string, string>(value.Fields),
                Revision = value.Revision,
                UpdatedAtUtc = value.UpdatedAt.UtcDateTime,
                UpdatedBy = value.UpdatedBy
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default)
    {
        var key = BuildKey(TenantKeyOf(tenantId), AgentKeyOf(agentId));
        var result = await _overrides.DeleteOneAsync(value => value.Id == key, cancellationToken);
        return result.DeletedCount > 0;
    }

    private static string TenantKeyOf(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static string AgentKeyOf(Guid agentId) => agentId.ToString("N");

    private static string BuildKey(string tenantKey, string agentKey) => $"{tenantKey}|{agentKey}";
}

internal sealed class AgentOverrideDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TenantKey { get; init; }

    public required string AgentKey { get; init; }

    public required string TenantId { get; init; }

    public required Dictionary<string, string> Fields { get; init; }

    public required int Revision { get; init; }

    public required DateTime UpdatedAtUtc { get; init; }

    public required string UpdatedBy { get; init; }

    public AgentOverride ToRecord() => new(
        TenantId,
        Guid.ParseExact(AgentKey, "N"),
        new Dictionary<string, string>(Fields),
        Revision,
        new DateTimeOffset(DateTime.SpecifyKind(UpdatedAtUtc, DateTimeKind.Utc)),
        UpdatedBy);
}
