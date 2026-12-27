namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Effective per-collection or per-agent retrieval configuration. Maps
/// directly onto the shared fusion/reranking primitives
/// (<c>IFusionStrategy</c>, <c>IReranker</c>) at query time. The default is vector search only, fused by reciprocal rank,
/// returning five results with no reranker and no score floor.
/// </summary>
public sealed record HybridSearchConfig
{
    /// <summary>Search the vector index (semantic similarity). On by default.</summary>
    public bool VectorEnabled { get; init; } = true;
    /// <summary>Also run the keyword (lexical) search and fuse it with the vector results. Off by default.</summary>
    public bool KeywordEnabled { get; init; }
    /// <summary>Also use the document graph (entities and their neighbourhood). Off by default; needs a graph store for the tenant.</summary>
    public bool GraphEnabled { get; init; }
    /// <summary>How the result lists of the enabled sources are merged. Reciprocal rank fusion by default.</summary>
    public FusionStrategyKind FusionType { get; init; } = FusionStrategyKind.ReciprocalRankFusion;
    /// <summary>The <c>k</c> of reciprocal rank fusion, <c>1 / (k + rank)</c> per source. A larger value flattens the difference between ranks. Used by <see cref="FusionStrategyKind.ReciprocalRankFusion"/> only.</summary>
    public double RrfK { get; init; } = 60;
    /// <summary>Weight of the vector source in <see cref="FusionStrategyKind.WeightedLinear"/> and <see cref="FusionStrategyKind.GraphVector"/>.</summary>
    public double WeightVector { get; init; } = 0.50;
    /// <summary>Weight of the keyword source in <see cref="FusionStrategyKind.WeightedLinear"/>.</summary>
    public double WeightKeyword { get; init; } = 0.25;
    /// <summary>Weight of the graph source in <see cref="FusionStrategyKind.WeightedLinear"/> and <see cref="FusionStrategyKind.GraphVector"/>.</summary>
    public double WeightGraph { get; init; } = 0.25;
    /// <summary>
    /// Share of the graph term in the score of a vector-only search that re-scores its results with the graph (0 through 1). The other
    /// terms (similarity, importance and lexical match) keep their relative proportions and share the rest. The default is 0.25.
    /// Not used when the graph is a fused source: <see cref="WeightGraph"/> weighs it there.
    /// </summary>
    public double GraphRescoreWeight { get; init; } = 0.25;
    /// <summary>Most results the retrieval returns after fusion and reranking. The service clamps the effective top-K to 1 through 100.</summary>
    public int MaxResults { get; init; } = 5;
    /// <summary>
    /// How many candidates each source is asked for and the fusion and the reranker work on, before the final list is cut to
    /// <see cref="MaxResults"/>. <see langword="null"/> uses <c>max(4 x k, 20)</c>, where k is the number of results requested; the value
    /// is never below k and never above <see cref="MaximumCandidatePool"/>. A reciprocal rank fusion rewards agreement deep in the lists,
    /// and a reranker can only promote what it is shown, so both need more candidates than the final list holds.
    /// </summary>
    public int? CandidatePoolSize { get; init; }

    /// <summary>The largest candidate pool a search works on.</summary>
    public const int MaximumCandidatePool = 100;

    /// <summary>The candidate pool of a search that returns <paramref name="topK"/> results: the configured size or <c>max(4 x k, 20)</c>, between k and <see cref="MaximumCandidatePool"/>.</summary>
    public int EffectiveCandidatePool(int topK)
    {
        var k = Math.Clamp(topK, 1, MaximumCandidatePool);
        var pool = CandidatePoolSize ?? Math.Max(4 * k, 20);
        return Math.Clamp(pool, k, MaximumCandidatePool);
    }

