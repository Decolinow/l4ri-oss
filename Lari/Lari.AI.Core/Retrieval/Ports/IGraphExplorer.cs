using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Read-only exploration of the RAG document graph of one tenant: the entities extracted from chunks, how often and where they are
/// mentioned, and which entities are mentioned together. It is deliberately narrow (typed queries only, every list bounded): no
/// caller can run a free query against the store, and a call never sees another tenant's data. A graph document store implements it
/// beside <see cref="IGraphDocumentStore"/>; a store that does not leaves the explorer unavailable.
/// </summary>
public interface IGraphExplorer
{
    /// <summary>Counts of entities, mentions, documents and chunks, and the entity count per type (at most 50 types).</summary>
    Task<GraphSummary> GetSummaryAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Entities whose name contains <paramref name="query"/> (case-insensitive; null or empty matches every entity), optionally of one
    /// <paramref name="type"/> (case-insensitive), most mentioned first then by name, skipping <paramref name="offset"/> and returning
    /// at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<GraphEntitySummary>> SearchEntitiesAsync(
        string tenantId,
        string? query,
        string? type,
        int limit,
        int offset = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One entity with its neighbors at depth one (the entities mentioned in the same chunks, most shared chunks first, at most
    /// <paramref name="neighborLimit"/>) and the chunks that mention it (at most <paramref name="sourceLimit"/>). Null when the
    /// tenant has no entity with that id.
    /// </summary>
    Task<GraphEntityDetail?> GetEntityAsync(
        string tenantId,
        string entityId,
        int neighborLimit,
        int sourceLimit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The graph of one RAG collection of the tenant: counts over the whole collection and one page of its documents
    /// (<paramref name="documentOffset"/>, at most <paramref name="documentLimit"/>, ordered by document id). A collection the
    /// graph holds nothing for answers zero counts and an empty page.
    /// </summary>
    Task<GraphCollectionView> GetCollectionGraphAsync(
        string tenantId,
        Guid collectionId,
        int documentOffset,
        int documentLimit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The chunk and entity counts of the given documents of one collection, without the collection-wide counts. A document the
    /// graph does not hold is left out. The default pages through <see cref="GetCollectionGraphAsync"/> (which recomputes the
    /// collection-wide counts on every page); a store that can look the documents up by id answers in one query.
    /// </summary>
    async Task<IReadOnlyList<GraphCollectionDocument>> GetDocumentCountsAsync(
        string tenantId,
        Guid collectionId,
        IReadOnlyList<Guid> documentIds,
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        const int maxPages = 100;
        var wanted = documentIds.ToHashSet();
        var found = new List<GraphCollectionDocument>();
        for (var index = 0; index < maxPages && wanted.Count > 0; index++)
        {
            var view = await GetCollectionGraphAsync(tenantId, collectionId, index * pageSize, pageSize, cancellationToken);
            found.AddRange(view.DocumentPage.Where(item => wanted.Remove(item.DocumentId)));
            if (view.DocumentPage.Count < pageSize) break;
        }

        return found;
    }

    /// <summary>
    /// The graph of one document: the entity count of each chunk and the <paramref name="entityLimit"/> most mentioned entities.
    /// Null when the tenant's graph holds no such document (including a document of another tenant).
    /// </summary>
    Task<GraphDocumentView?> GetDocumentGraphAsync(
        string tenantId,
        Guid documentId,
        int entityLimit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One chunk (by its graph id) with the entities it mentions and at most <paramref name="neighborLimit"/> chunks that share
    /// entities with it, most shared first. Null when the tenant's graph holds no such chunk.
    /// </summary>
    Task<GraphChunkView?> GetChunkAsync(
        string tenantId,
        string chunkId,
        int neighborLimit,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Number of entities of one type.
/// </summary>
/// <param name="Type">Entity type.</param>
/// <param name="Count">Number of entities.</param>
public sealed record GraphTypeCount(string Type, int Count);

/// <summary>
/// Size of a tenant's knowledge graph.
/// </summary>
/// <param name="Entities">Number of entities.</param>
/// <param name="Relationships">Number of relationships.</param>
/// <param name="Documents">Number of documents.</param>
/// <param name="Chunks">Number of chunks.</param>
/// <param name="EntityTypes">Entity count per type.</param>
public sealed record GraphSummary(
    int Entities,
    int Relationships,
    int Documents,
    int Chunks,
    IReadOnlyList<GraphTypeCount> EntityTypes);

/// <summary>
/// An entity in a list.
/// </summary>
/// <param name="Id">Entity identifier.</param>
/// <param name="Name">Name as written.</param>
/// <param name="Type">Entity type.</param>
/// <param name="NormalizedName">Name in the form used to merge mentions.</param>
/// <param name="Mentions">Number of chunks that mention the entity.</param>
public sealed record GraphEntitySummary(string Id, string Name, string Type, string NormalizedName, int Mentions);

/// <summary>
/// An entity that appears together with another one.
/// </summary>
/// <param name="Entity">The neighbouring entity.</param>
/// <param name="SharedChunks">Number of chunks that mention both.</param>
public sealed record GraphNeighbor(GraphEntitySummary Entity, int SharedChunks);

/// <summary>
/// A place where an entity is mentioned.
/// </summary>
/// <param name="DocumentId">Identifier of the document; <c>null</c> when unknown.</param>
/// <param name="DocumentTitle">Title of the document; <c>null</c> when unknown.</param>
/// <param name="ChunkId">Identifier of the chunk.</param>
/// <param name="ChunkIndex">Position of the chunk in the document.</param>
/// <param name="Excerpt">Text of the chunk around the mention.</param>
public sealed record GraphEntitySource(string? DocumentId, string? DocumentTitle, string ChunkId, int ChunkIndex, string Excerpt);

/// <summary>
/// An entity with its neighbours and sources.
/// </summary>
/// <param name="Entity">The entity.</param>
/// <param name="Neighbors">Neighbours returned, up to the requested limit.</param>
/// <param name="TotalNeighbors">How many neighbours there are, counted up to <see cref="MaxCounted"/>.</param>
/// <param name="Sources">Sources returned, up to the requested limit.</param>
/// <param name="TotalSources">How many sources there are, counted up to <see cref="MaxCounted"/>.</param>
public sealed record GraphEntityDetail(
    GraphEntitySummary Entity,
    IReadOnlyList<GraphNeighbor> Neighbors,
    int TotalNeighbors,
    IReadOnlyList<GraphEntitySource> Sources,
    int TotalSources)
{
    /// <summary>
    /// True when a store cut the neighbors or the sources it counted (the Neo4j explorer reads at most
    /// <see cref="MaxCounted"/> of each), so <see cref="TotalNeighbors"/> or <see cref="TotalSources"/> is a lower bound, not the exact total.
    /// </summary>
    public bool Truncated { get; init; }

    /// <summary>The most neighbors, and the most sources, a store counts for one entity.</summary>
    public const int MaxCounted = 1000;
}
