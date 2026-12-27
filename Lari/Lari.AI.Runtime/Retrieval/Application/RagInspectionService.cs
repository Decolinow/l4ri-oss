using System.Diagnostics;
using System.Globalization;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Read-only inspection of a RAG collection for the Graph tab (see <see cref="IRagInspectionService"/>). The chunk list and the chunk
/// text come from the catalog (the vector point ids of a document are its <see cref="RagDocumentRecord.ChunkIds"/>, in order) and one
/// batch read of the vector store, so they work without a graph. The graph adds the entity counts, the entities, the related chunks and
/// the collection summary, and only when the tenant's graph document store is an <see cref="IGraphExplorer"/>. The graph chunk id is
/// <c>{documentId}-{chunkIndex}</c>, the join key to the vector point.
/// </summary>
public sealed class RagInspectionService(
    IRagCatalogStore catalog,
    IVectorStoreResolver vectorStores,
    IGraphStoreResolver? graphStores = null,
    IEntityExtractor? entityExtractor = null,
    ILogger<RagInspectionService>? logger = null) : IRagInspectionService
{
    private const string Capability = "retrieval";
    private const int ExcerptLength = 160;

    /// <inheritdoc />
    public async Task<RagCollectionGraphView?> GetCollectionGraphAsync(
        string tenantId, Guid collectionId, int offset, int limit, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        var collection = await catalog.GetCollectionAsync(collectionId, tenantId, cancellationToken);
        if (collection is null) return null;

        // The catalog's documents in a stable order (by id, ordinal), so the page is the same on every request.
        var documents = (await catalog.ListDocumentSummariesAsync(collectionId, tenantId, cancellationToken))
            .OrderBy(document => document.Id.ToString(), StringComparer.Ordinal)
            .ToList();
        var skip = Math.Max(0, offset);
        var page = documents.Skip(skip).Take(Math.Max(0, limit)).ToList();
        var catalogMilliseconds = clock.ElapsedMilliseconds;

        RagGraphSummary? summary = null;
        var counts = new Dictionary<Guid, GraphCollectionDocument>();
        var explorer = await ResolveExplorerAsync(tenantId, cancellationToken);
        long summaryMilliseconds = 0, countsMilliseconds = 0;
        if (explorer is not null)
        {
            // The collection-wide totals are computed once (an empty page), and the counts of the page's documents are one lookup by id:
            // paging through the whole graph to find them recomputed the totals on every page.
            var step = Stopwatch.StartNew();
            var totals = await explorer.GetCollectionGraphAsync(tenantId, collectionId, 0, 0, cancellationToken);
            summary = new RagGraphSummary(totals.Documents, totals.Chunks, totals.Entities, totals.Relationships);
            summaryMilliseconds = step.ElapsedMilliseconds;

            step.Restart();
            if (page.Count > 0)
            {
                var found = await explorer.GetDocumentCountsAsync(tenantId, collectionId, page.Select(document => document.Id).ToList(), cancellationToken);
                foreach (var item in found) counts[item.DocumentId] = item;
            }

            countsMilliseconds = step.ElapsedMilliseconds;
        }

        logger?.LogDebug(
            "RAG collection graph {CollectionId} of tenant {TenantId}: {Documents} documents, page of {PageSize} at {Offset}; catalog {CatalogMs} ms, graph totals {SummaryMs} ms, graph page counts {CountsMs} ms, total {TotalMs} ms.",
            collectionId, tenantId, documents.Count, page.Count, skip, catalogMilliseconds, summaryMilliseconds, countsMilliseconds, clock.ElapsedMilliseconds);

        var items = page.Select(document =>
        {
            var found = counts.TryGetValue(document.Id, out var entry);
            return new RagInspectedDocument(
                document.Id, document.Title, document.Status, document.ChunkIds.Count, found ? entry!.EntityCount : 0, found);
        }).ToList();

        return new RagCollectionGraphView(
            ToCollection(collection),
            explorer is not null,
            entityExtractor is not null,
            summary,
            new RagInspectionPage<RagInspectedDocument>(documents.Count, skip, limit, items));
    }

    /// <inheritdoc />
    public async Task<RagDocumentGraphView?> GetDocumentGraphAsync(
        string tenantId, Guid documentId, int chunkOffset, int chunkLimit, int entityLimit, CancellationToken cancellationToken = default)
    {
        var document = await catalog.GetDocumentAsync(documentId, tenantId, cancellationToken);
        if (document is null) return null;
        var collection = await catalog.GetCollectionAsync(document.CollectionId, tenantId, cancellationToken);
        if (collection is null) return null;

        var skip = Math.Max(0, chunkOffset);
        var ids = document.ChunkIds.Skip(skip).Take(Math.Max(0, chunkLimit)).ToList();
        var points = await ReadPointsAsync(tenantId, collection, ids, includeVectors: false, cancellationToken);

        var explorer = await ResolveExplorerAsync(tenantId, cancellationToken);
        GraphDocumentView? graph = explorer is null
            ? null
            : await explorer.GetDocumentGraphAsync(tenantId, documentId, Math.Max(0, entityLimit), cancellationToken);
        var entityCounts = graph?.ChunkEntityCounts.ToDictionary(item => item.ChunkIndex, item => item.EntityCount)
            ?? new Dictionary<int, int>();

        var items = ids.Select((pointId, position) =>
        {
            var index = skip + position;
            var found = points.TryGetValue(pointId, out var point);
            return new RagChunkListItem(
                index,
                GraphChunkId(documentId, index),
                pointId,
                found,
                found ? NullIfEmpty(ReadText(point!.Metadata, RagMetadataKeys.SectionPath)) : null,
                found ? Excerpt(ReadText(point!.Metadata, RagMetadataKeys.Content)) : string.Empty,
                entityCounts.GetValueOrDefault(index));
        }).ToList();

        return new RagDocumentGraphView(
            new RagInspectedDocumentHeader(
                document.Id, document.Title, document.CollectionId, document.Status, document.ChunkIds.Count > 0, document.ChunkIds.Count),
            explorer is not null,
            graph is not null,
            new RagInspectionPage<RagChunkListItem>(document.ChunkIds.Count, skip, chunkLimit, items),
            graph?.TopEntities ?? []);
    }

    /// <inheritdoc />
    public async Task<RagChunkView?> GetChunkAsync(
        string tenantId, Guid documentId, int chunkIndex, int neighborLimit, bool includeVector, CancellationToken cancellationToken = default)
    {
        var document = await catalog.GetDocumentAsync(documentId, tenantId, cancellationToken);
        if (document is null || chunkIndex < 0 || chunkIndex >= document.ChunkIds.Count) return null;
        var collection = await catalog.GetCollectionAsync(document.CollectionId, tenantId, cancellationToken);
        if (collection is null) return null;

        var pointId = document.ChunkIds[chunkIndex];
        var wanted = new List<string> { pointId };
        if (chunkIndex > 0) wanted.Add(document.ChunkIds[chunkIndex - 1]);
        if (chunkIndex + 1 < document.ChunkIds.Count) wanted.Add(document.ChunkIds[chunkIndex + 1]);
        var points = await ReadPointsAsync(tenantId, collection, wanted, includeVectors: false, cancellationToken);
        var found = points.TryGetValue(pointId, out var point);

        var store = await vectorStores.ResolveAsync(tenantId, Capability, cancellationToken);
        var info = await store.GetCollectionInfoAsync(collection.VectorStoreName, cancellationToken);
        var dimensions = collection.EmbeddingDimensions;
        float[]? vector = null;
        if (includeVector && found && dimensions is > 0 and <= RagEmbeddingRecord.MaxVectorDimensions)
        {
            var withVector = await ReadPointsAsync(tenantId, collection, [pointId], includeVectors: true, cancellationToken);
            if (withVector.TryGetValue(pointId, out var full) && full.Vector is { } stored)
            {
                vector = stored.ToArray();
            }
        }

        var explorer = await ResolveExplorerAsync(tenantId, cancellationToken);
        var graph = explorer is null
            ? null
            : await explorer.GetChunkAsync(tenantId, GraphChunkId(documentId, chunkIndex), Math.Max(0, neighborLimit), cancellationToken);

        var metadata = found ? point!.Metadata : null;
        var location = RagChunkLocation.FromMetadata(metadata);
        var text = found ? ReadText(metadata, RagMetadataKeys.Content) : graph?.Content ?? string.Empty;

        return new RagChunkView(
            chunkIndex,
            explorer is not null,
            text,
            found ? NullIfEmpty(ReadText(metadata, RagMetadataKeys.SectionPath)) : null,
            location.PageStart,
            location.PageEnd,
            location.CharStart,
            location.CharEnd,
            new RagEmbeddingRecord(
                collection.VectorStoreName,
                pointId,
                dimensions,
                (info?.Distance ?? VectorDistance.Cosine).ToString(),
                collection.EmbeddingModuleName,
                collection.EmbeddingModel,
                found ? metadata!.Keys.OrderBy(key => key, StringComparer.Ordinal).ToList() : [],
                found,
                vector),
            graph?.Entities ?? [],
            Neighbor(document, chunkIndex - 1, points),
            Neighbor(document, chunkIndex + 1, points),
            graph?.Related.Select(related => new RagRelatedChunk(related.ChunkIndex, related.DocumentId, related.Excerpt, related.SharedEntities)).ToList()
                ?? []);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<(string DocumentId, int ChunkIndex), RagSourceLink>> ResolveSourcesAsync(
        string tenantId, IReadOnlyList<GraphEntitySource> sources, CancellationToken cancellationToken = default)
    {
        var links = new Dictionary<(string DocumentId, int ChunkIndex), RagSourceLink>();
        var documents = new Dictionary<string, RagDocumentRecord?>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (source.DocumentId is not { } rawId || !Guid.TryParse(rawId, out var documentId)) continue;
            if (!documents.TryGetValue(rawId, out var document))
            {
                document = await catalog.GetDocumentAsync(documentId, tenantId, cancellationToken);
                documents[rawId] = document;
            }

            if (document is null) continue;
            var pointId = source.ChunkIndex >= 0 && source.ChunkIndex < document.ChunkIds.Count ? document.ChunkIds[source.ChunkIndex] : null;
            links[(rawId, source.ChunkIndex)] = new RagSourceLink(document.Id, document.CollectionId, pointId);
        }

        return links;
    }

    private async Task<IGraphExplorer?> ResolveExplorerAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (graphStores is null) return null;
        try
        {
            var handle = await graphStores.ResolveAsync(tenantId, Capability, cancellationToken);
            return handle.DocumentStore as IGraphExplorer;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The chunk data does not need the graph: a graph store that cannot be resolved is reported as not available.
            logger?.LogWarning(exception, "The graph store of tenant {TenantId} could not be resolved for the RAG inspection.", tenantId);
            return null;
        }
    }

    private async Task<Dictionary<string, VectorPoint>> ReadPointsAsync(
        string tenantId, RagCollectionRecord collection, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, VectorPoint>(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return result;
        var store = await vectorStores.ResolveAsync(tenantId, Capability, cancellationToken);
        var points = await store.GetPointsAsync(collection.VectorStoreName, ids.Distinct(StringComparer.Ordinal).ToList(), includeVectors, cancellationToken);
        foreach (var point in points) result[point.Id] = point;
        return result;
    }

    private static RagChunkNeighbor? Neighbor(RagDocumentRecord document, int index, Dictionary<string, VectorPoint> points)
        => index >= 0 && index < document.ChunkIds.Count && points.TryGetValue(document.ChunkIds[index], out var point)
            ? new RagChunkNeighbor(index, Excerpt(ReadText(point.Metadata, RagMetadataKeys.Content)))
            : null;

    private static RagInspectedCollection ToCollection(RagCollectionRecord collection)
        => new(collection.Id, collection.Name, collection.VectorStoreName, collection.EmbeddingDimensions,
            collection.EmbeddingModuleName, collection.EmbeddingModel);

    private static string GraphChunkId(Guid documentId, int index) => $"{documentId}-{index}";

    private static string ReadText(IDictionary<string, object>? metadata, string key)
        => metadata is not null && metadata.TryGetValue(key, out var value) && value is not null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
            : string.Empty;

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static string Excerpt(string text)
        => text.Length <= ExcerptLength ? text : text[..ExcerptLength];
}
