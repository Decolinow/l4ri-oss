using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Placeholders;

/// <summary>
/// MongoDB-backed <see cref="IPlaceholderRegistry"/> over <c>placeholders</c>. A definition with an empty tenant id is global; a tenant
/// definition with the same name (case-insensitive when merging) overrides the global one for that tenant.
/// </summary>
public sealed class MongoPlaceholderRegistry : IPlaceholderRegistry, IMongoCollectionMigration
{
    private readonly IMongoCollection<PlaceholderDefinition> _placeholders;

    /// <summary>Binds the registry to the <c>placeholders</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoPlaceholderRegistry(IMongoDatabase database)
    {
        _placeholders = database.GetCollection<PlaceholderDefinition>("placeholders");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant id, name).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _placeholders.Indexes.CreateOneAsync(
            new CreateIndexModel<PlaceholderDefinition>(
                Builders<PlaceholderDefinition>.IndexKeys
                    .Ascending(p => p.TenantId)
                    .Ascending(p => p.Name),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Global definitions merged with the tenant's own by name (case-insensitive); a tenant definition wins. The result is in no defined order and the tenant query is skipped when <paramref name="tenantId"/> is empty.</remarks>
    public async ValueTask<IReadOnlyList<PlaceholderDefinition>> ListAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, PlaceholderDefinition>(StringComparer.OrdinalIgnoreCase);

        var global = await _placeholders.Find(p => p.TenantId == string.Empty)
            .ToListAsync(cancellationToken);
        foreach (var definition in global)
        {
            merged[definition.Name] = definition;
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            var tenantScoped = await _placeholders.Find(p => p.TenantId == tenantId)
                .ToListAsync(cancellationToken);
            foreach (var definition in tenantScoped)
            {
                merged[definition.Name] = definition;
            }
        }

        return merged.Values.ToList();
    }

    /// <inheritdoc/>
    /// <remarks>Looks up the tenant's definition first and falls back to the global one; the name is matched exactly as stored.</remarks>
    public async ValueTask<PlaceholderDefinition?> GetAsync(
        string name, string tenantId, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(tenantId))
        {
            var tenantScoped = await _placeholders
                .Find(p => p.TenantId == tenantId && p.Name == name)
                .FirstOrDefaultAsync(cancellationToken);
            if (tenantScoped is not null)
            {
                return tenantScoped;
            }
        }

        return await _placeholders
            .Find(p => p.TenantId == string.Empty && p.Name == name)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Validates the definition with <c>PlaceholderValidation.EnsureValid</c> (which throws for an invalid one) and replaces the (tenant, name) document, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        PlaceholderDefinition definition, CancellationToken cancellationToken = default)
    {
        PlaceholderValidation.EnsureValid(definition);
        await _placeholders.ReplaceOneAsync(
            current => current.TenantId == definition.TenantId && current.Name == definition.Name,
            definition,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes only the definition of exactly that tenant (pass an empty tenant id for a global one).</remarks>
    public async ValueTask<bool> RemoveAsync(
        string name, string tenantId, CancellationToken cancellationToken = default)
    {
        var result = await _placeholders.DeleteOneAsync(
            p => p.TenantId == tenantId && p.Name == name,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}
