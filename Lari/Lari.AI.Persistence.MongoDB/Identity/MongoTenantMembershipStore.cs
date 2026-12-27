using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// MongoDB-backed <see cref="ITenantMembershipStore"/> over <c>tenant_memberships</c>: one document per (user, tenant). User, tenant and
/// profile ids are trimmed and lower-cased before every lookup or write, and a blank id throws <see cref="ArgumentException"/>.
/// </summary>
public sealed class MongoTenantMembershipStore : ITenantMembershipStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<TenantMembership> _memberships;

    /// <summary>Binds the store to the <c>tenant_memberships</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoTenantMembershipStore(IMongoDatabase database)
    {
        _memberships = database.GetCollection<TenantMembership>("tenant_memberships");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique (user, tenant) index, single-field indexes on user and on tenant, and the multikey <c>ix_tenant_memberships_tenant_profileids</c> index on (tenant, profile ids) used by the per-profile queries.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _memberships.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<TenantMembership>(
                    Builders<TenantMembership>.IndexKeys.Ascending(value => value.UserId).Ascending(value => value.TenantId),
                    new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<TenantMembership>(
                    Builders<TenantMembership>.IndexKeys.Ascending(value => value.UserId)),
                new CreateIndexModel<TenantMembership>(
                    Builders<TenantMembership>.IndexKeys.Ascending(value => value.TenantId)),
                // Usage queries by profile (usage panel, delete guard, last administrator): the filter leads with TenantId, so this
                // multikey index applies (the (UserId, TenantId) index cannot, the query has no user).
                new CreateIndexModel<TenantMembership>(
                    Builders<TenantMembership>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.ProfileIds),
                    new CreateIndexOptions { Name = "ix_tenant_memberships_tenant_profileids" })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<TenantMembership?> GetAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
        => await _memberships.Find(value => value.UserId == NormalizePart(userId, nameof(userId)) && value.TenantId == NormalizePart(tenantId, nameof(tenantId))).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Sorted by tenant id; inactive memberships are skipped unless <paramref name="includeInactive"/> is <see langword="true"/>.</remarks>
    public async ValueTask<IReadOnlyList<TenantMembership>> ListByUserAsync(string userId, bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var filter = Builders<TenantMembership>.Filter.Eq(value => value.UserId, NormalizePart(userId, nameof(userId)));
        if (!includeInactive) filter &= Builders<TenantMembership>.Filter.Eq(value => value.IsActive, true);
        return await _memberships.Find(filter).SortBy(value => value.TenantId).ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Sorted by user id; inactive memberships are skipped unless <paramref name="includeInactive"/> is <see langword="true"/>.</remarks>
    public async ValueTask<IReadOnlyList<TenantMembership>> ListByTenantAsync(string tenantId, bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var filter = Builders<TenantMembership>.Filter.Eq(value => value.TenantId, NormalizePart(tenantId, nameof(tenantId)));
        if (!includeInactive) filter &= Builders<TenantMembership>.Filter.Eq(value => value.IsActive, true);
        return await _memberships.Find(filter).SortBy(value => value.UserId).ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<int> CountByTenantAsync(string tenantId, bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var filter = Builders<TenantMembership>.Filter.Eq(value => value.TenantId, NormalizePart(tenantId, nameof(tenantId)));
        if (!includeInactive) filter &= Builders<TenantMembership>.Filter.Eq(value => value.IsActive, true);
        return (int)await _memberships.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>One grouped query; every requested tenant (normalized, case-insensitive distinct) appears in the result, with 0 when it has no matching membership.</remarks>
    public async ValueTask<IReadOnlyDictionary<string, int>> CountByTenantsAsync(IReadOnlyCollection<string> tenantIds, bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var ids = tenantIds.Select(id => NormalizePart(id, nameof(tenantIds))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var counts = ids.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        if (ids.Length == 0) return counts;
        var filter = Builders<TenantMembership>.Filter.In(value => value.TenantId, ids);
        if (!includeInactive) filter &= Builders<TenantMembership>.Filter.Eq(value => value.IsActive, true);
        var groups = await _memberships.Aggregate()
            .Match(filter)
            .Group(value => value.TenantId, group => new { TenantId = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        foreach (var group in groups) counts[group.TenantId] = group.Count;
        return counts;
    }

    /// <inheritdoc/>
    /// <remarks>Memberships of the tenant that carry the profile id, sorted by user id; <paramref name="take"/> is clamped at 0 (an empty list).</remarks>
    public async ValueTask<IReadOnlyList<TenantMembership>> ListByProfileAsync(string tenantId, string profileId, int take, bool includeInactive = true, CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (take <= 0)
        {
            return [];
        }

        return await _memberships.Find(ByProfile(tenantId, profileId, includeInactive))
            .SortBy(value => value.UserId)
            .Limit(take)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<int> CountByProfileAsync(string tenantId, string profileId, bool includeInactive = true, CancellationToken cancellationToken = default)
        => (int)await _memberships.CountDocumentsAsync(ByProfile(tenantId, profileId, includeInactive), cancellationToken: cancellationToken);

    // TenantId first: the (TenantId, ProfileIds) multikey index serves the filter.
    private static FilterDefinition<TenantMembership> ByProfile(string tenantId, string profileId, bool includeInactive)
    {
        var filter = Builders<TenantMembership>.Filter.Eq(value => value.TenantId, NormalizePart(tenantId, nameof(tenantId)))
            & Builders<TenantMembership>.Filter.AnyEq(value => value.ProfileIds, NormalizePart(profileId, nameof(profileId)));
        return includeInactive ? filter : filter & Builders<TenantMembership>.Filter.Eq(value => value.IsActive, true);
    }

    /// <inheritdoc/>
    /// <remarks>Normalizes the membership (trimmed, de-duplicated roles, permissions and lower-cased profile ids), keeps the stored <c>CreatedAt</c> of an existing one, and replaces or inserts the document. Returns the saved value. The read and the write are separate operations.</remarks>
    public async ValueTask<TenantMembership> UpsertAsync(TenantMembership membership, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(membership);
        var current = await GetAsync(normalized.UserId, normalized.TenantId, cancellationToken);
        var saved = current is null ? normalized : normalized with { CreatedAt = current.CreatedAt };
        await _memberships.ReplaceOneAsync(value => value.UserId == saved.UserId && value.TenantId == saved.TenantId, saved, new ReplaceOptions { IsUpsert = true }, cancellationToken);
        return saved;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
        => (await _memberships.DeleteOneAsync(value => value.UserId == NormalizePart(userId, nameof(userId)) && value.TenantId == NormalizePart(tenantId, nameof(tenantId)), cancellationToken)).DeletedCount > 0;

    private static TenantMembership Normalize(TenantMembership value)
        => value with
        {
            UserId = NormalizePart(value.UserId, nameof(value.UserId)),
            TenantId = NormalizePart(value.TenantId, nameof(value.TenantId)),
            Roles = NormalizeValues(value.Roles),
            Permissions = NormalizeValues(value.Permissions),
            ProfileIds = NormalizeValues(value.ProfileIds).Select(id => id.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray()
        };

    private static IReadOnlyList<string> NormalizeValues(IReadOnlyList<string>? values)
        => (values ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string NormalizePart(string value, string parameterName)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", parameterName) : value.Trim().ToLowerInvariant();
}