    /// <summary>Whether the fused list is reranked. Needs <see cref="RerankerKind"/> other than <see cref="Retrieval.Domain.RerankerKind.None"/>.</summary>
    public bool RerankerEnabled { get; init; }
    /// <summary>The reranker to use. A failing reranker keeps the fused order.</summary>
    public RerankerKind RerankerKind { get; init; } = RerankerKind.None;
    /// <summary>The chat model a <see cref="Retrieval.Domain.RerankerKind.ChatModel"/> reranker asks, by the name the tenant chat client provider knows. Null uses the host default.</summary>
    public string? RerankModelId { get; init; }

    /// <summary>
    /// Enable HyDE (Hypothetical Document Embeddings) query expansion.
    /// When enabled, the query is expanded into multiple hypothetical answer
    /// passages before retrieval to improve recall.
    /// </summary>
    public bool HyDEEnabled { get; init; }

    /// <summary>
    /// Number of hypothetical answers to generate when HyDE is enabled.
    /// </summary>
    public int HyDECount { get; init; } = 3;

    /// <summary>
    /// Latency budget for the graph source of <see cref="FusionStrategyKind.GraphVector"/>, in milliseconds. A graph search that
    /// exceeds it, or fails, is dropped and the search continues with vector results only.
    /// </summary>
    public int GraphTimeoutMilliseconds { get; init; } = 1500;

    /// <summary>
    /// Optional relevance floor: a result whose final score is below this value is dropped before the retrieval tools format
    /// the answer. <see langword="null"/> (the default, and the value of a record stored before the field existed) applies no
    /// floor, so results are exactly what they were. The score is the score of the last ranking step, so its scale depends on
    /// how the search ran: the enriched vector score (0.75 times the similarity of the vector store plus a small importance and metadata term, between 0 and 1) for a vector-only search, a reciprocal rank fusion score
    /// (<c>1 / (RrfK + rank)</c> summed over the sources), a normalized weighted score, or the score of the reranker. See the RAG
    /// guide ("Relevance floor") before choosing a value. A value must be a finite number.
    /// </summary>
    public double? MinScore { get; init; }

    /// <summary>
    /// Sends the keyword source the query without the function words of English, Portuguese and Spanish ("de", "que", "the"). Off by
    /// default. A query made of function words only is sent as typed.
    /// </summary>
    public bool KeywordDropStopWords { get; init; }

    /// <summary>Also counts the query terms found in the text of a chunk in the lexical part of the vector score, not only those in its title, description, tags and section. Off by default.</summary>
    public bool LexicalIncludesContent { get; init; }

    /// <summary>Embeds the HyDE answers as documents instead of as questions, which only matters for an embedding provider that tells the two apart. Off by default.</summary>
    public bool HyDEAnswersAsDocuments { get; init; }

    /// <summary>Deadline of the reranker in milliseconds; past it the fused order is kept and the search reports <c>reranker:failed</c>. <see langword="null"/> (the default) sets none.</summary>
    public int? RerankTimeoutMilliseconds { get; init; }

    /// <summary>How many of the best fused candidates the reranker is shown, never fewer than the results returned. <see langword="null"/> (the default) shows it the whole candidate pool.</summary>
    public int? RerankCandidateLimit { get; init; }

    /// <summary>Caps the answer of a chat-model reranker in proportion to the number of candidates. Off by default: a model that reasons before it answers spends output tokens on it.</summary>
    public bool RerankBoundedOutput { get; init; }

    /// <summary>Tells a chat-model reranker that the passages can be in any language and are judged by their meaning. Off by default.</summary>
    public bool RerankLanguageNeutralPrompt { get; init; }

    /// <summary>
    /// Joins neighbouring chunks of one document into a single passage without repeating their overlapping text, and keeps the keyword
    /// score of a passage the keyword source found. Off by default. A search can then return fewer passages than asked for.
    /// </summary>
    public bool CompactPassages { get; init; }

    /// <summary>A configuration with every default.</summary>
    public static HybridSearchConfig CreateDefault() => new();
}
