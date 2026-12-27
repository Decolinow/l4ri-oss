using System.Diagnostics;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// The tenant's RAG collections as the Storage and health view shows them (tenant scope only): per collection the documents (the catalog),
/// the chunks (the sum of each document's <c>ChunkIds</c>) and, from the vector store the tenant resolves, the points, indexed vectors and
/// dimensions, so the RAG screen and the vector store can be compared. A collection whose points differ from its chunks is flagged
/// ("differs"), a collection the vector store does not know is "missing". A tenant bound to its own Qdrant shows its own points here, while
/// the Qdrant card of the host shows the host-default instance only.
/// </summary>
public sealed class RagStorageStatisticsSource(IVectorStoreResolver vectorStores, IRagCatalogStore? catalog = null) : IStorageStatisticsSource
{
    internal const int MaxCollections = 100;

    /// <inheritdoc />
    public string Key => "rag";

    /// <inheritdoc />
    public string DisplayName => "RAG collections";

    /// <inheritdoc />
    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        if (!context.IncludeTenant)
        {
            return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, [], null, [], null, 0);
        }

        if (catalog is null)
        {
            return StorageSourceStatistics.Without(Key, DisplayName, StorageSourceState.NotConfigured, "No RAG catalog is configured.", StatusSeverity.Ok);
        }

        var collections = (await catalog.ListCollectionsAsync(context.TenantId, cancellationToken))
            .OrderBy(collection => collection.Name, StringComparer.Ordinal)
            .ToList();
        var store = await vectorStores.ResolveAsync(context.TenantId, "retrieval", cancellationToken);

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        long documentsTotal = 0, chunksTotal = 0, pointsTotal = 0;
        var severity = StatusSeverity.Ok;
        foreach (var collection in collections.Take(MaxCollections))
        {
            var documents = await catalog.ListDocumentSummariesAsync(collection.Id, context.TenantId, cancellationToken);
            var chunks = documents.Sum(document => (long)document.ChunkIds.Count);
            var info = await store.GetCollectionInfoAsync(collection.VectorStoreName, cancellationToken);

            documentsTotal += documents.Count;
            chunksTotal += chunks;
            pointsTotal += info?.Points ?? 0;
            var state = info is null ? "missing" : info.Points == chunks ? "matches" : "differs";
            if (state != "matches" && severity == StatusSeverity.Ok)
            {
                severity = StatusSeverity.Amber;
            }

            rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["collection"] = collection.Name,
                ["documents"] = (long)documents.Count,
                ["chunks"] = chunks,
                ["points"] = info?.Points,
                ["indexedVectors"] = info?.IndexedVectors,
                ["dimensions"] = info?.Dimensions ?? collection.EmbeddingDimensions,
                ["vectors"] = state
            });
        }

        var table = new StorageTable(
            "collections", "Collections",
            [
                new StorageColumn("collection", "Collection", null),
                new StorageColumn("documents", "Documents", StorageUnit.Count),
                new StorageColumn("chunks", "Chunks", StorageUnit.Count),
                new StorageColumn("points", "Vector points", StorageUnit.Count),
                new StorageColumn("indexedVectors", "Indexed vectors", StorageUnit.Count),
                new StorageColumn("dimensions", "Dimensions", null),
                new StorageColumn("vectors", "Chunks and points", null)
            ],
            rows, Truncated: collections.Count > MaxCollections, StatusScope.Tenant);
        IReadOnlyList<StorageMetric> totals =
        [
            new StorageMetric("collections", "Collections", collections.Count, StorageUnit.Count, StatusScope.Tenant),
            new StorageMetric("documents", "Documents", documentsTotal, StorageUnit.Count, StatusScope.Tenant),
            new StorageMetric("chunks", "Chunks", chunksTotal, StorageUnit.Count, StatusScope.Tenant),
            new StorageMetric("points", "Vector points", pointsTotal, StorageUnit.Count, StatusScope.Tenant)
        ];
        return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, severity, totals, null, [table], null, clock.ElapsedMilliseconds);
    }
}
