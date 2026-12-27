using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Core.Billing;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// The default <see cref="IRagService"/>: embeds documents and writes them to a vector store in batches, and searches them.
/// </summary>
public sealed class DefaultRagService : IRagService, IRagProfiledSearch, IRagMultiQuerySearch, ITunedVectorSearch
{
    /// <summary>Vector store searches of one request that run at the same time.</summary>
    private const int ParallelSearches = 4;

    /// <summary>Documents embedded and written per call, so one large ingest stays inside provider input and message size limits.</summary>
    private const int IngestBatchSize = 64;

    private readonly IVectorStore _vectorStore;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;
    private readonly IEmbeddingUsageTracker? _usageTracker;
    private readonly string? _tenantId;
    private readonly string? _embeddingModuleName;
    private readonly EmbeddingUsagePurposes _purposes;

    /// <param name="purposes">
    /// The ledger purposes of the embeddings this service records. Null records collection usage
    /// (<see cref="EmbeddingUsagePurpose.RagIngest"/> / <see cref="EmbeddingUsagePurpose.RagSearch"/>); long-term memory passes
    /// <see cref="EmbeddingUsagePurposes.Memory"/>.
    /// </param>
    public DefaultRagService(
        IVectorStore vectorStore,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        IEmbeddingUsageTracker? usageTracker = null,
        string? tenantId = null,
        string? embeddingModuleName = null,
        EmbeddingUsagePurposes? purposes = null)
    {
        _purposes = purposes ?? EmbeddingUsagePurposes.Rag;
        _vectorStore = vectorStore;
        _embeddingGenerator = embeddingGenerator;
        _usageTracker = usageTracker;
        _tenantId = tenantId;
        _embeddingModuleName = embeddingModuleName;
    }

    /// <summary>
    /// Names the embedder for an error message: the module that serves it (the host generator when none), and the model id its
    /// metadata reports when there is one, for example <c>aws-bedrock (amazon.titan-embed-text-v2:0)</c>.
    /// </summary>
    internal IEmbeddingGenerator<string, Embedding<float>> Embedder => _embeddingGenerator;

    /// <summary>The module the usage is recorded under; <c>null</c> for the host generator.</summary>
    internal string? EmbeddingModuleName => _embeddingModuleName;

    internal string EmbedderDescription
    {
        get
        {
            var module = string.IsNullOrWhiteSpace(_embeddingModuleName) ? "the host embedding generator" : _embeddingModuleName;
            var modelId = _embeddingGenerator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId;
            return string.IsNullOrWhiteSpace(modelId) ? module : $"{module} ({modelId})";
        }
    }

    /// <summary>The module that serves the embeddings: its name, or <c>host</c> for the host generator.</summary>
    internal string EmbedderModule => string.IsNullOrWhiteSpace(_embeddingModuleName) ? "host" : _embeddingModuleName;

    /// <summary>The model id the embedder reports, or its provider name; <c>null</c> when it reports neither.</summary>
    internal string? EmbedderModel
    {
        get
        {
            var metadata = _embeddingGenerator.GetService<EmbeddingGeneratorMetadata>();
            return !string.IsNullOrWhiteSpace(metadata?.DefaultModelId)
                ? metadata.DefaultModelId
                : string.IsNullOrWhiteSpace(metadata?.ProviderName) ? null : metadata.ProviderName;
        }
    }

