using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;
using System.Text.RegularExpressions;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// Neo4j-backed keyword retrieval. Maintains <c>:KeywordChunk</c>
/// nodes with a full-text index on <c>content</c>, <c>title</c>, <c>sectionPath</c> and <c>collectionName</c> (the vector store
/// name), so the index itself narrows a search to one collection and BM25 scores the text. The analyzer of the index is
/// <c>standard-folding</c> unless another is given: it ignores case and accents and does no stemming. <c>IndexAsync</c>/<c>DeleteAsync</c>
/// manage the keyword index nodes; <c>SearchAsync</c> uses
/// <c>db.index.fulltext.queryNodes</c> for proper term-frequency scoring
/// instead of the naive <c>CONTAINS</c> fallback.
/// </summary>
/// <remarks>
/// The index is <c>keywordChunkText_</c> followed by the analyzer name (dashes as underscores), so another analyzer builds a new
/// index from the nodes already stored. Databases filled by an earlier version have the index <c>keywordChunkContentByCollection</c>
/// or <c>keywordChunkContent</c>; it answers until the new one is online, after which it is no longer read and an operator may
/// drop it. The first use also adds a uniqueness constraint on (collectionName, chunkId) and an index on
/// (collectionName, documentId); a database that already holds duplicate chunks gets a plain index instead of the constraint.
/// </remarks>
public sealed partial class Neo4jKeywordRetrievalBackend : IKeywordRetrievalBackend
{
    /// <summary>The analyzer used when none is given: lower case and no accents, no stemming.</summary>
    public const string DefaultAnalyzer = "standard-folding";

    private const string ContentByCollectionIndexName = "keywordChunkContentByCollection";
    private const string ContentOnlyIndexName = "keywordChunkContent";
    private const int IndexOverFetch = 5;
    private const int MinimumIndexHits = 500;
    private const string ChunkKeyName = "keywordChunkKey";
    private const string DocumentIndexName = "keywordChunkDocument";
    private const int IndexWaitSeconds = 30;
    private const string Label = "KeywordChunk";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly IDriver _driver;
    private readonly string _analyzer;
    private readonly string _indexName;
    private int _indexEnsured;
    private volatile bool _textIndexOnline;

    /// <inheritdoc/>
    /// <remarks>Always <see langword="true"/>: the index is kept in Neo4j.</remarks>
    public bool IsDurable => true;

    /// <summary>Creates the backend over an existing driver with the <see cref="DefaultAnalyzer"/>; the backend never disposes the driver. The indexes are created lazily, on the first index or search call.</summary>
    /// <param name="driver">Driver of the Neo4j cluster that holds the keyword nodes.</param>
    public Neo4jKeywordRetrievalBackend(IDriver driver)
        : this(driver, DefaultAnalyzer)
    {
    }

    /// <summary>Creates the backend with a full-text analyzer of the server, for example <c>portuguese</c> or <c>english</c> for stemming.</summary>
    /// <param name="driver">Driver of the Neo4j cluster that holds the keyword nodes.</param>
    /// <param name="analyzer">The analyzer name, as <c>db.index.fulltext.listAvailableAnalyzers</c> reports it.</param>
    /// <exception cref="ArgumentException">The name is empty or has characters other than letters, digits, dashes and underscores.</exception>
    public Neo4jKeywordRetrievalBackend(IDriver driver, string analyzer)
    {
        if (string.IsNullOrEmpty(analyzer) || !AnalyzerName().IsMatch(analyzer))
        {
            throw new ArgumentException("The analyzer name may hold only letters, digits, dashes and underscores.", nameof(analyzer));
        }

        _driver = driver;
        _analyzer = analyzer;
        _indexName = "keywordChunkText_" + analyzer.Replace('-', '_');
    }

