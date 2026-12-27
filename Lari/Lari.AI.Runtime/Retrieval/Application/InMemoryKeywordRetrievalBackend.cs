using System.Collections.Concurrent;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// A keyword retrieval backend whose index lives in this process. It is lost on restart and not shared between replicas.
/// </summary>
public sealed class InMemoryKeywordRetrievalBackend : IKeywordRetrievalBackend
{
    private readonly ConcurrentDictionary<string, List<KeywordDocument>> _documents = new();

    /// <inheritdoc />
    public bool IsDurable => false;

    /// <inheritdoc />
    public Task IndexAsync(
        string collectionName,
        string documentId,
        string content,
        IDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var docs = _documents.GetOrAdd(collectionName, _ => []);
        var terms = Tokenize(content);
        // The list is shared with concurrent searches and deletes; every access is guarded by it.
        lock (docs)
        {
            // A chunk id is indexed once: indexing it again replaces the earlier entry.
            docs.RemoveAll(d => d.Id == documentId);
            docs.Add(new KeywordDocument(documentId, content, terms, metadata));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteAsync(
        string collectionName,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (_documents.TryGetValue(collectionName, out var docs))
        {
            lock (docs)
            {
                docs.RemoveAll(d => d.Id == documentId);
            }
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteByDocumentAsync(
        string collectionName,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (_documents.TryGetValue(collectionName, out var docs))
        {
            lock (docs)
            {
                docs.RemoveAll(d => d.Metadata?.TryGetValue(RagMetadataKeys.DocumentId, out var value) == true
                    && value?.ToString() == documentId);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
    {
        _documents.TryRemove(collectionName, out _);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        CancellationToken cancellationToken = default)
        => SearchAsync(collectionName, query, limit, null, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        string? documentId,
        CancellationToken cancellationToken = default)
    {
        if (!_documents.TryGetValue(collectionName, out var docs))
        {
            return Task.FromResult<IReadOnlyList<RankedResult>>([]);
        }

        var queryTerms = Tokenize(query);
        KeywordDocument[] snapshot;
        lock (docs)
        {
            snapshot = docs.ToArray();
        }

        var results = snapshot
            .Where(doc => documentId is null
                || doc.Metadata?.TryGetValue(RagMetadataKeys.DocumentId, out var value) == true
                    && value?.ToString() == documentId)
            .Select(doc => new
            {
                Document = doc,
                Score = CalculateScore(queryTerms, doc.Terms)
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(limit)
            .Select(x => new RankedResult(
                x.Document.Id,
                x.Document.Content,
                x.Score,
                "keyword",
                x.Document.Metadata))
            .ToList();

        return Task.FromResult<IReadOnlyList<RankedResult>>(results);
    }

    private static List<string> Tokenize(string text)
    {
        return text
            .ToLowerInvariant()
            .Split([' ', '\n', '\r', '\t', '.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '"', '\''],
                StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 2)
            .ToList();
    }

    private static double CalculateScore(List<string> queryTerms, List<string> documentTerms)
    {
        if (queryTerms.Count == 0 || documentTerms.Count == 0)
        {
            return 0;
        }

        var matches = queryTerms.Count(qt => documentTerms.Contains(qt));
        return (double)matches / queryTerms.Count;
    }

    private sealed record KeywordDocument(
        string Id,
        string Content,
        List<string> Terms,
        IDictionary<string, object>? Metadata);
}
