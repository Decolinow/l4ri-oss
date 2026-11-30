using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// MongoDB <see cref="IAccessProfileStore"/> (collection <c>access_profile_definitions</c>; the collection <c>access_profiles</c> already holds the user accounts). Every filter leads with <c>TenantId</c>, so the two
/// unique indexes (<c>TenantId, Id</c> and <c>TenantId, NameKey</c>) serve the list and every lookup; the unique indexes arbitrate ids
/// and names, and a replace is a conditional <c>ReplaceOne</c> on <c>{TenantId, Id, Version}</c>.
/// </summary>
public sealed class MongoAccessProfileStore : IAccessProfileStore, IMongoCollectionMigration
{
    internal const string CollectionName = "access_profile_definitions";
    internal const string NameIndexName = "ux_access_profile_definitions_tenant_namekey";
    internal const string IdIndexName = "ux_access_profile_definitions_tenant_id";

    private const int DuplicateKeyCode = 11000;

    private readonly IMongoCollection<AccessProfile> _profiles;

    /// <summary>Binds the store to the <c>access_profile_definitions</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoAccessProfileStore(IMongoDatabase database)
    {
        _profiles = database.GetCollection<AccessProfile>(CollectionName);
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique indexes <c>ux_access_profile_definitions_tenant_id</c> on (tenant, id) and <c>ux_access_profile_definitions_tenant_namekey</c> on (tenant, name key).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _profiles.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<AccessProfile>(
                    Builders<AccessProfile>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.Id),
                    new CreateIndexOptions { Unique = true, Name = IdIndexName }),
                new CreateIndexModel<AccessProfile>(
                    Builders<AccessProfile>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.NameKey),
                    new CreateIndexOptions { Unique = true, Name = NameIndexName })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The tenant id is trimmed and lower-cased; throws <see cref="ArgumentException"/> when it is blank. Sorted by name key, then id.</remarks>
    public async ValueTask<IReadOnlyList<AccessProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        return await _profiles.Find(value => value.TenantId == tenant)
            .SortBy(value => value.NameKey).ThenBy(value => value.Id)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The tenant id and profile id are normalized before the lookup; throws <see cref="ArgumentException"/> when the tenant id is blank.</remarks>
    public async ValueTask<AccessProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var key = AccessProfileRules.NormalizeId(id);
        return await _profiles.Find(value => value.TenantId == tenant && value.Id == key).FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Normalizes the profile (ids, name key, permissions, <c>BuiltIn</c> forced to false) and inserts it with <c>Version</c> 1. A duplicate key is reported as <c>NameTaken</c> or <c>IdTaken</c> depending on which unique index rejected it.</remarks>
    public async ValueTask<AccessProfileWriteResult> CreateAsync(AccessProfile profile, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(profile) with { Version = 1 };
        try
        {
            await _profiles.InsertOneAsync(normalized, cancellationToken: cancellationToken);
            return new AccessProfileWriteResult(AccessProfileWriteStatus.Created, normalized);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Code == DuplicateKeyCode)
        {
            return new AccessProfileWriteResult(StatusOfDuplicate(exception.WriteError.Message), null);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Optimistic replace: <c>NotFound</c> when absent, <c>VersionConflict</c> (with the current profile) when the stored version differs from <paramref name="expectedVersion"/> or the write loses a race, <c>NameTaken</c> on a duplicate name key. On success the version is incremented and the creation audit fields are kept.</remarks>
    public async ValueTask<AccessProfileWriteResult> ReplaceAsync(
        AccessProfile profile,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(profile);
        var current = await GetAsync(normalized.TenantId, normalized.Id, cancellationToken);
        if (current is null)
        {
            return new AccessProfileWriteResult(AccessProfileWriteStatus.NotFound, null);
        }

        if (current.Version != expectedVersion)
        {
            return new AccessProfileWriteResult(AccessProfileWriteStatus.VersionConflict, current);
        }

        var saved = normalized with
        {
            Version = expectedVersion + 1,
            CreatedAt = current.CreatedAt,
            CreatedBy = current.CreatedBy
        };
        try
        {
            var result = await _profiles.ReplaceOneAsync(
                value => value.TenantId == saved.TenantId && value.Id == saved.Id && value.Version == expectedVersion,
                saved,
                cancellationToken: cancellationToken);
            if (result.MatchedCount > 0)
            {
                return new AccessProfileWriteResult(AccessProfileWriteStatus.Replaced, saved);
            }
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Code == DuplicateKeyCode)
        {
            return new AccessProfileWriteResult(AccessProfileWriteStatus.NameTaken, null);
        }

        // Lost the race: somebody replaced or deleted the profile between the read and the write.
        var latest = await GetAsync(normalized.TenantId, normalized.Id, cancellationToken);
        return latest is null
            ? new AccessProfileWriteResult(AccessProfileWriteStatus.NotFound, null)
            : new AccessProfileWriteResult(AccessProfileWriteStatus.VersionConflict, latest);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var key = AccessProfileRules.NormalizeId(id);
        return (await _profiles.DeleteOneAsync(value => value.TenantId == tenant && value.Id == key, cancellationToken)).DeletedCount > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        return (int)await _profiles.CountDocumentsAsync(value => value.TenantId == tenant, cancellationToken: cancellationToken);
    }

    private static AccessProfileWriteStatus StatusOfDuplicate(string? message)
        => message is not null && message.Contains(NameIndexName, StringComparison.Ordinal)
            ? AccessProfileWriteStatus.NameTaken
            : AccessProfileWriteStatus.IdTaken;

    private static AccessProfile Normalize(AccessProfile profile)
        => profile with
        {
            Id = AccessProfileRules.NormalizeId(profile.Id),
            TenantId = Tenant(profile.TenantId),
            NameKey = AccessProfileRules.NameKey(profile.Name),
            Permissions = AccessProfileRules.NormalizePermissions(profile.Permissions),
            BuiltIn = false
        };

    private static string Tenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}
