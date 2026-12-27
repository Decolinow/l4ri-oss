using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// MongoDB-backed <see cref="IMemoryPolicyTemplateStore"/> (named memory
/// policy templates, collection <c>memory_policy_templates</c>). Tenant ids
/// are normalized with <c>Trim().ToLowerInvariant()</c>, so the same policy id
/// under two tenants stays two independent documents.
/// </summary>
public sealed class MongoMemoryPolicyTemplateStore : IMemoryPolicyTemplateStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MemoryPolicyTemplateDocument> _templates;

    /// <summary>Binds the <c>memory_policy_templates</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the policy template collection.</param>
    public MongoMemoryPolicyTemplateStore(IMongoDatabase database)
    {
        _templates = database.GetCollection<MemoryPolicyTemplateDocument>("memory_policy_templates");
    }

    /// <summary>Creates the non-unique <c>tenant_name</c> index on <c>(TenantKey, Name)</c> of <c>memory_policy_templates</c>.</summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _templates.Indexes.CreateOneAsync(
            new CreateIndexModel<MemoryPolicyTemplateDocument>(
                Builders<MemoryPolicyTemplateDocument>.IndexKeys
                    .Ascending(document => document.TenantKey)
                    .Ascending(document => document.Name),
                new CreateIndexOptions { Name = "tenant_name" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<MemoryPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = BuildKey(NormalizeTenant(tenantId), id);
        var document = await _templates
            .Find(value => value.Id == key)
            .FirstOrDefaultAsync(cancellationToken);
        return document?.Policy;
    }

    /// <inheritdoc />
    /// <remarks>Templates are returned sorted by name.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<IReadOnlyList<MemoryPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var tenantKey = NormalizeTenant(tenantId);
        var documents = await _templates
            .Find(value => value.TenantKey == tenantKey)
            .SortBy(value => value.Name)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.Policy).ToArray();
    }

    /// <inheritdoc />
    /// <remarks>The document id is the normalised tenant id plus the policy id, so the same policy id under another tenant is a separate document.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The policy tenant id or name is null, empty or whitespace.</exception>
    public async ValueTask UpsertAsync(
        MemoryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Name);
        var tenantKey = NormalizeTenant(policy.TenantId);
        var key = BuildKey(tenantKey, policy.Id);
        await _templates.ReplaceOneAsync(
            value => value.Id == key,
            new MemoryPolicyTemplateDocument
            {
                Id = key,
                TenantKey = tenantKey,
                Name = policy.Name,
                Policy = policy
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = BuildKey(NormalizeTenant(tenantId), id);
        var result = await _templates.DeleteOneAsync(value => value.Id == key, cancellationToken);
        return result.DeletedCount > 0;
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static string BuildKey(string tenantKey, Guid id) => $"{tenantKey}|{id:N}";
}

internal sealed class MemoryPolicyTemplateDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TenantKey { get; init; }

    public required string Name { get; init; }

    public required MemoryPolicy Policy { get; init; }
}

/// <summary>
/// MongoDB-backed <see cref="IMemoryRankingPolicyStore"/> (collection
/// <c>memory_ranking_policies</c>): one document per tenant policy and one per
/// agent override. An agent without an override receives the tenant policy, and
/// a tenant without a policy receives <see cref="MemoryRankingPolicy.CreateDefault"/>
/// (not written on read).
/// </summary>
public sealed class MongoMemoryRankingPolicyStore : IMemoryRankingPolicyStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MemoryRankingPolicyDocument> _policies;

    /// <summary>Binds the <c>memory_ranking_policies</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the ranking policy collection.</param>
    public MongoMemoryRankingPolicyStore(IMongoDatabase database)
    {
        _policies = database.GetCollection<MemoryRankingPolicyDocument>("memory_ranking_policies");
    }

    /// <summary>Creates the unique <c>tenant_agent</c> index on <c>(TenantKey, AgentKey)</c> of <c>memory_ranking_policies</c>; the tenant-wide policy has an empty agent key.</summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _policies.Indexes.CreateOneAsync(
            new CreateIndexModel<MemoryRankingPolicyDocument>(
                Builders<MemoryRankingPolicyDocument>.IndexKeys
                    .Ascending(document => document.TenantKey)
                    .Ascending(document => document.AgentKey),
                new CreateIndexOptions { Unique = true, Name = "tenant_agent" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async Task<MemoryRankingPolicy> GetAsync(
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var tenantKey = NormalizeTenant(tenantId);
        if (agentId is not null)
        {
            var scopedKey = BuildKey(tenantKey, agentId);
            var scoped = await _policies
                .Find(value => value.Id == scopedKey)
                .FirstOrDefaultAsync(cancellationToken);
            if (scoped is not null)
            {
                return scoped.Policy;
            }
        }

        var tenantDocumentKey = BuildKey(tenantKey, agentId: null);
        var tenantPolicy = await _policies
            .Find(value => value.Id == tenantDocumentKey)
            .FirstOrDefaultAsync(cancellationToken);
        return tenantPolicy?.Policy ?? MemoryRankingPolicy.CreateDefault(tenantId);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The policy tenant id is null, empty or whitespace.</exception>
    public async Task UpsertAsync(
        MemoryRankingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        var tenantKey = NormalizeTenant(policy.TenantId);
        var key = BuildKey(tenantKey, policy.AgentId);
        await _policies.ReplaceOneAsync(
            value => value.Id == key,
            new MemoryRankingPolicyDocument
            {
                Id = key,
                TenantKey = tenantKey,
                AgentKey = AgentKey(policy.AgentId),
                Policy = policy
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string tenantId, AgentId agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = BuildKey(NormalizeTenant(tenantId), agentId);
        await _policies.DeleteOneAsync(value => value.Id == key, cancellationToken);
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static string AgentKey(AgentId? agentId) => agentId is null ? string.Empty : agentId.Value.ToString("N");

    private static string BuildKey(string tenantKey, AgentId? agentId)
        => agentId is null ? tenantKey : $"{tenantKey}|{agentId.Value:N}";
}

internal sealed class MemoryRankingPolicyDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TenantKey { get; init; }

    public required string AgentKey { get; init; }

    public required MemoryRankingPolicy Policy { get; init; }
}
