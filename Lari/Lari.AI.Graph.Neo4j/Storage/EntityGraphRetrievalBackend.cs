using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j;

/// <summary>
/// Entity-based graph traversal retrieval. When an <see cref="IEntityExtractor"/>
/// is available, extracts entities from the query and finds <c>:Chunk</c> nodes
/// that mention those entities via <c>[:MENTIONS]</c> relationships. Scoring
/// is based on the fraction of query entities found in each chunk's
/// neighbourhood, with a bonus for chunks connected to multiple query
/// entities. Falls back to <see cref="IGraphDocumentStore.SearchAsync"/> when
/// no extractor is registered.
/// </summary>
public sealed class EntityGraphRetrievalBackend : IGraphRetrievalBackend
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly IDriver _driver;
    private readonly IEntityExtractor? _entityExtractor;
    private readonly IGraphDocumentStore _graphStore;

    /// <summary>Creates the backend over an existing driver; the backend never disposes the driver.</summary>
    /// <param name="driver">Driver used for the entity traversal queries.</param>
    /// <param name="graphStore">Document graph store used for the verbatim search fallback.</param>
    /// <param name="entityExtractor">Extractor that reads the entities of the query; when <see langword="null"/> every search falls back to <paramref name="graphStore"/>.</param>
    public EntityGraphRetrievalBackend(
        IDriver driver,
        IGraphDocumentStore graphStore,
        IEntityExtractor? entityExtractor = null)
    {
        _driver = driver;
        _graphStore = graphStore;
        _entityExtractor = entityExtractor;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// With an extractor, the entities of the query are matched by normalized name against the tenant's <c>:Entity</c> nodes and the
    /// chunks that mention them are returned ordered by the number of distinct query entities they mention, then by chunk index. The score
    /// is <c>hits / queryEntities</c> plus 0.1 for each hit beyond the first, so it can exceed 1; results carry the source
    /// <c>graph_entity</c>. When there is no extractor, the extractor finds no entity, or no chunk mentions one, the verbatim search of
    /// <see cref="IGraphDocumentStore.SearchAsync"/> answers instead (source <c>graph</c>, scored by position: 1 for the first, falling to 1/n for the last). The graph query has a 30 second timeout.
    /// </remarks>
    public async Task<IReadOnlyList<RankedResult>> SearchAsync(
        string tenantId,
        string query,
        int limit,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_entityExtractor is null)
        {
            return await SearchViaGraphStoreAsync(tenantId, query, limit, collectionId, cancellationToken);
        }

        var queryEntities = await _entityExtractor.ExtractAsync(query, tenantId, cancellationToken);
        if (queryEntities.Count == 0)
        {
            return await SearchViaGraphStoreAsync(tenantId, query, limit, collectionId, cancellationToken);
        }

        var normalizedNames = queryEntities
            .Select(e => e.NormalizedName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await using var session = _driver.AsyncSession();
        var byEntity = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                WHERE e.normalizedName IN $normalizedNames
                MATCH (e)<-[:MENTIONS]-(c:Chunk {tenantId: $tenantId})
                WHERE $collectionId IS NULL OR c.collectionId = $collectionId
                WITH c, count(DISTINCT e) AS entityHits
                OPTIONAL MATCH (c)-[:HAS_CHUNK]-(d:Document {tenantId: $tenantId})
                RETURN c.id AS chunkId,
                       c.content AS content,
                       c.chunkIndex AS chunkIndex,
                       c.sectionPath AS sectionPath,
                       c.blockType AS blockType,
                       entityHits,
                       d.title AS title
                ORDER BY entityHits DESC, c.chunkIndex ASC
                LIMIT $limit
                """,
                new { tenantId, normalizedNames, limit, collectionId = collectionId?.ToString() });

            var results = new List<RankedResult>();
            var totalQueryEntities = normalizedNames.Count;

            await foreach (var record in cursor)
            {
                var chunkId = record["chunkId"].As<string>();
                var content = record["content"].As<string>();
                var chunkIndex = record["chunkIndex"].As<int>();
                var sectionPath = record["sectionPath"].As<string?>();
                var blockType = record["blockType"].As<string?>();
                var entityHits = record["entityHits"].As<int>();
                var title = record["title"].As<string?>();

                var score = (double)entityHits / totalQueryEntities;
                if (entityHits > 1)
                {
                    score += 0.1 * (entityHits - 1);
                }

                var metadata = new Dictionary<string, object>
                {
                    [RagMetadataKeys.ChunkIndex] = chunkIndex,
                    ["entityHits"] = entityHits,
                    ["strategy"] = "graph_entity"
                };
                if (sectionPath is not null)
                {
                    metadata[RagMetadataKeys.SectionPath] = sectionPath;
                }
                if (blockType is not null)
                {
                    metadata[RagMetadataKeys.BlockTypes] = blockType;
                }
                if (title is not null)
                {
                    metadata[RagMetadataKeys.Title] = title;
                }

                var docId = chunkId.Contains('-') ? chunkId[..chunkId.LastIndexOf('-')] : null;
                if (docId is not null)
                {
                    metadata[RagMetadataKeys.DocumentId] = docId;
                }

                results.Add(new RankedResult(chunkId, content, score, "graph_entity", metadata));
            }

            return (IReadOnlyList<RankedResult>)results;
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);

        // The entities of the query (an extractor can read a phrase differently from one call to the next) matched no chunk of
        // this collection: the verbatim phrase is still looked for, so a phrase that is in a chunk is never missed.
        return byEntity.Count > 0
            ? byEntity
            : await SearchViaGraphStoreAsync(tenantId, query, limit, collectionId, cancellationToken);
    }

    private async Task<IReadOnlyList<RankedResult>> SearchViaGraphStoreAsync(
        string tenantId,
        string query,
        int limit,
        Guid? collectionId,
        CancellationToken cancellationToken)
    {
        var chunks = await _graphStore.SearchAsync(tenantId, query, limit, collectionId, cancellationToken);
        return chunks
            .Select((chunk, rank) =>
            {
                var metadata = new Dictionary<string, object>
                {
                    [RagMetadataKeys.ChunkIndex] = chunk.ChunkIndex,
                    [RagMetadataKeys.SectionPath] = chunk.SectionPath ?? string.Empty,
                    [RagMetadataKeys.BlockTypes] = chunk.BlockType ?? string.Empty
                };
                // The source of a result must be identifiable whichever way the graph found it.
                if (chunk.DocumentId is not null) metadata[RagMetadataKeys.DocumentId] = chunk.DocumentId;
                if (chunk.DocumentTitle is not null) metadata[RagMetadataKeys.Title] = chunk.DocumentTitle;
                // The store ranks its chunks and gives no score: a constant 1.0 would make every hit the best of its list in a fusion.
                return new RankedResult(chunk.Id, chunk.Content, 1.0 - (double)rank / chunks.Count, "graph", metadata);
            })
            .ToList();
    }
}
