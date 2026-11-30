using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Skills;

/// <summary>
/// MongoDB-backed <see cref="ISkillCatalog"/> over <c>skills</c>. A skill with an empty tenant id is shared by all tenants; a tenant
/// skill with the same key overrides it for that tenant.
/// </summary>
public sealed class MongoSkillCatalog : ISkillCatalog, IMongoCollectionMigration
{
    private readonly IMongoCollection<SkillDefinition> _skills;

    /// <summary>Binds the catalog to the <c>skills</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoSkillCatalog(IMongoDatabase database)
    {
        _skills = database.GetCollection<SkillDefinition>("skills");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant id, key) and a second non-unique index on (tenant id, owner module, key).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _skills.Indexes.CreateOneAsync(
            new CreateIndexModel<SkillDefinition>(
                Builders<SkillDefinition>.IndexKeys
                    .Ascending(skill => skill.TenantId)
                    .Ascending(skill => skill.Key),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);

        await _skills.Indexes.CreateOneAsync(
            new CreateIndexModel<SkillDefinition>(
                Builders<SkillDefinition>.IndexKeys
                    .Ascending(skill => skill.TenantId)
                    .Ascending(skill => skill.OwnerModule)
                    .Ascending(skill => skill.Key)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Shared skills merged with the tenant's own by key (case-insensitive), the tenant one winning, ordered by key. <paramref name="ownerModule"/> restricts both sets to that owner when given.</remarks>
    public async ValueTask<IReadOnlyList<SkillDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default)
    {
        var filter = ownerModule is null
            ? Builders<SkillDefinition>.Filter.Empty
            : Builders<SkillDefinition>.Filter.Eq(skill => skill.OwnerModule, ownerModule);
        var merged = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);

        var shared = await _skills.Find(
                Builders<SkillDefinition>.Filter.And(
                    filter,
                    Builders<SkillDefinition>.Filter.Eq(skill => skill.TenantId, string.Empty)))
            .ToListAsync(cancellationToken);
        foreach (var skill in shared)
        {
            merged[skill.Key] = skill;
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            var tenantSkills = await _skills.Find(
                    Builders<SkillDefinition>.Filter.And(
                        filter,
                        Builders<SkillDefinition>.Filter.Eq(skill => skill.TenantId, tenantId)))
                .ToListAsync(cancellationToken);
            foreach (var skill in tenantSkills)
            {
                merged[skill.Key] = skill;
            }
        }

        return merged.Values.OrderBy(skill => skill.Key, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>The key is trimmed and lower-cased; the tenant's skill is returned first, then the shared one.</remarks>
    public async ValueTask<SkillDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        key = key.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(tenantId))
        {
            var tenantSkill = await _skills.Find(
                    Builders<SkillDefinition>.Filter.And(
                        Builders<SkillDefinition>.Filter.Eq(skill => skill.TenantId, tenantId),
                        Builders<SkillDefinition>.Filter.Eq(skill => skill.Key, key)))
                .FirstOrDefaultAsync(cancellationToken);
            if (tenantSkill is not null)
            {
                return tenantSkill;
            }
        }

        return await _skills.Find(
                Builders<SkillDefinition>.Filter.And(
                    Builders<SkillDefinition>.Filter.Eq(skill => skill.TenantId, string.Empty),
                    Builders<SkillDefinition>.Filter.Eq(skill => skill.Key, key)))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Validates the skill with <c>SkillValidation.EnsureValid</c> (which throws for an invalid one) and replaces the (tenant, key) document, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        SkillDefinition skill,
        CancellationToken cancellationToken = default)
    {
        SkillValidation.EnsureValid(skill);
        await _skills.ReplaceOneAsync(
            current => current.TenantId == skill.TenantId && current.Key == skill.Key,
            skill,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The key is trimmed and lower-cased; deletes only the skill of exactly that tenant (an empty tenant id addresses a shared skill).</remarks>
    public async ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        key = key.Trim().ToLowerInvariant();
        var result = await _skills.DeleteOneAsync(
            skill => skill.TenantId == tenantId && skill.Key == key,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}
