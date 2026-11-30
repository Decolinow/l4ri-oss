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

        return chunks
            .Select(chunk =>
            {
                var metadata = new Dictionary<string, object>
                {
                    [RagMetadataKeys.ChunkIndex] = chunk.ChunkIndex,
                    [RagMetadataKeys.SectionPath] = chunk.SectionPath ?? "",
                    ["blockType"] = chunk.BlockType ?? ""
                };
                // A chunk id is "<documentId>-<chunkIndex>". The document id lets a document search keep the chunks of that
                // document, and lets a chunk that only the graph found be cited and be told from other documents.
                if (DocumentIdOf(chunk) is { } documentId)
                {
                    metadata[RagMetadataKeys.DocumentId] = documentId;
                }

                return new RankedResult(
                    chunk.Id,
                    chunk.Content,
                    1.0, // Graph search doesn't have a natural score; use 1.0 for all matches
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
