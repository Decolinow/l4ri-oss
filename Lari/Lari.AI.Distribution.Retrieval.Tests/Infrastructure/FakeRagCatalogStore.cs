using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Distribution.Retrieval.Tests.Infrastructure;

internal sealed class FakeRagCatalogStore : IRagCatalogStore
{
    private readonly Dictionary<(Guid Id, string TenantId), RagCollectionRecord> _collections = [];
    private readonly Dictionary<(Guid Id, string TenantId), RagDocumentRecord> _documents = [];

    public void SeedCollection(RagCollectionRecord collection) => _collections[(collection.Id, collection.TenantId)] = collection;

    public ValueTask<RagCollectionRecord?> GetCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        _collections.TryGetValue((id, tenantId), out var collection);
        return ValueTask.FromResult(collection);
    }

    public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<RagCollectionRecord>>(
            _collections.Values.Where(c => c.TenantId == tenantId).ToList());

    public ValueTask UpsertCollectionAsync(RagCollectionRecord collection, CancellationToken cancellationToken = default)
    {
        SeedCollection(collection);
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_collections.Remove((id, tenantId)));

    public ValueTask<RagDocumentRecord?> GetDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        _documents.TryGetValue((id, tenantId), out var document);
        return ValueTask.FromResult(document);
    }

    public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<RagDocumentRecord>>(
            _documents.Values.Where(d => d.TenantId == tenantId && d.CollectionId == collectionId).ToList());

    public ValueTask UpsertDocumentAsync(RagDocumentRecord document, CancellationToken cancellationToken = default)
    {
        _documents[(document.Id, document.TenantId)] = document;
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_documents.Remove((id, tenantId)));
}
