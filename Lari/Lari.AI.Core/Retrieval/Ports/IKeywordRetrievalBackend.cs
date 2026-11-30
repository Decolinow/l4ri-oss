using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Keyword (lexical) index over chunks, scoped by collection name. Scores are positive and ordered best first; they are not
/// bounded to [0, 1] (BM25 is unbounded), so callers must not read them as probabilities. Indexing a chunk id that already
/// exists in the collection replaces it.
/// </summary>
public interface IKeywordRetrievalBackend
{
    /// <summary>
    /// False when the index lives in this process only and is lost on restart or not shared between replicas.
    /// </summary>
    bool IsDurable => true;

    /// <summary>Indexes the text of a chunk for keyword search in the collection.</summary>
    Task IndexAsync(
        string collectionName,
        string chunkId,
        string content,
        IDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the chunk from the keyword index.</summary>
    Task DeleteAsync(
        string collectionName,
        string chunkId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches the collection for <paramref name="query"/> and returns up to <paramref name="limit"/> ranked results.
    /// </summary>
    Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches like <see cref="SearchAsync(string, string, int, CancellationToken)"/> but restricts the candidates to one document
    /// (the <c>documentId</c> metadata) before the top <paramref name="limit"/> is taken. The default implementation ignores the
    /// filter, so implementers written before it existed keep compiling; the caller filters the result again.
    /// </summary>
    Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        string? documentId,
        CancellationToken cancellationToken = default)
        => SearchAsync(collectionName, query, limit, cancellationToken);
}
