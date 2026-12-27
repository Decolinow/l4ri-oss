using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>What a fusion and rerank pass did, besides the results it returned.</summary>
/// <param name="Results">The results, at most the requested top-K.</param>
/// <param name="RerankerConfigured">Whether a reranker was set.</param>
/// <param name="Reranked">Whether the scores of <paramref name="Results"/> come from the reranker. False when none is set, when fewer than two candidates remained, when it failed, or when it returned the candidates untouched (a blocked budget).</param>
/// <param name="RerankerFailed">Whether the reranker threw and the fused order was kept.</param>
/// <param name="CandidatesRanked">How many candidates the fusion produced and the reranker was shown.</param>
public sealed record HybridRetrievalOutcome(
    IReadOnlyList<RankedResult> Results,
    bool RerankerConfigured,
    bool Reranked,
    bool RerankerFailed,
    int CandidatesRanked);

/// <summary>
/// Combines the results of several retrieval strategies: fuses them and optionally reranks the fused list.
/// </summary>
public sealed class HybridRetrievalService
{
    private readonly IFusionStrategy _fusion;
    private readonly IReranker? _reranker;
    private readonly int _maxResults;
    private readonly ILogger? _logger;
    private readonly bool _useCandidatePool;
    private readonly int? _candidatePoolSize;
    private TimeSpan? _rerankTimeout;
    private int? _rerankCandidateLimit;

    /// <summary>Creates the service; at most <paramref name="maxResults"/> results are returned.</summary>
    public HybridRetrievalService(
        IFusionStrategy fusion,
        IReranker? reranker = null,
        int maxResults = 5,
        ILogger? logger = null,
        bool useCandidatePool = false,
        int? candidatePoolSize = null)
    {
        _fusion = fusion;
        _reranker = reranker;
        _maxResults = maxResults;
        _logger = logger;
        _useCandidatePool = useCandidatePool;
        _candidatePoolSize = candidatePoolSize;
    }

    /// <summary>
    /// Builds the service from a <see cref="HybridSearchConfig"/> via
    /// <see cref="IHybridRetrievalComponentFactory"/>;
    /// <c>MaxResults</c> caps the returned top-K.
    /// </summary>
    public static HybridRetrievalService FromConfig(
        HybridSearchConfig config,
        IHybridRetrievalComponentFactory componentFactory,
        ILogger? logger = null)
        => new HybridRetrievalService(
            componentFactory.CreateFusion(config),
            componentFactory.CreateReranker(config),
            config.MaxResults,
            logger,
            useCandidatePool: true,
            candidatePoolSize: config.CandidatePoolSize).WithRerankLimits(config);

    /// <summary>
    /// Like <see cref="FromConfig"/>, but resolves the reranker for <paramref name="tenantId"/> (the chat client named by
    /// <c>RerankModelId</c> for that tenant).
    /// </summary>
    public static async ValueTask<HybridRetrievalService> FromConfigAsync(
        HybridSearchConfig config,
        IHybridRetrievalComponentFactory componentFactory,
        string tenantId,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => new HybridRetrievalService(
            componentFactory.CreateFusion(config),
            await componentFactory.CreateRerankerAsync(config, tenantId, cancellationToken),
            config.MaxResults,
            logger,
            useCandidatePool: true,
            candidatePoolSize: config.CandidatePoolSize).WithRerankLimits(config);

    private HybridRetrievalService WithRerankLimits(HybridSearchConfig config)
    {
        _rerankTimeout = config.RerankTimeoutMilliseconds is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null;
        _rerankCandidateLimit = config.RerankCandidateLimit;
        return this;
    }

    /// <summary>
    /// Fuses the results of the strategies, reranks them when a reranker is set, and returns at most <paramref name="topK"/> results.
    /// </summary>
    public async Task<IReadOnlyList<RankedResult>> RetrieveAsync(
        string query,
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5,
        CancellationToken cancellationToken = default)
        => (await RetrieveDetailedAsync(query, resultsByStrategy, topK, cancellationToken)).Results;

    /// <summary>
    /// Like <see cref="RetrieveAsync"/>, and says whether the reranker ran. A service built from a configuration fuses and reranks the
    /// candidate pool (<see cref="HybridSearchConfig.EffectiveCandidatePool"/>) and cuts the list to the top-K at the end; one built
    /// directly works on the top-K only.
    /// </summary>
    public async Task<HybridRetrievalOutcome> RetrieveDetailedAsync(
        string query,
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(Math.Min(topK, _maxResults), 1, 100);
        var pool = _useCandidatePool
            ? new HybridSearchConfig { CandidatePoolSize = _candidatePoolSize }.EffectiveCandidatePool(limit)
            : limit;
        IReadOnlyList<RankedResult> fused;
        using (LariDiagnostics.BeginRagStage("fusion"))
        {
            fused = _fusion.Fuse(resultsByStrategy, pool);
        }

        if (_reranker != null && _rerankCandidateLimit is { } shown)
        {
            fused = fused.Take(Math.Max(limit, shown)).ToArray();
        }

        var candidates = fused.Count;
        var reranked = false;
        var failed = false;

        if (_reranker != null && fused.Count > 1)
        {
            // Reranking is a best-effort stage: on a failure the fused order is kept.
            try
            {
                var result = await RerankAsync(_reranker, query, fused, _rerankTimeout, cancellationToken);
                // A reranker that gives the candidates back untouched (a blocked budget) did not score them.
                reranked = !ReferenceEquals(result, fused);
                fused = result;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failed = true;
                _logger?.LogWarning(
                    exception,
                    "Reranker {Reranker} failed; keeping the fused order.",
                    _reranker.Name);
            }
        }

        return new HybridRetrievalOutcome(fused.Take(limit).ToArray(), _reranker != null, reranked, failed, candidates);
    }

    /// <summary>One reranker call under its optional deadline; past it an <see cref="OperationCanceledException"/> that is not the caller's is thrown.</summary>
    internal static async Task<IReadOnlyList<RankedResult>> RerankAsync(
        IReranker reranker,
        string query,
        IReadOnlyList<RankedResult> candidates,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        using var stage = LariDiagnostics.BeginRagStage("reranker");
        if (timeout is not { } budget)
        {
            return await reranker.RerankAsync(query, candidates, cancellationToken);
        }

        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(budget);
        // A reranker that does not watch its token is left behind rather than awaited.
        return await reranker.RerankAsync(query, candidates, source.Token).WaitAsync(source.Token);
    }
}
