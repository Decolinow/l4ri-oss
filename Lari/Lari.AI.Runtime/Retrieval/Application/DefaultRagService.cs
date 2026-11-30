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
public sealed class DefaultRagService : IRagService, IRagProfiledSearch
{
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
    internal string EmbedderDescription
    {
        get
        {
            var module = string.IsNullOrWhiteSpace(_embeddingModuleName) ? "the host embedding generator" : _embeddingModuleName;
            var modelId = _embeddingGenerator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId;
            return string.IsNullOrWhiteSpace(modelId) ? module : $"{module} ({modelId})";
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
                cancellationToken: cancellationToken);

            await ReportUsageAsync(
                _purposes.Ingest,
                embeddings,
                embeddingInputs,
                collectionName,
                cancellationToken);

            var records = batch.Select((doc, index) =>
            {
                var metadata = doc.Metadata is null
                    ? new Dictionary<string, object>()
                    : new Dictionary<string, object>(doc.Metadata);
                metadata[RagMetadataKeys.Content] = doc.Content;

                return new VectorRecord(
                    doc.Id,
                    embeddings[index].Vector,
                    metadata
                );
            });

            await _vectorStore.UpsertAsync(collectionName, records, cancellationToken);
        }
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
        var resultLimit = Math.Clamp(limit, 1, 100);
        var queryEmbedding = await _embeddingGenerator.GenerateAsync(new[] { query }, cancellationToken: cancellationToken);

        await ReportUsageAsync(
            _purposes.Search,
            queryEmbedding,
            [query],
            collectionName,
            cancellationToken);

        var candidateLimit = Math.Min(resultLimit * 4, 100);
        var searchParams = new VectorSearchParams(
            queryEmbedding[0].Vector,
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
                        CalculateEnrichedScore(result, query, profile),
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
        if (_usageTracker is null || _tenantId is null)
        {
            return;
        }

        // Some providers report no token count for embeddings (for example gemini-embedding-001 on the Gemini API). The call
        // is still billed, so it is counted with an estimate of about four characters per token instead of being left out of
        // the usage ledger, the analytics and the token budgets.
        var reported = embeddings.Usage?.TotalTokenCount ?? 0;
        var tokens = reported > 0 ? reported : EstimateTokens(inputs);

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
    {
        if (document.Metadata is null)
        {
            return document.Content;
        }

        var metadata = document.Metadata;
        var title = GetMetadataText(metadata, RagMetadataKeys.Title);
        var description = GetMetadataText(metadata, RagMetadataKeys.Description);
        var tags = GetMetadataText(metadata, RagMetadataKeys.Tags);
        return string.Join(
            "\n",
            new[]
            {
                string.IsNullOrWhiteSpace(title) ? null : $"Title: {title}",
                string.IsNullOrWhiteSpace(description) ? null : $"Description: {description}",
                string.IsNullOrWhiteSpace(tags) ? null : $"Tags: {tags}",
                $"Content: {document.Content}"
            }.Where(value => value is not null));
    }

    internal static double CalculateEnrichedScore(
        VectorSearchResult result,
        string query,
        RagScoreProfile profile = RagScoreProfile.Collection)
    {
        var importance = GetImportance(result.Metadata);
        var metadataText = string.Join(
            " ",
            GetMetadataText(result.Metadata, RagMetadataKeys.Title),
            GetMetadataText(result.Metadata, RagMetadataKeys.Description),
            GetMetadataText(result.Metadata, RagMetadataKeys.Tags));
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
