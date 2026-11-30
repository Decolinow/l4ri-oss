using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;
using System.Text.RegularExpressions;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// Neo4j-backed keyword retrieval. Maintains <c>:KeywordChunk</c>
/// nodes with a full-text index on <c>content</c> for BM25 scoring, scoped by
/// <c>collectionName</c> (the vector store name). <c>IndexAsync</c>/<c>DeleteAsync</c>
/// manage the keyword index nodes; <c>SearchAsync</c> uses
/// <c>db.index.fulltext.queryNodes</c> for proper term-frequency scoring
/// instead of the naive <c>CONTAINS</c> fallback.
/// </summary>
public sealed partial class Neo4jKeywordRetrievalBackend : IKeywordRetrievalBackend
{
    private const string FullTextIndexName = "keywordChunkContent";
    private const string Label = "KeywordChunk";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly IDriver _driver;
    private int _indexEnsured;

    /// <inheritdoc/>
    /// <remarks>Always <see langword="true"/>: the index is kept in Neo4j.</remarks>
    public bool IsDurable => true;

    /// <summary>Creates the backend over an existing driver; the backend never disposes it. The full-text index is created lazily, on the first index or search call.</summary>
    /// <param name="driver">Driver of the Neo4j cluster that holds the keyword nodes.</param>
    public Neo4jKeywordRetrievalBackend(IDriver driver)
    {
        _driver = driver;
    }