    /// <inheritdoc/>
    /// <remarks>Merges a <c>:KeywordChunk</c> node keyed by (<paramref name="collectionName"/>, <paramref name="chunkId"/>), so indexing an existing chunk replaces its fields. Of the metadata only the document id, title, file name, chunk index, section path and block type keys (<see cref="RagMetadataKeys"/>) are stored, as text (the chunk index as an integer); other keys are ignored.</remarks>
    public Task IndexAsync(
        string collectionName,
        string chunkId,
        string content,
        IDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
        => IndexBatchAsync(collectionName, [new KeywordIndexEntry(chunkId, content, metadata)], cancellationToken);

    /// <inheritdoc/>
    /// <remarks>One write transaction for all the entries, with the same fields as <see cref="IndexAsync"/>.</remarks>
    public async Task IndexBatchAsync(
        string collectionName,
        IReadOnlyList<KeywordIndexEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        cancellationToken.ThrowIfCancellationRequested();
        if (entries.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);

        var rows = entries.Select(ToRow).ToList();
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                UNWIND $rows AS row
                MERGE (k:KeywordChunk {collectionName: $collectionName, chunkId: row.chunkId})
                SET k.content = row.content,
                    k.documentId = row.documentId,
                    k.title = row.title,
                    k.fileName = row.fileName,
                    k.chunkIndex = row.chunkIndex,
                    k.sectionPath = row.sectionPath,
                    k.blockType = row.blockType
                """,
                new { collectionName, rows });
            return true;
        });
    }

    private static Dictionary<string, object?> ToRow(KeywordIndexEntry entry)
    {
        var metadata = entry.Metadata;
        string? Text(string key) => metadata?.TryGetValue(key, out var value) == true ? value?.ToString() : null;
        return new Dictionary<string, object?>
        {
            ["chunkId"] = entry.ChunkId,
            ["content"] = entry.Content,
            ["documentId"] = Text(RagMetadataKeys.DocumentId),
            ["title"] = Text(RagMetadataKeys.Title),
            ["fileName"] = Text(RagMetadataKeys.FileName),
            ["chunkIndex"] = metadata?.TryGetValue(RagMetadataKeys.ChunkIndex, out var index) == true && index is not null
                ? Convert.ToInt64(index, System.Globalization.CultureInfo.InvariantCulture)
                : null,
            ["sectionPath"] = Text(RagMetadataKeys.SectionPath),
            ["blockType"] = Text(RagMetadataKeys.BlockTypes),
        };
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
    /// <remarks>Deletes the <c>:KeywordChunk</c> nodes of the collection whose <c>documentId</c> matches, in one write transaction. Needs a real Neo4j to be exercised.</remarks>
    public async Task DeleteByDocumentAsync(
        string collectionName,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MATCH (k:KeywordChunk {collectionName: $collectionName, documentId: $documentId})
                DETACH DELETE k
                """,
                new { collectionName, documentId });
            return true;
        });
    }

    /// <inheritdoc/>
    /// <remarks>Deletes every <c>:KeywordChunk</c> node of the collection in one write transaction. Needs a real Neo4j to be exercised.</remarks>
    public async Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MATCH (k:KeywordChunk {collectionName: $collectionName})
                DETACH DELETE k
                """,
                new { collectionName });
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
    /// index, so no Lucene syntax of the caller reaches it; a query with no token returns an empty list. The index is asked for the
    /// collection as well as the terms (without adding to the score); the exact collection and the optional document are then
    /// filtered on its hits. The score is the one the index reports. Results carry the source <c>keyword</c>.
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

        await EnsureSchemaAsync(cancellationToken);
        var indexName = await SearchIndexAsync(cancellationToken);
        var indexQuery = indexName == _indexName ? ScopeToCollection(collectionName, $"(content:({safeQuery}) title:({safeQuery})^0.5 sectionPath:({safeQuery})^0.5)")
            : indexName == ContentByCollectionIndexName ? ScopeToCollection(collectionName, $"content:({safeQuery})")
            : safeQuery;

        // The index stops early only when its own query already narrows to the collection and no document is filtered afterwards. It
        // is asked for several times the wanted number, so a collection whose name shares words with another still fills the list.
        var indexOptions = new Dictionary<string, object>();
        if (documentId is null && indexName != ContentOnlyIndexName)
        {
            indexOptions["limit"] = Math.Max((long)limit * IndexOverFetch, MinimumIndexHits);
        }

        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                CALL db.index.fulltext.queryNodes($indexName, $query, $indexOptions)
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
                ORDER BY score DESC, chunkId
                LIMIT $limit
                """,
                new
                {
                    indexName,
                    query = indexQuery,
                    collectionName,
                    documentId,
                    limit,
                    indexOptions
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

    // The collection clause carries the boost 0, so the score stays that of the text terms. The phrase is matched over the
    // analyzed words, so another collection with the same words can pass: the exact name is still filtered on the hits.
    private static string ScopeToCollection(string collectionName, string textClauses)
    {
        if (!WordToken().IsMatch(collectionName))
        {
            return textClauses;
        }

        var escaped = collectionName.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"+collectionName:\"{escaped}\"^0 +{textClauses}";
    }

    private async Task<string> SearchIndexAsync(CancellationToken cancellationToken)
    {
        if (_textIndexOnline)
        {
            return _indexName;
        }

        string[] earlier = [ContentByCollectionIndexName, ContentOnlyIndexName];
        await using var session = _driver.AsyncSession();
        var online = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                "SHOW FULLTEXT INDEXES YIELD name, state WHERE name IN $names RETURN name, state",
                new { names = new[] { _indexName }.Concat(earlier).ToArray() });
            var found = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var record in cursor)
            {
                if (record["state"].As<string>() == "ONLINE")
                {
                    found.Add(record["name"].As<string>());
                }
            }

            return found;
        }).WaitAsync(cancellationToken);

        if (!online.Contains(_indexName))
        {
            // An existing database is still filling the new index: an earlier one has every node.
            if (earlier.FirstOrDefault(online.Contains) is { } previous)
            {
                return previous;
            }

            await session.ExecuteReadAsync(async tx =>
            {
                var cursor = await tx.RunAsync(
                    "CALL db.awaitIndex($name, $seconds)", new { name = _indexName, seconds = IndexWaitSeconds });
                await cursor.ConsumeAsync();
                return true;
            }).WaitAsync(cancellationToken);
        }

        _textIndexOnline = true;
        return _indexName;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordToken();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z")]
    private static partial Regex AnalyzerName();

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _indexEnsured) == 1)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        // The analyzer name was validated by the constructor: schema commands take no parameter for it.
        await RunSchemaAsync(
            $"CREATE FULLTEXT INDEX {_indexName} IF NOT EXISTS "
            + $"FOR (n:{Label}) ON EACH [n.content, n.title, n.sectionPath, n.collectionName] "
            + $"OPTIONS {{indexConfig: {{`fulltext.analyzer`: '{_analyzer}'}}}}");
        try
        {
            await RunSchemaAsync(
                $"CREATE CONSTRAINT {ChunkKeyName} IF NOT EXISTS FOR (n:{Label}) REQUIRE (n.collectionName, n.chunkId) IS UNIQUE");
        }
        catch (Neo4jException exception) when (exception.Code.Contains("Schema", StringComparison.OrdinalIgnoreCase))
        {
            // Duplicate chunks of an earlier version refuse the constraint; a plain index still serves the lookups.
            await RunSchemaAsync(
                $"CREATE INDEX {ChunkKeyName}Lookup IF NOT EXISTS FOR (n:{Label}) ON (n.collectionName, n.chunkId)");
        }

        await RunSchemaAsync(
            $"CREATE INDEX {DocumentIndexName} IF NOT EXISTS FOR (n:{Label}) ON (n.collectionName, n.documentId)");

        Interlocked.Exchange(ref _indexEnsured, 1);
    }

    private async Task RunSchemaAsync(string statement)
    {
        await using var session = _driver.AsyncSession();
        try
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                var cursor = await tx.RunAsync(statement);
                await cursor.ConsumeAsync();
                return true;
            });
        }
        catch (ClientException exception) when (exception.Code.Contains("AlreadyExists", StringComparison.OrdinalIgnoreCase))
        {
            // Another instance created it between the existence check of IF NOT EXISTS and its own creation.
        }
    }
}
