using System.Collections.Concurrent;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// In-process graph document store for development and tests: nothing is persisted, nothing is shared between processes and a restart loses
/// every document. A production host registers the Neo4j store (<c>Lari.AI.Graph.Neo4j</c>).
/// <para>
/// <see cref="SearchAsync"/> matches by terms. The query is split into words (letters and digits, case-insensitive, whole words); words
/// shorter than two characters and a short list of English function words are ignored. A chunk matches when it holds at least one of the
/// remaining terms, in its text, in the name of one of its entities or in its section path, and chunks are ranked by the number of
/// distinct terms they hold, most first (ties by document title, chunk index and chunk id, so the order does not depend on the random ids of a run). A query with no
/// usable term, or with no term in any chunk, returns nothing. It does not stem ("running" does not match "run") and it has no notion of
/// meaning; the Neo4j store still matches the whole query as a substring.
/// </para>
/// </summary>
public sealed partial class InMemoryGraphDocumentStore : IGraphDocumentStore
{
    // Function words that would make every sentence a match. Anything else, including short domain words such as "ai", is a term.
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "do", "does", "for", "from", "has", "have", "how", "i", "in", "is", "it",
        "its", "of", "on", "or", "our", "that", "the", "their", "this", "to", "was", "were", "what", "when", "where", "which",
        "who", "why", "with", "you", "your"
    };

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, GraphDocument>> _tenantDocuments = new();

    /// <inheritdoc />
    public ModuleCategory? RequiredCategory => null;

    /// <inheritdoc />
    public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default)
    {
        var docs = _tenantDocuments.GetOrAdd(document.TenantId, _ => new());
        docs[document.Id.ToString()] = document;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default)
    {
        if (_tenantDocuments.TryGetValue(tenantId, out var docs))
        {
            docs.TryRemove(documentId.ToString(), out _);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphChunk>> SearchAsync(
        string tenantId,
        string query,
        int limit = 10,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || !_tenantDocuments.TryGetValue(tenantId, out var docs))
        {
            return Task.FromResult<IReadOnlyList<GraphChunk>>([]);
        }

        var terms = LexicalTokenizer.Tokenize(query)
            .Where(term => term.Length >= 2 && !StopWords.Contains(term))
            .ToList();
        if (terms.Count == 0 || limit < 1)
        {
            return Task.FromResult<IReadOnlyList<GraphChunk>>([]);
        }

        var results = docs.Values
            .Where(doc => collectionId is null || doc.CollectionId == collectionId)
            .SelectMany(doc => doc.Chunks.Select(chunk => (Doc: doc, Chunk: chunk)))
            .Select(item => (item.Doc, item.Chunk, Matched: CountMatchedTerms(item.Chunk, terms)))
            .Where(item => item.Matched > 0)
            .OrderByDescending(item => item.Matched)
            .ThenBy(item => item.Doc.Title, StringComparer.Ordinal)
            .ThenBy(item => item.Chunk.ChunkIndex)
            .ThenBy(item => item.Chunk.Id, StringComparer.Ordinal)
            .Take(limit)
            .Select(item => item.Chunk with { DocumentId = item.Doc.Id.ToString(), DocumentTitle = item.Doc.Title })
            .ToList();

        return Task.FromResult<IReadOnlyList<GraphChunk>>(results);
    }

    // The number of distinct query terms found as whole words in the chunk text, in an entity name of the chunk, or in its section path.
    private static int CountMatchedTerms(GraphChunk chunk, List<string> terms)
    {
        var words = LexicalTokenizer.Tokenize(chunk.Content);
        words.UnionWith(LexicalTokenizer.Tokenize(chunk.SectionPath));
        foreach (var entity in chunk.Entities ?? [])
        {
            words.UnionWith(LexicalTokenizer.Tokenize(entity.Name));
            words.UnionWith(LexicalTokenizer.Tokenize(entity.NormalizedName));
        }

        return terms.Count(words.Contains);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(
        string tenantId,
        string chunkId,
        CancellationToken cancellationToken = default)
    {
        if (!_tenantDocuments.TryGetValue(tenantId, out var docs))
        {
            return Task.FromResult<IReadOnlyList<GraphEntity>>([]);
        }

        var chunk = docs.Values
            .SelectMany(doc => doc.Chunks)
            .FirstOrDefault(c => c.Id == chunkId);

        if (chunk?.Entities is null)
        {
            return Task.FromResult<IReadOnlyList<GraphEntity>>([]);
        }

        return Task.FromResult<IReadOnlyList<GraphEntity>>(chunk.Entities);
    }
}