    /// <inheritdoc/>
    /// <remarks>Merges a <c>:KeywordChunk</c> node keyed by (<paramref name="collectionName"/>, <paramref name="chunkId"/>), so indexing an existing chunk replaces its fields. Of the metadata only the document id, title, file name, chunk index, section path and block type keys (<see cref="RagMetadataKeys"/>) are stored, as text (the chunk index as an integer); other keys are ignored.</remarks>
    public async Task IndexAsync(
        string collectionName,
        string chunkId,
        string content,
        IDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureFullTextIndexAsync(cancellationToken);

        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MERGE (k:KeywordChunk {collectionName: $collectionName, chunkId: $chunkId})
                SET k.content = $content,
                    k.documentId = $documentId,
                    k.title = $title,
                    k.fileName = $fileName,
                    k.chunkIndex = $chunkIndex,
                    k.sectionPath = $sectionPath,
                    k.blockType = $blockType
                """,
                new
                {
                    collectionName,
                    chunkId,
                    content,
                    documentId = metadata?.TryGetValue(RagMetadataKeys.DocumentId, out var d) == true ? d?.ToString() : null,
                    title = metadata?.TryGetValue(RagMetadataKeys.Title, out var t) == true ? t?.ToString() : null,
                    fileName = metadata?.TryGetValue(RagMetadataKeys.FileName, out var fn) == true ? fn?.ToString() : null,
                    chunkIndex = metadata?.TryGetValue(RagMetadataKeys.ChunkIndex, out var ci) == true && ci is not null
                        ? (long?)Convert.ToInt64(ci, System.Globalization.CultureInfo.InvariantCulture)
                        : null,
                    sectionPath = metadata?.TryGetValue(RagMetadataKeys.SectionPath, out var sp) == true ? sp?.ToString() : null,
                    blockType = metadata?.TryGetValue(RagMetadataKeys.BlockTypes, out var bt) == true ? bt?.ToString() : null
                });
            return true;
        });
    }

    /// <inheritdoc/>
    /// <remarks>Deleting a chunk that is not indexed is not an error.</remarks>
    public async Task DeleteAsync(
        string collectionName,
        string chunkId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MATCH (k:KeywordChunk {collectionName: $collectionName, chunkId: $chunkId})
                DETACH DELETE k
                """,
                new { collectionName, chunkId });
            return true;
        });
    }

    /// <inheritdoc/>
    /// <remarks>Same as the overload with a document id, without the document filter.</remarks>
    public Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        CancellationToken cancellationToken = default)
        => SearchAsync(collectionName, query, limit, null, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// The query is reduced to at most 32 distinct lower-case word tokens (letters and digits) joined into an OR query for the full-text
    /// index, so no Lucene syntax of the caller reaches it; a query with no token returns an empty list. The collection and the optional
    /// document are filtered on the hits of the index, and the score is the one the index reports. Results carry the source <c>keyword</c>.
    /// The read has a 30 second timeout.
    /// </remarks>
    public async Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        string? documentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The query is user text, but the index parses Lucene syntax: only the word terms are passed on.
        var safeQuery = ToSafeLuceneQuery(query);
        if (safeQuery is null)
        {
            return [];
        }

        await EnsureFullTextIndexAsync(cancellationToken);

        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                CALL db.index.fulltext.queryNodes($indexName, $query)
                YIELD node, score
                WHERE node:KeywordChunk AND node.collectionName = $collectionName
                  AND ($documentId IS NULL OR node.documentId = $documentId)
                RETURN node.chunkId AS chunkId,
                       node.content AS content,
                       node.documentId AS documentId,
                       node.title AS title,
                       node.fileName AS fileName,
                       node.chunkIndex AS chunkIndex,
                       node.sectionPath AS sectionPath,
                       node.blockType AS blockType,
                       score
                LIMIT $limit
                """,
                new
                {
                    indexName = FullTextIndexName,
                    query = safeQuery,
                    collectionName,
                    documentId,
                    limit
                });

            var results = new List<RankedResult>();
            await foreach (var record in cursor)
            {
                var chunkId = record["chunkId"].As<string>();
                var content = record["content"].As<string>();
                var score = record["score"].As<double>();
                var documentId = record["documentId"].As<string?>();
                var title = record["title"].As<string?>();
                var fileName = record["fileName"].As<string?>();
                var chunkIndex = record["chunkIndex"].As<long?>();
                var sectionPath = record["sectionPath"].As<string?>();
                var blockType = record["blockType"].As<string?>();

                var metadata = new Dictionary<string, object>();
                if (documentId is not null)
                {
                    metadata[RagMetadataKeys.DocumentId] = documentId;
                }
                if (title is not null)
                {
                    metadata[RagMetadataKeys.Title] = title;
                }
                if (fileName is not null)
                {
                    metadata[RagMetadataKeys.FileName] = fileName;
                }
                if (chunkIndex.HasValue)
                {
                    metadata[RagMetadataKeys.ChunkIndex] = (int)chunkIndex.Value;
                }
                if (sectionPath is not null)
                {
                    metadata[RagMetadataKeys.SectionPath] = sectionPath;
                }
                if (blockType is not null)
                {
                    metadata[RagMetadataKeys.BlockTypes] = blockType;
                }

                results.Add(new RankedResult(chunkId, content, score, "keyword", metadata));
            }

            return (IReadOnlyList<RankedResult>)results;
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Turns free text into a Lucene query of its word tokens: lower-cased (so AND, OR and NOT are plain terms), distinct, at most 32,
    /// joined by spaces (an OR query). Null when there is no token.
    /// </summary>
    internal static string? ToSafeLuceneQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var terms = WordToken().Matches(query)
            .Select(match => match.Value.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(32)
            .ToArray();
        return terms.Length == 0 ? null : string.Join(' ', terms);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordToken();

    private async Task EnsureFullTextIndexAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _indexEnsured) == 1)
        {
            return;
        }

        await using var session = _driver.AsyncSession();
        try
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    $"""
                    CREATE FULLTEXT INDEX {FullTextIndexName} IF NOT EXISTS
                    FOR (n:{Label}) ON EACH [n.content]
                    """,
                    (object?)null);
                return true;
            });
        }
        catch (ClientException exception) when (exception.Code.Contains("AlreadyExists", StringComparison.OrdinalIgnoreCase))
        {
            // Another instance created the index between the existence check of IF NOT EXISTS and its own creation.
        }

        Interlocked.Exchange(ref _indexEnsured, 1);
    }
}
