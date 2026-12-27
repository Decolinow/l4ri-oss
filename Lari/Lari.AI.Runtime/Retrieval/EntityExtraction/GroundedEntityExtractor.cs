using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Graph.Extraction;

namespace Lari.AI.Runtime.Retrieval.EntityExtraction;

/// <summary>
/// The <c>grounded</c> profile of the RAG entity extraction: it wraps the legacy extractor and keeps only the entities whose name
/// can be found in the text of the chunk they were extracted from (compared folded, on token boundaries, so accents, case and
/// punctuation do not matter). A name the model invented, translated or "canonicalised" is dropped. It never adds an entity, so
/// it can only make the graph smaller and truer; the legacy extractor stays the fast fallback (<c>Rag:EntityExtraction:Profile=legacy</c>).
/// </summary>
public sealed class GroundedEntityExtractor : IEntityExtractor
{
    private readonly IEntityExtractor _inner;

    /// <summary>Creates the adapter around the extractor whose answers are checked.</summary>
    public GroundedEntityExtractor(IEntityExtractor inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <inheritdoc />
    public string Name => "Grounded" + _inner.Name;

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
        => Ground(content, await _inner.ExtractAsync(content, cancellationToken));

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, string? tenantId, CancellationToken cancellationToken)
        => Ground(content, await _inner.ExtractAsync(content, tenantId, cancellationToken));

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyList<GraphEntity>>> ExtractDocumentAsync(
        IReadOnlyList<string> chunks,
        string? tenantId,
        int maxParallelism,
        CancellationToken cancellationToken)
    {
        var results = await _inner.ExtractDocumentAsync(chunks, tenantId, maxParallelism, cancellationToken);
        var grounded = new IReadOnlyList<GraphEntity>[results.Count];
        for (var index = 0; index < results.Count; index++)
        {
            grounded[index] = index < chunks.Count ? Ground(chunks[index], results[index]) : results[index];
        }

        return grounded;
    }

    /// <summary>Keeps the entities whose folded name occurs in the folded <paramref name="content"/>.</summary>
    public static IReadOnlyList<GraphEntity> Ground(string content, IReadOnlyList<GraphEntity> entities)
    {
        if (entities.Count == 0)
        {
            return entities;
        }

        var haystack = TextFolding.Fold(content);
        return entities
            .Where(entity =>
            {
                var needle = TextFolding.Fold(entity.Name);
                return needle.Length > 0 && TextFolding.ContainsFolded(haystack, needle);
            })
            .ToArray();
    }
}