    /// <inheritdoc />
    public async Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
    {
        var docs = documents.ToList();
        if (docs.Count == 0) return;

        // Batches run one after the other: parallel calls would only hit provider rate limits sooner.
        foreach (var batch in docs.Chunk(IngestBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var embeddingInputs = batch.Select(BuildEmbeddingInput).ToArray();
            var embeddings = await _embeddingGenerator.GenerateAsync(
                embeddingInputs,
                EmbeddingTask.ForDocument(),
                cancellationToken);

            await ReportUsageAsync(
                _purposes.Ingest,
                embeddings,
                embeddingInputs,
                collectionName,
                cancellationToken);

            var records = batch.Select((doc, index) => ToRecord(doc, embeddings[index].Vector));

            await _vectorStore.UpsertAsync(collectionName, records, cancellationToken);
        }
    }

    /// <summary>The point stored for a chunk: the vector, the metadata and the chunk text.</summary>
    internal static VectorRecord ToRecord(RagDocument document, ReadOnlyMemory<float> vector)
    {
        var metadata = document.Metadata is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(document.Metadata);
        metadata[RagMetadataKeys.Content] = document.Content;
        return new VectorRecord(document.Id, vector, metadata);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName,
        string query,
        int limit = 5,
        CancellationToken cancellationToken = default)
        => SearchCoreAsync(
            collectionName,
            query,
            limit,
            filter: null,
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName,
        string query,
        IDictionary<string, object> filter,
        int limit = 5,
        CancellationToken cancellationToken = default)
        => SearchCoreAsync(
            collectionName,
            query,
            limit,
            filter,
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName,
        string query,
        IDictionary<string, object>? filter,
        int limit,
        RagScoreProfile profile,
        CancellationToken cancellationToken)
        => SearchCoreAsync(collectionName, query, limit, filter, cancellationToken, profile);

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyList<RagQueryResult>>> SearchManyAsync(
        string collectionName,
        IReadOnlyList<string> queries,
        string lexicalQuery,
        IDictionary<string, object>? filter,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(lexicalQuery);
        ArgumentNullException.ThrowIfNull(queries);
        if (queries.Count == 0)
        {
            return [];
        }

        var embeddings = await EmbedQueriesAsync(collectionName, queries, cancellationToken);
        return await SearchStoreManyAsync(
            collectionName, embeddings.Select(embedding => embedding.Vector).ToList(), lexicalQuery, filter, limit, false, cancellationToken);
    }

    /// <inheritdoc />
    async Task<IReadOnlyList<IReadOnlyList<RagQueryResult>>> ITunedVectorSearch.SearchTunedAsync(
        string collectionName,
        IReadOnlyList<string> queries,
        IDictionary<string, object>? filter,
        int limit,
        VectorQueryOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        if (queries.Count == 0)
        {
            return [];
        }

        var vectors = new List<ReadOnlyMemory<float>>(queries.Count);
        if (options.HypotheticalAsDocument && queries.Count > 1)
        {
            vectors.Add((await EmbedQueriesAsync(collectionName, [queries[0]], cancellationToken))[0].Vector);
            var answers = queries.Skip(1).ToList();
            var embeddings = await _embeddingGenerator.GenerateAsync(answers, EmbeddingTask.ForDocument(), cancellationToken);
            await ReportUsageAsync(_purposes.Search, embeddings, answers, collectionName, cancellationToken);
            vectors.AddRange(embeddings.Select(embedding => embedding.Vector));
        }
        else
        {
            vectors.AddRange((await EmbedQueriesAsync(collectionName, queries, cancellationToken)).Select(embedding => embedding.Vector));
        }

        return await SearchStoreManyAsync(
            collectionName, vectors, queries[0], filter, limit, options.LexicalIncludesContent, cancellationToken);
    }

    private async Task<IReadOnlyList<IReadOnlyList<RagQueryResult>>> SearchStoreManyAsync(
        string collectionName,
        IReadOnlyList<ReadOnlyMemory<float>> vectors,
        string lexicalQuery,
        IDictionary<string, object>? filter,
        int limit,
        bool lexicalIncludesContent,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(ParallelSearches);
        return await Task.WhenAll(vectors.Select(async vector =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await SearchVectorStoreAsync(
                    collectionName, vector, lexicalQuery, limit, filter, RagScoreProfile.Collection, cancellationToken,
                    lexicalIncludesContent);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task<IReadOnlyList<RagQueryResult>> SearchCoreAsync(
        string collectionName,
        string query,
        int limit,
        IDictionary<string, object>? filter,
        CancellationToken cancellationToken,
        RagScoreProfile profile = RagScoreProfile.Collection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var queryEmbedding = await EmbedQueriesAsync(collectionName, [query], cancellationToken);
        return await SearchVectorStoreAsync(
            collectionName, queryEmbedding[0].Vector, query, limit, filter, profile, cancellationToken);
    }

    private async Task<GeneratedEmbeddings<Embedding<float>>> EmbedQueriesAsync(
        string collectionName,
        IReadOnlyList<string> queries,
        CancellationToken cancellationToken)
    {
        var embeddings = await _embeddingGenerator.GenerateAsync(queries, EmbeddingTask.ForQuery(), cancellationToken);

        await ReportUsageAsync(
            _purposes.Search,
            embeddings,
            queries,
            collectionName,
            cancellationToken);
        return embeddings;
    }

    private async Task<IReadOnlyList<RagQueryResult>> SearchVectorStoreAsync(
        string collectionName,
        ReadOnlyMemory<float> vector,
        string query,
        int limit,
        IDictionary<string, object>? filter,
        RagScoreProfile profile,
        CancellationToken cancellationToken,
        bool lexicalIncludesContent = false)
    {
        var resultLimit = Math.Clamp(limit, 1, 100);
        var candidateLimit = Math.Min(resultLimit * 4, 100);
        var searchParams = new VectorSearchParams(
            vector,
            Limit: candidateLimit,
            Filter: filter);
        var results = await _vectorStore.SearchAsync(collectionName, searchParams, cancellationToken);

        return results
            .Select(result =>
            {
                var metadata = new Dictionary<string, object>(result.Metadata)
                {
                    ["vectorSimilarity"] = result.Score
                };
                return (
                    result.Id,
                    Query: new RagQueryResult(
                        GetMetadataText(result.Metadata, RagMetadataKeys.Content),
                        CalculateEnrichedScore(result, query, profile, lexicalIncludesContent),
                        metadata));
            })
            // ties used to resolve by the vector
            // store's return order — an implementation detail, not a documented
            // design choice, and not necessarily stable across store
            // implementations or calls. Breaking ties by vector-store id gives a
            // deterministic, reproducible order.
            .OrderByDescending(x => x.Query.Score)
            .ThenBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Query)
            .Take(resultLimit)
            .ToList();
    }

    private async Task ReportUsageAsync(
        EmbeddingUsagePurpose purpose,
        GeneratedEmbeddings<Embedding<float>> embeddings,
        IReadOnlyList<string> inputs,
        string collectionName,
        CancellationToken cancellationToken)
    {
        // A vector served from the cache made no provider call, so nothing is billed for it.
        if (_usageTracker is null || _tenantId is null || CachingEmbeddingGenerator.IsCached(embeddings))
        {
            return;
        }

        // Some providers report no token count for embeddings (for example gemini-embedding-001 on the Gemini API). The call
        // is still billed, so it is counted with an estimate of about four characters per token instead of being left out of
        // the usage ledger, the analytics and the token budgets.
        var reported = embeddings.Usage?.TotalTokenCount ?? 0;
        var tokens = reported > 0 ? reported : EstimateTokens(inputs);

        // Local to this method: an AsyncLocal set in an async method does not flow back to its caller.
        DefaultEmbeddingUsageTracker.CurrentReportedCost.Value = embeddings.Usage is { } usage ? ProviderUsage.ReportedCost(usage) : null;
        await _usageTracker.TrackAsync(
            purpose,
            _tenantId,
            (int)Math.Clamp(tokens, 0, int.MaxValue),
            moduleName: _embeddingModuleName
                ?? EmbeddingGeneratorMetadataExtensions.GetProviderName(_embeddingGenerator),
            model: embeddings.Count > 0 ? embeddings[0].ModelId : null,
            collectionName: collectionName,
            cancellationToken: cancellationToken,
            isEstimated: reported <= 0);
    }

    /// <summary>About four characters per token, at least one token per non-empty input. Only used when the provider reports no usage.</summary>
    internal static long EstimateTokens(IEnumerable<string> inputs)
        => inputs.Where(input => !string.IsNullOrEmpty(input)).Sum(input => Math.Max(1L, (input.Length + 3L) / 4L));

    private static string BuildEmbeddingInput(RagDocument document)
        => BuildEmbeddingInput(document.Content, document.Metadata);

    /// <summary>The text that is embedded for a chunk: its content with the title, description, tags and section of its document.</summary>
    internal static string BuildEmbeddingInput(string content, IDictionary<string, object>? metadata)
    {
        if (metadata is null)
        {
            return content;
        }

        var title = GetMetadataText(metadata, RagMetadataKeys.Title);
        var description = GetMetadataText(metadata, RagMetadataKeys.Description);
        var tags = GetMetadataText(metadata, RagMetadataKeys.Tags);
        // Only the first chunk of a section holds its heading, so the path is part of every chunk's embedded text.
        var section = GetMetadataText(metadata, RagMetadataKeys.SectionPath);
        return string.Join(
            "\n",
            new[]
            {
                string.IsNullOrWhiteSpace(title) ? null : $"Title: {title}",
                string.IsNullOrWhiteSpace(description) ? null : $"Description: {description}",
                string.IsNullOrWhiteSpace(tags) ? null : $"Tags: {tags}",
                string.IsNullOrWhiteSpace(section) ? null : $"Section: {section}",
                $"Content: {content}"
            }.Where(value => value is not null));
    }

    internal static double CalculateEnrichedScore(
        VectorSearchResult result,
        string query,
        RagScoreProfile profile = RagScoreProfile.Collection,
        bool lexicalIncludesContent = false)
    {
        var importance = GetImportance(result.Metadata);
        var metadataText = string.Join(
            " ",
            GetMetadataText(result.Metadata, RagMetadataKeys.Title),
            GetMetadataText(result.Metadata, RagMetadataKeys.Description),
            GetMetadataText(result.Metadata, RagMetadataKeys.Tags),
            lexicalIncludesContent ? GetMetadataText(result.Metadata, RagMetadataKeys.Content) : string.Empty);
        // whole-word tokenization instead of raw
        // substring Contains — avoids false positives from partial-word collisions
        // ("cat" no longer matches "category") and false negatives from
        // punctuation-attached terms ("pricing?" now matches "pricing"). The
        // length filter was raised from ">2" to ">=2" so short-but-meaningful
        // terms ("AI", "ID") aren't silently dropped from the lexical signal.
        var queryTerms = LexicalTokenizer.Tokenize(query)
            .Where(term => term.Length >= 2)
            .ToArray();

        // D8: Calculate heading match ratio (fraction of query terms found in section path)
        var sectionPath = GetMetadataText(result.Metadata, RagMetadataKeys.SectionPath);
        var sectionTokens = LexicalTokenizer.Tokenize(sectionPath);
        var headingMatchRatio = queryTerms.Length == 0
            ? 0.0
            : (double)queryTerms.Count(sectionTokens.Contains) / queryTerms.Length;

        // D8: Calculate term match ratio (fraction of query terms found in metadata text)
        var metadataTokens = LexicalTokenizer.Tokenize(metadataText);
        var termMatchRatio = queryTerms.Length == 0
            ? 0.0
            : (double)queryTerms.Count(metadataTokens.Contains) / queryTerms.Length;
        
        // D8: Fold heading match into lexical term (still weighted at 0.10 overall)
        // lexical = (termMatchRatio × 0.7) + (headingMatchRatio × 0.3)
        var lexicalScore = (termMatchRatio * 0.7) + (headingMatchRatio * 0.3);

        // result.Score is documented (VectorSearchResult.Score)
        // as an expected [0, 1] cosine-similarity value, but nothing here enforced that
        // contract before combining it with the other [0, 1] signals below — an
        // out-of-range vector store score (e.g. raw dot-product or L2 distance from a
        // misconfigured/non-conforming store) would silently distort the weighted sum
        // instead of just the final clamp masking an already-wrong proportion.
        // A NaN (a store that divided by a zero vector) would stay NaN through Math.Clamp and poison the ordering: it counts as 0.
        var normalizedVectorScore = double.IsFinite(result.Score) ? Math.Clamp(result.Score, 0, 1) : 0;

        if (profile == RagScoreProfile.SemanticOnly)
        {
            // No importance: the weights of similarity and lexical match are renormalised to sum to 1.
            const double total = HybridScoringDefaults.VectorWeight + HybridScoringDefaults.TertiaryWeight;
            return Math.Clamp(
                (normalizedVectorScore * HybridScoringDefaults.VectorWeight / total)
                + (lexicalScore * HybridScoringDefaults.TertiaryWeight / total),
                0,
                1);
        }

        return Math.Clamp(
            (normalizedVectorScore * HybridScoringDefaults.VectorWeight)
            + ((importance - 1) / 4d * HybridScoringDefaults.SecondaryWeight)
            + (lexicalScore * HybridScoringDefaults.TertiaryWeight),
            0,
            1);
    }

    private static int GetImportance(IDictionary<string, object> metadata)
    {
        if (!metadata.TryGetValue(RagMetadataKeys.Importance, out var value))
        {
            return 3;
        }

        return int.TryParse(value?.ToString(), out var importance)
            ? Math.Clamp(importance, 1, 5)
            : 3;
    }

    private static string GetMetadataText(
        IDictionary<string, object> metadata,
        string key)
        => metadata.TryGetValue(key, out var value)
            ? value?.ToString() ?? string.Empty
            : string.Empty;
}
