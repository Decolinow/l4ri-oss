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

    /// <summary>
    /// Indexes several chunks of one collection, with the same result as one <see cref="IndexAsync"/> call for each. A backend that
    /// can write them together overrides it; the default implementation calls <see cref="IndexAsync"/> for up to four entries at a time.
    /// </summary>
    async Task IndexBatchAsync(
        string collectionName,
        IReadOnlyList<KeywordIndexEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await Parallel.ForEachAsync(
            entries,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (entry, token) => await IndexAsync(collectionName, entry.ChunkId, entry.Content, entry.Metadata, token).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    /// <summary>Removes the chunk from the keyword index.</summary>
    Task DeleteAsync(
        string collectionName,
        string chunkId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every entry of one document from the keyword index of the collection, by the <c>documentId</c> metadata the entries
    /// were indexed with. Unlike <see cref="DeleteAsync"/> it needs no list of chunk ids, so entries that an attempt that died before
    /// recording its chunk ids left behind are removed too. Removing a document that has no entries is not an error. The default
    /// implementation throws <see cref="NotSupportedException"/>, so implementers written before it existed keep compiling and the
    /// caller falls back to deleting the recorded chunk ids.
    /// </summary>
    Task DeleteByDocumentAsync(
        string collectionName,
        string documentId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This keyword backend cannot delete the entries of a document without their chunk ids.");

    /// <summary>
    /// Removes every entry of the collection from the keyword index. Removing a collection that has no entries is not an error. The
    /// default implementation throws <see cref="NotSupportedException"/>; the caller falls back to deleting the recorded chunk ids.
    /// </summary>
    Task DeleteCollectionAsync(
        string collectionName,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This keyword backend cannot delete a collection.");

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

/// <summary>One chunk for <see cref="IKeywordRetrievalBackend.IndexBatchAsync"/>.</summary>
/// <param name="ChunkId">The id of the chunk in the collection.</param>
/// <param name="Content">The text that is searched.</param>
/// <param name="Metadata">The same metadata <see cref="IKeywordRetrievalBackend.IndexAsync"/> takes.</param>
public sealed record KeywordIndexEntry(string ChunkId, string Content, IDictionary<string, object>? Metadata = null);
