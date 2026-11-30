using System.Collections.Concurrent;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.Samples.Common;

/// <summary>
/// A process-local keyword index for offline examples. Unlike the library's in-memory keyword backend, its order does not
/// depend on the order in which chunks were indexed (the ingestion runner indexes them in parallel): equal scores
/// are ordered by title, then chunk index, then id, so two runs rank the same. A chunk scores the sum of the inverse
/// document frequency of the query words it contains, so a rare word counts more than a common one. Words are the ones
/// <see cref="BagOfWordsEmbeddingGenerator.Words"/> counts.
/// </summary>
public sealed class LexicalKeywordBackend : IKeywordRetrievalBackend
{
    private readonly ConcurrentDictionary<string, Index> _collections = new(StringComparer.Ordinal);

    /// <summary>False: the index lives in this process and is lost when it ends.</summary>
    public bool IsDurable => false;

    /// <inheritdoc />
    public Task IndexAsync(
        string collectionName,
        string chunkId,
        string content,
        IDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var index = _collections.GetOrAdd(collectionName, _ => new Index());
        var entry = new Entry(
            chunkId,
            content,
            BagOfWordsEmbeddingGenerator.Words(content).ToHashSet(StringComparer.Ordinal),
            metadata);
        lock (index)
        {
            index.Entries[chunkId] = entry;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
    {
        if (_collections.TryGetValue(collectionName, out var index))
        {
            lock (index)
            {
                index.Entries.Remove(chunkId);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName, string query, int limit, CancellationToken cancellationToken = default)
        => SearchAsync(collectionName, query, limit, null, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName, string query, int limit, string? documentId, CancellationToken cancellationToken = default)
    {
        if (!_collections.TryGetValue(collectionName, out var index))
        {
            return Task.FromResult<IReadOnlyList<RankedResult>>([]);
        }

        Entry[] entries;
        lock (index)
        {
            entries = index.Entries.Values.ToArray();
        }

        var terms = BagOfWordsEmbeddingGenerator.Words(query).Distinct().ToList();
        var weights = terms.ToDictionary(
            term => term,
            term => Math.Log(1 + (double)entries.Length / (1 + entries.Count(entry => entry.Terms.Contains(term)))));
        var results = entries
            .Where(entry => documentId is null || MetadataText(entry, RagMetadataKeys.DocumentId) == documentId)
            .Select(entry => (Entry: entry, Score: terms.Where(entry.Terms.Contains).Sum(term => weights[term])))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => MetadataText(item.Entry, RagMetadataKeys.Title), StringComparer.Ordinal)
            .ThenBy(item => ChunkIndex(item.Entry))
            .ThenBy(item => item.Entry.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, limit))
            .Select(item => new RankedResult(item.Entry.Id, item.Entry.Content, item.Score, "keyword", item.Entry.Metadata))
            .ToList();
        return Task.FromResult<IReadOnlyList<RankedResult>>(results);
    }

    private static string MetadataText(Entry entry, string key)
        => entry.Metadata is not null && entry.Metadata.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

    private static int ChunkIndex(Entry entry)
        => int.TryParse(MetadataText(entry, RagMetadataKeys.ChunkIndex), out var index) ? index : int.MaxValue;

    private sealed record Entry(string Id, string Content, HashSet<string> Terms, IDictionary<string, object>? Metadata);

    private sealed class Index
    {
        public Dictionary<string, Entry> Entries { get; } = new(StringComparer.Ordinal);
    }
}
