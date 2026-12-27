using Lari.AI.Core.Retrieval.Ports;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Rag;

/// <summary>
/// MongoDB <see cref="IRagSourceSettingsStore"/> over <c>rag_source_settings</c> (one document per tenant that saved the
/// switch) and <c>rag_reference_only_documents</c> (one per reference-only document). Both are read by <c>_id</c> only, so they
/// need no index. Tenant ids are normalized with <c>Trim().ToLowerInvariant()</c>.
/// </summary>
public sealed class MongoRagSourceSettingsStore : IRagSourceSettingsStore
{
    private readonly IMongoCollection<RagSourceSettingsDocument> _settings;
    private readonly IMongoCollection<RagReferenceOnlyDocument> _referenceOnly;

    /// <summary>Binds the collections of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database.</param>
    public MongoRagSourceSettingsStore(IMongoDatabase database)
    {
        _settings = database.GetCollection<RagSourceSettingsDocument>("rag_source_settings");
        _referenceOnly = database.GetCollection<RagReferenceOnlyDocument>("rag_reference_only_documents");
    }

    /// <inheritdoc />
    public async ValueTask<bool> GetAllowDownloadAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = Key(tenantId);
        var document = await _settings.Find(value => value.Id == tenant).FirstOrDefaultAsync(cancellationToken);
        return document?.AllowDownload ?? false;
    }

    /// <inheritdoc />
    public async ValueTask SetAllowDownloadAsync(string tenantId, bool allowDownload, CancellationToken cancellationToken = default)
    {
        var tenant = Key(tenantId);
        await _settings.ReplaceOneAsync(
            value => value.Id == tenant,
            new RagSourceSettingsDocument { Id = tenant, AllowDownload = allowDownload },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlySet<Guid>> GetReferenceOnlyAsync(
        string tenantId,
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var tenant = Key(tenantId);
        if (documentIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var byKey = documentIds.Distinct().ToDictionary(id => DocumentKey(tenant, id), StringComparer.Ordinal);
        var found = await _referenceOnly
            .Find(Builders<RagReferenceOnlyDocument>.Filter.In(value => value.Id, byKey.Keys))
            .ToListAsync(cancellationToken);
        return found.Select(value => byKey[value.Id]).ToHashSet();
    }

    /// <inheritdoc />
    public async ValueTask SetReferenceOnlyAsync(
        string tenantId,
        Guid documentId,
        bool referenceOnly,
        CancellationToken cancellationToken = default)
    {
        var key = DocumentKey(Key(tenantId), documentId);
        if (referenceOnly)
        {
            await _referenceOnly.ReplaceOneAsync(
                value => value.Id == key,
                new RagReferenceOnlyDocument { Id = key },
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        else
        {
            await _referenceOnly.DeleteOneAsync(value => value.Id == key, cancellationToken);
        }
    }

    private static string Key(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return tenantId.Trim().ToLowerInvariant();
    }

    private static string DocumentKey(string tenant, Guid documentId) => $"{tenant}|{documentId:N}";
}

internal sealed class RagSourceSettingsDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required bool AllowDownload { get; init; }
}

internal sealed class RagReferenceOnlyDocument
{
    [BsonId]
    public required string Id { get; init; }
}
