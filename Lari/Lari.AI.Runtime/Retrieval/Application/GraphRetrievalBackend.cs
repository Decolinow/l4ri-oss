using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>A retrieval backend that searches the graph document store.</summary>
public sealed class GraphRetrievalBackend : IGraphRetrievalBackend
{
    private readonly IGraphDocumentStore _graphStore;

    /// <summary>Creates the backend over the graph store.</summary>
    public GraphRetrievalBackend(IGraphDocumentStore graphStore)
    {
        _graphStore = graphStore;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RankedResult>> SearchAsync(
        string tenantId,
        string query,
        int limit,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default)
    {
        var chunks = await _graphStore.SearchAsync(tenantId, query, limit, collectionId, cancellationToken);

        // The store ranks its chunks, best first, and gives no score of its own. The score falls with the position, so that a
        // list of one chunk and a list of twenty do not fuse as if every chunk were the best of its list.
        return chunks
            .Select((chunk, rank) =>
            {
                var metadata = new Dictionary<string, object>
                {
                    [RagMetadataKeys.ChunkIndex] = chunk.ChunkIndex,
                    [RagMetadataKeys.SectionPath] = chunk.SectionPath ?? "",
                    ["blockType"] = chunk.BlockType ?? ""
                };
                // A chunk id is "<documentId>-<chunkIndex>". The document id lets a document search keep the chunks of that
                // document, and lets a chunk that only the graph found be cited and be told from other documents.
                if (!string.IsNullOrWhiteSpace(chunk.DocumentId) || DocumentIdOf(chunk) is not null)
                {
                    metadata[RagMetadataKeys.DocumentId] = chunk.DocumentId ?? DocumentIdOf(chunk)!;
                }

                if (!string.IsNullOrWhiteSpace(chunk.DocumentTitle))
                {
                    metadata[RagMetadataKeys.Title] = chunk.DocumentTitle;
                }

                return new RankedResult(
                    chunk.Id,
                    chunk.Content,
                    1.0 - (double)rank / chunks.Count,
                    "graph",
                    metadata);
            })
            .ToList();
    }

    private static string? DocumentIdOf(GraphChunk chunk)
    {
        var suffix = $"-{chunk.ChunkIndex}";
        return chunk.Id.Length > suffix.Length && chunk.Id.EndsWith(suffix, StringComparison.Ordinal)
            ? chunk.Id[..^suffix.Length]
            : null;
    }
}
