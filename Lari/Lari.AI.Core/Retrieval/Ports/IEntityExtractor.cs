using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Extracts named entities worth linking across documents (people, organizations, products,
/// named technologies, locations, central domain concepts) from a chunk's text so they can be written to the document graph as
/// <c>:Entity</c> nodes linked by <c>[:MENTIONS]</c>.
/// </summary>
public interface IEntityExtractor
{
    /// <summary>Name of the extractor.</summary>
    string Name { get; }

    /// <summary>Extracts the entities mentioned in <paramref name="content"/>.</summary>
    Task<IReadOnlyList<GraphEntity>> ExtractAsync(
        string content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts entities for a tenant. An extractor that needs the tenant's chat provider (the automatic default provider is
    /// resolved per tenant) overrides it; the default ignores the tenant.
    /// </summary>
    Task<IReadOnlyList<GraphEntity>> ExtractAsync(
        string content,
        string? tenantId,
        CancellationToken cancellationToken)
        => ExtractAsync(content, cancellationToken);

    /// <summary>
    /// Extracts the entities of every chunk of one document (the result has one list per chunk, in order). An extractor
    /// that can do better than one call per chunk (batching, skipping chunks that cannot carry entities, keeping only
    /// entities that recur in the document) overrides it; the default extracts every chunk on its own, at most
    /// <paramref name="maxParallelism"/> at a time.
    /// </summary>
    async Task<IReadOnlyList<IReadOnlyList<GraphEntity>>> ExtractDocumentAsync(
        IReadOnlyList<string> chunks,
        string? tenantId,
        int maxParallelism,
        CancellationToken cancellationToken)
    {
        var results = new IReadOnlyList<GraphEntity>[chunks.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, chunks.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallelism), CancellationToken = cancellationToken },
            async (index, token) => results[index] = await ExtractAsync(chunks[index], tenantId, token));
        return results;
    }
}
