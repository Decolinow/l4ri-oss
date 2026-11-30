using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Modules;

/// <summary>
/// MongoDB-backed <see cref="IStoragePreferenceStore"/> (collection
/// <c>storage_preferences</c>). The tenant and the usage are normalized with
/// <c>Trim().ToLowerInvariant()</c> in the document key, so pairs that differ
/// only by case or surrounding whitespace address one record; the record keeps
/// its original casing.
/// </summary>
public sealed class MongoStoragePreferenceStore : IStoragePreferenceStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<StoragePreferenceDocument> _preferences;

    /// <summary>Binds the store to the <c>storage_preferences</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoStoragePreferenceStore(IMongoDatabase database)
    {
        _preferences = database.GetCollection<StoragePreferenceDocument>("storage_preferences");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index <c>tenant_usage</c> on (tenant key, usage key).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _preferences.Indexes.CreateOneAsync(
            new CreateIndexModel<StoragePreferenceDocument>(
                Builders<StoragePreferenceDocument>.IndexKeys
                    .Ascending(document => document.TenantKey)
                    .Ascending(document => document.UsageKey),
                new CreateIndexOptions { Unique = true, Name = "tenant_usage" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<StoragePreferenceRecord?> GetAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default)
    {
        var key = BuildKey(Normalize(tenantId), Normalize(usage));
        var document = await _preferences
            .Find(value => value.Id == key)
            .FirstOrDefaultAsync(cancellationToken);
        return document?.Record;
    }

    /// <inheritdoc/>
    /// <remarks>Sorted by the normalized usage key.</remarks>
    public async ValueTask<IReadOnlyList<StoragePreferenceRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var tenantKey = Normalize(tenantId);
        var documents = await _preferences
            .Find(value => value.TenantKey == tenantKey)
            .SortBy(value => value.UsageKey)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.Record).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the record stored under the normalized (tenant, usage) key, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        StoragePreferenceRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var tenantKey = Normalize(record.TenantId);
        var usageKey = Normalize(record.Usage);
        var key = BuildKey(tenantKey, usageKey);
        await _preferences.ReplaceOneAsync(
            value => value.Id == key,
            new StoragePreferenceDocument
            {
                Id = key,
                TenantKey = tenantKey,
                UsageKey = usageKey,
                Record = record
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default)
    {
        var key = BuildKey(Normalize(tenantId), Normalize(usage));
        var result = await _preferences.DeleteOneAsync(value => value.Id == key, cancellationToken);
        return result.DeletedCount > 0;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();

    private static string BuildKey(string tenantKey, string usageKey) => $"{tenantKey}|{usageKey}";
}

internal sealed class StoragePreferenceDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TenantKey { get; init; }

    public required string UsageKey { get; init; }

    public required StoragePreferenceRecord Record { get; init; }
}
