using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// MongoDB-backed <see cref="ITenantStore"/> over <c>tenants</c>. Tenant ids are trimmed and lower-cased; a partial unique index on
/// <c>IsFirst</c> guarantees there is at most one first tenant, and that tenant can be neither suspended nor deleted.
/// </summary>
public sealed class MongoTenantStore : ITenantStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<Tenant> _tenants;

    /// <summary>Binds the store to the <c>tenants</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoTenantStore(IMongoDatabase database)
    {
        _tenants = database.GetCollection<Tenant>("tenants");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a unique index on <c>IsFirst</c> restricted (partial filter) to documents where it is <see langword="true"/>.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _tenants.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<Tenant>(
                    Builders<Tenant>.IndexKeys.Ascending(tenant => tenant.IsFirst),
                    new CreateIndexOptions<Tenant>
                    {
                        Unique = true,
                        PartialFilterExpression = Builders<Tenant>.Filter.Eq(tenant => tenant.IsFirst, true)
                    })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => await _tenants.Find(tenant => tenant.Id == NormalizeTenantId(tenantId))
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Deleted tenants are skipped unless <paramref name="includeDeleted"/> is <see langword="true"/>; the first tenant comes first, then by display name.</remarks>
    public async ValueTask<IReadOnlyList<Tenant>> ListAsync(
        bool includeDeleted = false,
        CancellationToken cancellationToken = default)
    {
        var filter = includeDeleted
            ? Builders<Tenant>.Filter.Empty
            : Builders<Tenant>.Filter.Ne(tenant => tenant.Status, TenantStatus.Deleted);
        return await _tenants.Find(filter)
            .SortByDescending(tenant => tenant.IsFirst)
            .ThenBy(tenant => tenant.DisplayName)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="InvalidOperationException"/> when the id already exists and <see cref="ArgumentException"/> when the display name is blank.</remarks>
    public async ValueTask<Tenant> CreateAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(tenant);
        try
        {
            await _tenants.InsertOneAsync(normalized, cancellationToken: cancellationToken);
            return normalized;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Code == 11000)
        {
            throw new InvalidOperationException($"Tenant '{normalized.Id}' already exists.", exception);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the stored tenant. Throws <see cref="KeyNotFoundException"/> when it does not exist and <see cref="InvalidOperationException"/> when the first-tenant marker would change or the first tenant would leave the active status.</remarks>
    public async ValueTask<Tenant> UpdateAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(tenant);
        var current = await GetAsync(normalized.Id, cancellationToken)
            ?? throw new KeyNotFoundException($"Tenant '{normalized.Id}' was not found.");
        if (current.IsFirst != normalized.IsFirst)
            throw new InvalidOperationException("The first tenant marker cannot be changed.");
        if (current.IsFirst && normalized.Status != TenantStatus.Active)
            throw new InvalidOperationException("The first tenant cannot be suspended or deleted.");
        await _tenants.ReplaceOneAsync(value => value.Id == normalized.Id, normalized, cancellationToken: cancellationToken);
        return normalized;
    }

    /// <inheritdoc/>
    /// <remarks>Marks the tenant as deleted (the document is kept) and stamps <c>UpdatedAt</c> with one conditional update of those two fields, so a concurrent change to the other fields is not overwritten; returns <see langword="false"/> when it does not exist. Throws <see cref="InvalidOperationException"/> for the first tenant.</remarks>
    public async ValueTask<bool> SoftDeleteAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var id = NormalizeTenantId(tenantId);
        var result = await _tenants.UpdateOneAsync(
            value => value.Id == id && !value.IsFirst,
            Builders<Tenant>.Update.Set(value => value.Status, TenantStatus.Deleted).Set(value => value.UpdatedAt, DateTimeOffset.UtcNow),
            cancellationToken: cancellationToken);
        if (result.MatchedCount > 0) return true;

        // Nothing matched: the tenant is the first one (refused) or does not exist.
        if (await GetAsync(id, cancellationToken) is null) return false;
        throw new InvalidOperationException("The first tenant cannot be deleted.");
    }

    private static Tenant Normalize(Tenant tenant)
        => string.IsNullOrWhiteSpace(tenant.DisplayName)
            ? throw new ArgumentException("Tenant display name is required.", nameof(tenant))
            : tenant with { Id = NormalizeTenantId(tenant.Id), DisplayName = tenant.DisplayName.Trim() };

    private static string NormalizeTenantId(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}

/// <summary>
/// MongoDB-backed <see cref="IGlobalSystemSettingsStore"/> over <c>global_system_settings</c>: a single document with the fixed id
/// <c>global</c> (the unique <c>_id</c> index is the only index needed).
/// </summary>
public sealed class MongoGlobalSystemSettingsStore : IGlobalSystemSettingsStore
{
    private sealed record Document(string Id, GlobalSystemSettings Settings);
    private readonly IMongoCollection<Document> _settings;

    /// <summary>Binds the store to the <c>global_system_settings</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoGlobalSystemSettingsStore(IMongoDatabase database)
    {
        _settings = database.GetCollection<Document>("global_system_settings");
        // `Document.Id` maps to MongoDB `_id` by convention. MongoDB always
        // creates a unique `_id` index automatically, so no extra index is
        // needed here.
    }

    /// <inheritdoc/>
    /// <remarks>Returns <c>GlobalSystemSettings.CreateDefault()</c> (not persisted) when nothing is stored.</remarks>
    public async ValueTask<GlobalSystemSettings> GetAsync(CancellationToken cancellationToken = default)
        => (await _settings.Find(document => document.Id == "global")
            .FirstOrDefaultAsync(cancellationToken))?.Settings
            ?? GlobalSystemSettings.CreateDefault();

    /// <inheritdoc/>
    /// <remarks>Optimistic update: throws <see cref="InvalidOperationException"/> when the stored version differs from <paramref name="expectedVersion"/> or when the first tenant id of an already-saved document would change. The saved copy gets <c>Version + 1</c>, a lower-cased trimmed first tenant id and the current UTC time. The check and the write are one atomic compare-and-set: an existing document is replaced only while its stored version is still <paramref name="expectedVersion"/>, and the first save is an insert that loses to a concurrent first save (both refuse with the same exception).</remarks>
    public async ValueTask UpsertAsync(
        GlobalSystemSettings settings,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(cancellationToken);
        if (current.Version != expectedVersion)
            throw new InvalidOperationException("Global system settings changed since they were read.");
        if (current.Version > 0
            && !string.Equals(current.FirstTenantId, settings.FirstTenantId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The first tenant id cannot be changed.");

        var updated = settings with
        {
            FirstTenantId = settings.FirstTenantId.Trim().ToLowerInvariant(),
            Version = current.Version + 1,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        if (current.Version > 0)
        {
            var replaced = await _settings.ReplaceOneAsync(
                document => document.Id == "global" && document.Settings.Version == expectedVersion,
                new Document("global", updated),
                cancellationToken: cancellationToken);
            if (replaced.MatchedCount == 0)
                throw new InvalidOperationException("Global system settings changed since they were read.");
            return;
        }

        try
        {
            await _settings.InsertOneAsync(new Document("global", updated), cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new InvalidOperationException("Global system settings changed since they were read.", exception);
        }
    }
}
