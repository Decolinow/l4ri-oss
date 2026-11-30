using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Prompts;

/// <summary>
/// MongoDB-backed <see cref="IPromptCatalog"/> over <c>prompts</c>. A prompt with an empty tenant id is shared by all tenants; a tenant
/// prompt with the same key overrides it for that tenant.
/// </summary>
public sealed class MongoPromptCatalog : IPromptCatalog, IMongoCollectionMigration
{
    private readonly IMongoCollection<PromptDefinition> _prompts;

    /// <summary>Binds the catalog to the <c>prompts</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoPromptCatalog(IMongoDatabase database)
    {
        _prompts = database.GetCollection<PromptDefinition>("prompts");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant id, key) and a second non-unique index on (tenant id, owner module, key).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _prompts.Indexes.CreateOneAsync(
            new CreateIndexModel<PromptDefinition>(
                Builders<PromptDefinition>.IndexKeys
                    .Ascending(prompt => prompt.TenantId)
                    .Ascending(prompt => prompt.Key),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);

        await _prompts.Indexes.CreateOneAsync(
            new CreateIndexModel<PromptDefinition>(
                Builders<PromptDefinition>.IndexKeys
                    .Ascending(prompt => prompt.TenantId)
                    .Ascending(prompt => prompt.OwnerModule)
                    .Ascending(prompt => prompt.Key)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Shared prompts merged with the tenant's own by key (case-insensitive), the tenant one winning, ordered by key. <paramref name="ownerModule"/> restricts both sets to that owner when given.</remarks>
    public async ValueTask<IReadOnlyList<PromptDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default)
    {
        var filter = ownerModule is null
            ? Builders<PromptDefinition>.Filter.Empty
            : Builders<PromptDefinition>.Filter.Eq(prompt => prompt.OwnerModule, ownerModule);
        var merged = new Dictionary<string, PromptDefinition>(StringComparer.OrdinalIgnoreCase);

        var shared = await _prompts.Find(
                Builders<PromptDefinition>.Filter.And(
                    filter,
                    Builders<PromptDefinition>.Filter.Eq(prompt => prompt.TenantId, string.Empty)))
            .ToListAsync(cancellationToken);
        foreach (var prompt in shared)
        {
            merged[prompt.Key] = prompt;
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            var tenantPrompts = await _prompts.Find(
                    Builders<PromptDefinition>.Filter.And(
                        filter,
                        Builders<PromptDefinition>.Filter.Eq(prompt => prompt.TenantId, tenantId)))
                .ToListAsync(cancellationToken);
            foreach (var prompt in tenantPrompts)
            {
                merged[prompt.Key] = prompt;
            }
        }

        return merged.Values.OrderBy(prompt => prompt.Key, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>The key is trimmed and lower-cased; the tenant's prompt is returned first, then the shared one.</remarks>
    public async ValueTask<PromptDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        key = key.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(tenantId))
        {
            var tenantPrompt = await _prompts.Find(
                    Builders<PromptDefinition>.Filter.And(
                        Builders<PromptDefinition>.Filter.Eq(prompt => prompt.TenantId, tenantId),
                        Builders<PromptDefinition>.Filter.Eq(prompt => prompt.Key, key)))
                .FirstOrDefaultAsync(cancellationToken);
            if (tenantPrompt is not null)
            {
                return tenantPrompt;
            }
        }

        return await _prompts.Find(
                Builders<PromptDefinition>.Filter.And(
                    Builders<PromptDefinition>.Filter.Eq(prompt => prompt.TenantId, string.Empty),
                    Builders<PromptDefinition>.Filter.Eq(prompt => prompt.Key, key)))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Validates the prompt with <c>PromptValidation.EnsureValid</c> (which throws for an invalid one) and replaces the (tenant, key) document, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        PromptDefinition prompt,
        CancellationToken cancellationToken = default)
    {
        PromptValidation.EnsureValid(prompt);
        await _prompts.ReplaceOneAsync(
            current => current.TenantId == prompt.TenantId && current.Key == prompt.Key,
            prompt,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The key is trimmed and lower-cased; deletes only the prompt of exactly that tenant (an empty tenant id addresses a shared prompt).</remarks>
    public async ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        key = key.Trim().ToLowerInvariant();
        var result = await _prompts.DeleteOneAsync(
            prompt => prompt.TenantId == tenantId && prompt.Key == key,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}
